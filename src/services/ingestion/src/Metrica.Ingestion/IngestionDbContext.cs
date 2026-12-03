using Microsoft.EntityFrameworkCore;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.Messaging;

namespace Metrica.Ingestion;

/// <summary>
/// Database del servizio (schema <c>ingestion</c>, ruolo <c>ingestion_svc</c>): registro dei caricamenti, outbox, inbox e le
/// tabelle della sincronizzazione Strava (stato, coda dei lavori, eventi del webhook, stato delle attivita' e utilizzo dei limiti).
/// I nomi di tabelle e colonne sono in snake_case (convenzione impostata alla registrazione del contesto).
/// </summary>
public sealed class IngestionDbContext(DbContextOptions<IngestionDbContext> options) : DbContext(options), IOutboxDbContext, IInboxDbContext
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "ingestion";

    public const string UploadsUniqueIndexName = "ux_uploads_user_source_external";

    public const string SyncJobsQueueIndexName = "ix_sync_jobs_state_priority_next_attempt_at";

    public const string SyncJobsDedupIndexName = "ux_sync_jobs_dedup_key_queued";

    public const string SyncJobsUserIndexName = "ix_sync_jobs_user_id";

    public const string SyncJobsSyncIndexName = "ix_sync_jobs_sync_id";

    public const string WebhookEventsDedupIndexName = "ux_webhook_events_dedup_key";

    public DbSet<Upload> Uploads => Set<Upload>();

    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    /// <summary>Inbox del consumatore degli eventi di collegamento (T11).</summary>
    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    public DbSet<StravaSyncState> StravaSyncStates => Set<StravaSyncState>();

    public DbSet<SyncJob> SyncJobs => Set<SyncJob>();

    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();

    public DbSet<StravaActivityState> StravaActivityStates => Set<StravaActivityState>();

    public DbSet<StravaRateUsage> StravaRateUsages => Set<StravaRateUsage>();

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
    /// DUE o piu' migrazioni la seconda istanza puo' leggere lo stato tra una e l'altra e rieseguire la seconda (errore "already
    /// exists", ad esempio 42701), come accaduto in identity e activities. Solo per l'avvio in Development: altrove le migrazioni
    /// si applicano con un processo dedicato.
    /// </summary>
    public void MigrateUnderLock()
    {
        Database.OpenConnection();
        try
        {
            Database.ExecuteSql($"SELECT pg_advisory_lock(hashtextextended('ingestion:migrations', 0))");
            try
            {
                Database.Migrate();
            }
            finally
            {
                try
                {
                    Database.ExecuteSql($"SELECT pg_advisory_unlock(hashtextextended('ingestion:migrations', 0))");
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

        modelBuilder.Entity<Upload>(entity =>
        {
            entity.ToTable("uploads");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).ValueGeneratedNever();
            entity.Property(u => u.UserId).IsRequired();
            entity.Property(u => u.Source).IsRequired();
            entity.Property(u => u.ExternalId).IsRequired();
            entity.Property(u => u.FileName).IsRequired();
            entity.Property(u => u.SizeBytes).IsRequired();
            entity.Property(u => u.CreatedAt).IsRequired();

            // Deduplicazione (REQ-011): una sola riga per utente, fonte e identificativo nella fonte.
            entity.HasIndex(u => new { u.UserId, u.Source, u.ExternalId })
                .IsUnique()
                .HasDatabaseName(UploadsUniqueIndexName);
        });

        // Stato di sincronizzazione per utente (DEC-018).
        modelBuilder.Entity<StravaSyncState>(entity =>
        {
            entity.ToTable("strava_sync_state");
            entity.HasKey(x => x.UserId);
            entity.Property(x => x.UserId).ValueGeneratedNever();
            entity.Property(x => x.Status).HasMaxLength(20).IsRequired();
            entity.Property(x => x.ErrorCode).HasMaxLength(64);
            entity.Property(x => x.WindowStart).IsRequired();
            entity.Property(x => x.WindowEnd).IsRequired();
            // I valori predefiniti restano nello schema, ma EF invia sempre il valore del modello (anche 0).
            entity.Property(x => x.NextPage).HasDefaultValue(1).ValueGeneratedNever();
            entity.Property(x => x.FoundCount).HasDefaultValue(0).ValueGeneratedNever();
            entity.Property(x => x.ImportedCount).HasDefaultValue(0).ValueGeneratedNever();
            entity.Property(x => x.FailedCount).HasDefaultValue(0).ValueGeneratedNever();
            entity.Property(x => x.LastConnectionEventAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
        });

        // Coda durevole dei lavori (DEC-006).
        modelBuilder.Entity<SyncJob>(entity =>
        {
            entity.ToTable("sync_jobs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Kind).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Payload).HasColumnType("text").IsRequired();
            entity.Property(x => x.Priority).IsRequired();
            entity.Property(x => x.State).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Attempts).HasDefaultValue(0).ValueGeneratedNever();
            entity.Property(x => x.NextAttemptAt).IsRequired();
            entity.Property(x => x.DedupKey).HasMaxLength(256);
            entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.Property(x => x.CreatedAt).IsRequired();

            entity.HasIndex(x => new { x.State, x.Priority, x.NextAttemptAt }).HasDatabaseName(SyncJobsQueueIndexName);

            // La deduplica vale solo tra i lavori in coda: un lavoro in corso non impedisce di accodarne uno uguale.
            entity.HasIndex(x => x.DedupKey).IsUnique().HasFilter("state = 'queued'").HasDatabaseName(SyncJobsDedupIndexName);
            entity.HasIndex(x => x.UserId).HasDatabaseName(SyncJobsUserIndexName);
            entity.HasIndex(x => x.SyncId).HasDatabaseName(SyncJobsSyncIndexName);
        });

        // Eventi del webhook gia' ricevuti: la chiave di deduplica rende idempotente la ricezione.
        modelBuilder.Entity<WebhookEvent>(entity =>
        {
            entity.ToTable("webhook_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.DedupKey).HasMaxLength(128).IsRequired();
            entity.Property(x => x.OwnerId).IsRequired();
            entity.Property(x => x.ObjectType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.ObjectId).IsRequired();
            entity.Property(x => x.AspectType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.EventTime).IsRequired();
            entity.Property(x => x.ReceivedAt).IsRequired();

            entity.HasIndex(x => x.DedupKey).IsUnique().HasDatabaseName(WebhookEventsDedupIndexName);
        });

        // Ultimo stato pubblicato di ogni attivita' Strava.
        modelBuilder.Entity<StravaActivityState>(entity =>
        {
            entity.ToTable("strava_activity_state");
            entity.HasKey(x => new { x.UserId, x.ExternalId });
            entity.Property(x => x.ExternalId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PublishedAt).IsRequired();
        });

        // Utilizzo dei limiti di Strava (DEC-008): riga unica, creata alla prima scrittura.
        modelBuilder.Entity<StravaRateUsage>(entity =>
        {
            entity.ToTable("strava_rate_usage");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.WindowStart).IsRequired();
            entity.Property(x => x.Usage15Minutes).HasColumnName("usage_15min").IsRequired();
            entity.Property(x => x.Limit15Minutes).HasColumnName("limit_15min").IsRequired();
            entity.Property(x => x.UsageDay).HasColumnName("usage_day").IsRequired();
            entity.Property(x => x.LimitDay).HasColumnName("limit_day").IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
        });

        modelBuilder.ApplyOutbox();
        modelBuilder.ApplyInbox();
    }
}
