using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;

namespace Metrica.Activities;

/// <summary>
/// Database del servizio (schema <c>activities</c>, ruolo <c>activities_svc</c>): attivita', giri, stream dei punti
/// (hypertable), inbox del consumatore di eventi, outbox degli eventi pubblicati, orologio degli eventi per (utente, fonte) e stato
/// della ripubblicazione. I nomi di tabelle e colonne sono in snake_case (convenzione impostata alla registrazione del contesto).
/// </summary>
public sealed class ActivitiesDbContext(DbContextOptions<ActivitiesDbContext> options)
    : DbContext(options), IInboxDbContext, IOutboxDbContext
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "activities";

    public const string ActivitiesUniqueIndexName = "ux_activities_user_source_external";

    public const string ActivitiesUserStartIndexName = "ix_activities_user_start";

    public const string StreamActivityTimeIndexName = "ix_activity_stream_activity_time";

    public const string SegmentEffortsActivityIndexName = "ix_activity_segment_efforts_activity_id";

    /// <summary>Lunghezza massima di <c>source</c> in lapidi e marcatori di revoca (le attivita' hanno una colonna di testo libero).</summary>
    public const int MaxSourceLength = 32;

    public DbSet<Activity> Activities => Set<Activity>();

    public DbSet<ActivitySegmentEffort> SegmentEfforts => Set<ActivitySegmentEffort>();

    public DbSet<ActivityTombstone> Tombstones => Set<ActivityTombstone>();

    public DbSet<ActivitySourceRevocation> SourceRevocations => Set<ActivitySourceRevocation>();

    public DbSet<ActivityLap> Laps => Set<ActivityLap>();

    /// <summary>Punti dello stream: sola lettura (T13). La scrittura passa da <see cref="StreamWriter"/>.</summary>
    public DbSet<ActivityStreamPoint> StreamPoints => Set<ActivityStreamPoint>();

    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    /// <summary>Outbox degli eventi pubblicati da <c>activities</c> (relay verso NATS).</summary>
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    /// <summary>Ultimo istante pubblicato per (utente, fonte): rende <c>OccurredAt</c> strettamente crescente (DEC-002).</summary>
    public DbSet<EventClock> EventClocks => Set<EventClock>();

    /// <summary>Stato (riga unica) della ripubblicazione dello storico (DEC-005).</summary>
    public DbSet<RepublishState> RepublishStates => Set<RepublishState>();

    /// <summary>
    /// Configurazione condivisa da host e factory di progettazione: PostgreSQL, nomi in snake_case e tabella di storia
    /// delle migrazioni nello schema del servizio (esplicita: non dipende dal <c>search_path</c> del ruolo).
    /// Nessun logging dei dati sensibili (REQ-034).
    /// </summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", SchemaName))
            .UseSnakeCaseNamingConvention();

    /// <summary>
    /// Applica le migrazioni in sospeso tenendo, per tutta l'operazione, un blocco consultivo di sessione di PostgreSQL: due istanze
    /// che partono insieme si mettono in fila e la seconda trova tutto gia' applicato. Il blocco di EF protegge ogni migrazione, ma con
    /// DUE o piu' migrazioni la seconda istanza puo' leggere lo stato tra una e l'altra e rieseguire la seconda (<c>column already
    /// exists</c>, 42701), come accaduto in identity. Solo per l'avvio in Development: altrove le migrazioni si applicano con un processo dedicato.
    /// </summary>
    public void MigrateUnderLock()
    {
        Database.OpenConnection();
        try
        {
            Database.ExecuteSql($"SELECT pg_advisory_lock(hashtextextended('activities:migrations', 0))");
            try
            {
                Database.Migrate();
            }
            finally
            {
                try
                {
                    Database.ExecuteSql($"SELECT pg_advisory_unlock(hashtextextended('activities:migrations', 0))");
                }
                catch (Exception)
                {
                    // Non si maschera l'eccezione originale di Migrate: il blocco di sessione cade comunque alla chiusura della connessione.
                }
            }
        }
        finally
        {
            Database.CloseConnection();
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);

        modelBuilder.Entity<Activity>(entity =>
        {
            entity.ToTable("activities");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever();
            entity.Property(a => a.UserId).IsRequired();
            entity.Property(a => a.Source).IsRequired();
            entity.Property(a => a.ExternalId).IsRequired();
            entity.Property(a => a.Sport).HasConversion<SportConverter>().HasColumnType("text").IsRequired();
            entity.Property(a => a.StartTime).IsRequired();
            entity.Property(a => a.ElapsedSeconds).IsRequired();
            entity.Property(a => a.MovingSeconds).IsRequired();
            entity.Property(a => a.DistanceMeters).IsRequired();
            entity.Property(a => a.CreatedAt).IsRequired();

            // Deduplicazione (REQ-011): una sola attivita' per utente, fonte e identificativo nella fonte.
            entity.HasIndex(a => new { a.UserId, a.Source, a.ExternalId })
                .IsUnique()
                .HasDatabaseName(ActivitiesUniqueIndexName);

            // Elenco dell'utente dal piu' recente (T13).
            entity.HasIndex(a => new { a.UserId, a.StartTime })
                .IsDescending(false, true)
                .HasDatabaseName(ActivitiesUserStartIndexName);
        });

        modelBuilder.Entity<ActivityLap>(entity =>
        {
            entity.ToTable("activity_laps");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).ValueGeneratedNever();
            entity.Property(l => l.ActivityId).IsRequired();
            entity.Property(l => l.StartTime).IsRequired();
            entity.Property(l => l.ElapsedSeconds).IsRequired();
            entity.Property(l => l.DistanceMeters).IsRequired();

            entity.HasOne<Activity>()
                .WithMany()
                .HasForeignKey(l => l.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Sforzi sui segmenti (REQ-017): figli dell'attivita', si eliminano con lei.
        modelBuilder.Entity<ActivitySegmentEffort>(entity =>
        {
            entity.ToTable("activity_segment_efforts");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.ActivityId).IsRequired();
            entity.Property(s => s.ExternalSegmentId).HasMaxLength(SegmentEffortData.MaxExternalSegmentIdLength).IsRequired();
            entity.Property(s => s.Name).HasMaxLength(SegmentEffortData.MaxNameLength).IsRequired();
            entity.Property(s => s.DistanceMeters).IsRequired();
            entity.Property(s => s.ElapsedSeconds).IsRequired();
            entity.Property(s => s.StartOffsetSeconds).IsRequired();
            entity.Property(s => s.EndOffsetSeconds).IsRequired();

            entity.HasIndex(s => s.ActivityId).HasDatabaseName(SegmentEffortsActivityIndexName);

            entity.HasOne<Activity>()
                .WithMany()
                .HasForeignKey(s => s.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Lapidi (REQ-021): cancellazione ricevuta prima o dopo la creazione, comunque commutativa.
        modelBuilder.Entity<ActivityTombstone>(entity =>
        {
            entity.ToTable("activity_tombstones");
            entity.HasKey(t => new { t.UserId, t.Source, t.ExternalId });
            entity.Property(t => t.Source).HasMaxLength(MaxSourceLength).IsRequired();
            entity.Property(t => t.ExternalId).HasMaxLength(ActivityImportedValidation.MaxKeyLength).IsRequired();
            entity.Property(t => t.DeletedAt).IsRequired();
        });

        // Marcatori di revoca di una fonte (REQ-020): chiudono la corsa con un backlog di ActivityImported.
        modelBuilder.Entity<ActivitySourceRevocation>(entity =>
        {
            entity.ToTable("activity_source_revocations");
            entity.HasKey(r => new { r.UserId, r.Source });
            entity.Property(r => r.Source).HasMaxLength(MaxSourceLength).IsRequired();
            entity.Property(r => r.RevokedAt).IsRequired();
        });

        // Hypertable: senza chiave primaria; la trasformazione in hypertable e' un passo SQL della migrazione.
        modelBuilder.Entity<ActivityStreamPoint>(entity =>
        {
            entity.ToTable("activity_stream");
            entity.HasNoKey();
            entity.Property(p => p.ActivityId).IsRequired();
            entity.Property(p => p.Time).IsRequired();
            entity.Property(p => p.SpeedMps).HasColumnName("speed_mps");

            entity.HasIndex(p => new { p.ActivityId, p.Time }).HasDatabaseName(StreamActivityTimeIndexName);
        });

        // Orologio degli eventi pubblicati (DEC-002): una riga per (utente, fonte).
        modelBuilder.Entity<EventClock>(entity =>
        {
            entity.ToTable("event_clock");
            entity.HasKey(c => new { c.UserId, c.Source });
            entity.Property(c => c.Source).HasMaxLength(MaxSourceLength).IsRequired();
            entity.Property(c => c.LastOccurredAt).IsRequired();
        });

        // Stato della ripubblicazione dello storico (DEC-005): riga unica, creata a runtime.
        modelBuilder.Entity<RepublishState>(entity =>
        {
            entity.ToTable("republish_state");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.Round).IsRequired();
            entity.Property(s => s.Status).HasMaxLength(RepublishState.MaxStatusLength).IsRequired();
            entity.Property(s => s.UpdatedAt).IsRequired();
        });

        modelBuilder.ApplyInbox();
        modelBuilder.ApplyOutbox();
    }
}
