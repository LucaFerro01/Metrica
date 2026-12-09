using Microsoft.EntityFrameworkCore;
using Metrica.Messaging;

namespace Metrica.Analytics;

/// <summary>
/// Database del servizio (schema <c>analytics</c>, ruolo <c>analytics_svc</c>): copia compatta delle attivita' con gli stream come
/// array, lapidi, inbox del consumatore di eventi, profilo, soglie e impostazioni dell'atleta, metriche e record per attivita',
/// proposte di soglia e lavori di ricalcolo. I nomi di tabelle e colonne sono in snake_case (convenzione impostata alla registrazione).
/// Contiene dati sulla salute: mai nei log.
/// </summary>
public sealed class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options) : DbContext(options), IInboxDbContext
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "analytics";

    /// <summary>Lunghezza massima di <c>source</c> (colonna <c>varchar(32)</c> di attivita' e lapidi).</summary>
    public const int MaxSourceLength = 32;

    /// <summary>Lunghezza massima di <c>external_id</c> (colonna <c>varchar(256)</c> di attivita' e lapidi).</summary>
    public const int MaxExternalIdLength = 256;

    public const string ActivitiesUniqueIndexName = "ux_activities_user_source_external";

    public const string ActivitiesUserStartIndexName = "ix_activities_user_start";

    public const string ActivitiesUserActivityIndexName = "ix_activities_user_activity";

    public DbSet<StoredActivity> Activities => Set<StoredActivity>();

    public DbSet<ActivityTombstone> Tombstones => Set<ActivityTombstone>();

    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

    public DbSet<ProfileValue> ProfileValues => Set<ProfileValue>();

    public DbSet<ZoneOverride> ZoneOverrides => Set<ZoneOverride>();

    public DbSet<LoadSetting> LoadSettings => Set<LoadSetting>();

    public DbSet<ActivityMetric> ActivityMetrics => Set<ActivityMetric>();

    public DbSet<BestEffort> BestEfforts => Set<BestEffort>();

    public DbSet<ThresholdProposal> ThresholdProposals => Set<ThresholdProposal>();

    public DbSet<RecomputeJob> RecomputeJobs => Set<RecomputeJob>();

    /// <summary>
    /// Configurazione condivisa da host e factory di progettazione: PostgreSQL, nomi in snake_case e tabella di storia
    /// delle migrazioni nello schema del servizio (esplicita: non dipende dal <c>search_path</c> del ruolo).
    /// Nessun logging dei dati sensibili.
    /// </summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", SchemaName))
            .UseSnakeCaseNamingConvention();

    /// <summary>
    /// Applica le migrazioni in sospeso tenendo, per tutta l'operazione, un blocco consultivo di sessione di PostgreSQL: due istanze
    /// che partono insieme si mettono in fila e la seconda trova tutto gia' applicato (stessa tecnica di <c>activities</c> e
    /// <c>identity</c>). Solo per l'avvio in Development: altrove le migrazioni si applicano con un processo dedicato.
    /// </summary>
    public void MigrateUnderLock()
    {
        Database.OpenConnection();
        try
        {
            Database.ExecuteSql($"SELECT pg_advisory_lock(hashtextextended('analytics:migrations', 0))");
            try
            {
                Database.Migrate();
            }
            finally
            {
                try
                {
                    Database.ExecuteSql($"SELECT pg_advisory_unlock(hashtextextended('analytics:migrations', 0))");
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

        modelBuilder.Entity<StoredActivity>(entity =>
        {
            entity.ToTable("activities");
            entity.HasKey(a => a.Id).HasName("pk_activities");
            entity.Property(a => a.Id).ValueGeneratedNever();
            entity.Property(a => a.Source).HasMaxLength(MaxSourceLength).IsRequired();
            entity.Property(a => a.ExternalId).HasMaxLength(MaxExternalIdLength).IsRequired();
            entity.Property(a => a.Sport).HasColumnType("text").IsRequired();
            entity.Property(a => a.Laps).HasColumnType("jsonb").IsRequired();
            entity.Property(a => a.TimeOffsetSeconds).HasColumnType("double precision[]").IsRequired();
            entity.Property(a => a.HeartRate).HasColumnType("double precision[]");
            entity.Property(a => a.PowerWatts).HasColumnType("double precision[]");
            entity.Property(a => a.SpeedMps).HasColumnType("double precision[]");
            entity.Property(a => a.Latitude).HasColumnType("double precision[]");
            entity.Property(a => a.Longitude).HasColumnType("double precision[]");
            entity.Property(a => a.AltitudeMeters).HasColumnType("double precision[]");

            // Chiave stabile dell'attivita' (DEC-002): una riga per utente, fonte e identificativo nella fonte.
            entity.HasIndex(a => new { a.UserId, a.Source, a.ExternalId }).IsUnique().HasDatabaseName(ActivitiesUniqueIndexName);
            entity.HasIndex(a => new { a.UserId, a.StartTime }).HasDatabaseName(ActivitiesUserStartIndexName);
            entity.HasIndex(a => new { a.UserId, a.ActivityId }).HasDatabaseName(ActivitiesUserActivityIndexName);
        });

        // Lapidi (DEC-002): la cancellazione piu' recente di una chiave senza attivita'.
        modelBuilder.Entity<ActivityTombstone>(entity =>
        {
            entity.ToTable("activity_tombstones");
            entity.HasKey(t => new { t.UserId, t.Source, t.ExternalId }).HasName("pk_activity_tombstones");
            entity.Property(t => t.Source).HasMaxLength(MaxSourceLength).IsRequired();
            entity.Property(t => t.ExternalId).HasMaxLength(MaxExternalIdLength).IsRequired();
        });

        modelBuilder.Entity<ProfileValue>(entity =>
        {
            entity.ToTable("profile_values");
            entity.HasKey(v => v.Id);
            entity.Property(v => v.Id).ValueGeneratedNever();
            entity.Property(v => v.Kind).HasMaxLength(32).IsRequired();
            entity.Property(v => v.ValueText).HasMaxLength(16);
            entity.HasIndex(v => new { v.UserId, v.Kind, v.ValidFrom }).IsUnique().HasDatabaseName("ux_profile_values_user_kind_from");
        });

        modelBuilder.Entity<ZoneOverride>(entity =>
        {
            entity.ToTable("zone_overrides");
            entity.HasKey(z => new { z.UserId, z.Metric });
            entity.Property(z => z.Metric).HasMaxLength(16).IsRequired();
            entity.Property(z => z.Boundaries).HasColumnType("double precision[]").IsRequired();
        });

        modelBuilder.Entity<LoadSetting>(entity =>
        {
            entity.ToTable("load_settings");
            entity.HasKey(l => l.UserId);
            entity.Property(l => l.UserId).ValueGeneratedNever();
            entity.Property(l => l.CtlDays).HasDefaultValue(42);
            entity.Property(l => l.AtlDays).HasDefaultValue(7);
        });

        modelBuilder.Entity<ActivityMetric>(entity =>
        {
            entity.ToTable("activity_metrics");
            entity.HasKey(m => m.ActivityId);
            entity.Property(m => m.ActivityId).ValueGeneratedNever();
            entity.Property(m => m.Sport).HasColumnType("text").IsRequired();
            entity.Property(m => m.PacePer100m).HasColumnName("pace_per_100m");   // la convenzione di nomi darebbe pace_per100m
            entity.Property(m => m.TssMethod).HasMaxLength(16);
            entity.Property(m => m.Vo2maxMethod).HasMaxLength(16);
            entity.Property(m => m.EnergyMethod).HasMaxLength(16);
            entity.Property(m => m.ZoneSeconds).HasColumnType("jsonb").IsRequired();
            entity.Property(m => m.Omitted).HasColumnType("jsonb").IsRequired();
            entity.Property(m => m.Anomalies).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(m => new { m.UserId, m.Day }).HasDatabaseName("ix_activity_metrics_user_day");

            // Metriche e record non hanno vita propria: spariscono con l'attivita' (nessuna colonna "da ricalcolare", DEC-010).
            entity.HasOne<StoredActivity>()
                .WithMany()
                .HasForeignKey(m => m.ActivityId)
                .HasConstraintName("fk_activity_metrics_activity")
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BestEffort>(entity =>
        {
            entity.ToTable("best_efforts");
            entity.HasKey(b => new { b.ActivityId, b.Kind, b.WindowKey });
            entity.Property(b => b.Kind).HasMaxLength(16).IsRequired();
            entity.Property(b => b.WindowKey).HasMaxLength(16).IsRequired();
            entity.Property(b => b.Sport).HasColumnType("text").IsRequired();
            entity.HasIndex(b => new { b.UserId, b.Kind, b.WindowKey }).HasDatabaseName("ix_best_efforts_user_kind_window");

            entity.HasOne<StoredActivity>()
                .WithMany()
                .HasForeignKey(b => b.ActivityId)
                .HasConstraintName("fk_best_efforts_activity")
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ThresholdProposal>(entity =>
        {
            entity.ToTable("threshold_proposals");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).ValueGeneratedNever();
            entity.Property(p => p.Kind).HasMaxLength(32).IsRequired();
            entity.Property(p => p.Basis).HasColumnType("jsonb").IsRequired();
            entity.Property(p => p.BasisHash).HasMaxLength(64).IsRequired();
            entity.Property(p => p.Confidence).HasMaxLength(16).IsRequired();
            entity.Property(p => p.Status).HasMaxLength(12).IsRequired();
            entity.HasIndex(p => new { p.UserId, p.Kind, p.BasisHash }).IsUnique().HasDatabaseName("ux_threshold_proposals_user_kind_basis");
        });

        modelBuilder.Entity<RecomputeJob>(entity =>
        {
            entity.ToTable("recompute_jobs");
            entity.HasKey(j => j.Id);
            entity.Property(j => j.Id).ValueGeneratedNever();
            entity.Property(j => j.Reason).HasMaxLength(32).IsRequired();
            entity.Property(j => j.State).HasMaxLength(16).IsRequired();
            entity.Property(j => j.ProcessedCount).HasDefaultValue(0);
            entity.HasIndex(j => new { j.UserId, j.State }).HasDatabaseName("ix_recompute_jobs_user_state");
        });

        modelBuilder.ApplyInbox();
    }
}
