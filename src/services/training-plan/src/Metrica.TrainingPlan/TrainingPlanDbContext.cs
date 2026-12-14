using Microsoft.EntityFrameworkCore;
using Metrica.Messaging;

namespace Metrica.TrainingPlan;

/// <summary>
/// Database del servizio (schema <c>training_plan</c>, ruolo <c>training_plan_svc</c>): template, piani, voci del calendario, fatti
/// delle attivita', abbinamenti e inbox del consumatore di eventi. Nomi in snake_case (convenzione impostata in <see cref="Configure"/>).
/// I documenti sono colonne <c>jsonb</c> di testo, scritte e lette dal Core. Nessun filtro globale: l'isolamento per utente e'
/// esplicito nelle query (<see cref="UserScope.ForUser"/>, REQ-043). Contiene dati sulla salute: mai nei log.
/// </summary>
public sealed class TrainingPlanDbContext(DbContextOptions<TrainingPlanDbContext> options) : DbContext(options), IInboxDbContext
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "training_plan";

    /// <summary>Lunghezza massima di nomi, titoli e nomi di obiettivo (<c>varchar(120)</c>).</summary>
    public const int MaxNameLength = 120;

    public const string ActivityFactsUniqueIndexName = "ux_activity_facts_user_source_external";

    public const string MatchesActiveEntryIndexName = "ux_matches_entry_active";

    public const string MatchesActiveActivityIndexName = "ux_matches_activity_active";

    public const string MatchesPairIndexName = "ux_matches_entry_activity";

    /// <summary>Filtro degli indici unici parziali di <c>matches</c>: solo gli abbinamenti in vigore.</summary>
    public const string ActiveMatchFilter = "state IN ('automatic', 'manual')";

    public DbSet<WorkoutTemplate> WorkoutTemplates => Set<WorkoutTemplate>();

    public DbSet<Plan> Plans => Set<Plan>();

    public DbSet<CalendarEntry> CalendarEntries => Set<CalendarEntry>();

    public DbSet<ActivityFact> ActivityFacts => Set<ActivityFact>();

    public DbSet<Match> Matches => Set<Match>();

    public DbSet<InboxMessage> Inbox => Set<InboxMessage>();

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
    /// che partono insieme si mettono in fila e la seconda trova tutto gia' applicato (stessa tecnica di <c>analytics</c>).
    /// Solo per l'avvio in Development: altrove le migrazioni si applicano con un processo dedicato.
    /// </summary>
    public void MigrateUnderLock()
    {
        Database.OpenConnection();
        try
        {
            Database.ExecuteSql($"SELECT pg_advisory_lock(hashtextextended('training_plan:migrations', 0))");
            try
            {
                Database.Migrate();
            }
            finally
            {
                try
                {
                    Database.ExecuteSql($"SELECT pg_advisory_unlock(hashtextextended('training_plan:migrations', 0))");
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

    /// <summary>Incrementa <c>version</c> delle entita' versionate modificate (token di concorrenza: l'UPDATE confronta il valore originale).</summary>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        IncrementVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <inheritdoc cref="SaveChanges(bool)"/>
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        IncrementVersions();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Per ogni entita' versionata in stato <c>Modified</c> il nuovo valore e' quello ORIGINALE + 1: chi imposta il valore originale
    /// (per esempio dall'<c>If-Match</c>) ottiene il confronto con il valore letto dal client. <c>updated_at</c> resta a carico del chiamante.
    /// </summary>
    private void IncrementVersions()
    {
        ChangeTracker.DetectChanges();
        foreach (var entry in ChangeTracker.Entries<IVersioned>())
        {
            if (entry.State == EntityState.Modified)
            {
                var version = entry.Property(e => e.Version);
                version.CurrentValue = version.OriginalValue + 1;
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);

        modelBuilder.Entity<WorkoutTemplate>(entity =>
        {
            entity.ToTable("workout_templates", t => t.HasCheckConstraint("ck_workout_templates_sport", "sport IN ('run', 'ride', 'swim', 'multisport')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(MaxNameLength).IsRequired();
            entity.Property(e => e.Sport).HasColumnType("text").IsRequired();
            entity.Property(e => e.Description).HasColumnType("text");
            entity.Property(e => e.Document).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SchemaVersion).IsRequired();
            entity.Property(e => e.Version).IsConcurrencyToken().IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");

            entity.HasIndex(e => new { e.UserId, e.Sport }).HasDatabaseName("ix_workout_templates_user_sport");
            entity.HasIndex(e => new { e.UserId, e.UpdatedAt }).HasDatabaseName("ix_workout_templates_user_updated");
        });

        modelBuilder.Entity<Plan>(entity =>
        {
            entity.ToTable("plans", t => t.HasCheckConstraint("ck_plans_sport", "sport IN ('run', 'ride', 'swim', 'multisport')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(MaxNameLength).IsRequired();
            entity.Property(e => e.Sport).HasColumnType("text").IsRequired();
            entity.Property(e => e.GoalName).HasMaxLength(MaxNameLength);
            entity.Property(e => e.GoalDate).HasColumnType("date");
            entity.Property(e => e.StartDate).HasColumnType("date");
            entity.Property(e => e.Document).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SchemaVersion).IsRequired();
            entity.Property(e => e.Version).IsConcurrencyToken().IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");

            entity.HasIndex(e => e.UserId).HasDatabaseName("ix_plans_user");
        });

        modelBuilder.Entity<CalendarEntry>(entity =>
        {
            entity.ToTable("calendar_entries", t => t.HasCheckConstraint("ck_calendar_entries_sport", "sport IN ('run', 'ride', 'swim', 'multisport')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.Day).HasColumnType("date");
            entity.Property(e => e.Sport).HasColumnType("text").IsRequired();
            entity.Property(e => e.Title).HasMaxLength(MaxNameLength).IsRequired();
            entity.Property(e => e.Document).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.SchemaVersion).IsRequired();
            entity.Property(e => e.Phase).HasColumnType("text");
            entity.Property(e => e.EditedByUser).HasDefaultValue(false);
            entity.Property(e => e.Version).IsConcurrencyToken().IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");

            // Cancellando un piano le voci generate restano, senza piano (REQ-012).
            entity.HasOne<Plan>().WithMany().HasForeignKey(e => e.PlanId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => new { e.UserId, e.Day }).HasDatabaseName("ix_calendar_entries_user_day");
            entity.HasIndex(e => e.PlanId).HasDatabaseName("ix_calendar_entries_plan");
        });

        modelBuilder.Entity<ActivityFact>(entity =>
        {
            entity.ToTable("activity_facts", t => t.HasCheckConstraint("ck_activity_facts_sport", "sport IN ('run', 'ride', 'swim', 'other')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.Source).HasColumnType("text").IsRequired();
            entity.Property(e => e.ExternalId).HasColumnType("text").IsRequired();
            entity.Property(e => e.ActivityId).IsRequired();
            entity.Property(e => e.Sport).HasColumnType("text").IsRequired();
            entity.Property(e => e.StartTime).HasColumnType("timestamp with time zone");
            entity.Property(e => e.Day).HasColumnType("date");
            entity.Property(e => e.MovingSeconds).HasColumnType("double precision");
            entity.Property(e => e.ElapsedSeconds).HasColumnType("double precision");
            entity.Property(e => e.DistanceMeters).HasColumnType("double precision");
            entity.Property(e => e.LastEventAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.DeletedAt).HasColumnType("timestamp with time zone");

            // Chiave stabile dell'attivita': una riga per utente, fonte e identificativo nella fonte.
            entity.HasIndex(e => new { e.UserId, e.Source, e.ExternalId }).IsUnique().HasDatabaseName(ActivityFactsUniqueIndexName);
            entity.HasIndex(e => new { e.UserId, e.Day, e.Sport }).HasDatabaseName("ix_activity_facts_user_day_sport");
            entity.HasIndex(e => e.ActivityId).HasDatabaseName("ix_activity_facts_activity");
        });

        modelBuilder.Entity<Match>(entity =>
        {
            entity.ToTable("matches", t => t.HasCheckConstraint("ck_matches_state", "state IN ('automatic', 'manual', 'dissolved')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.UserId).IsRequired();
            entity.Property(e => e.CalendarEntryId).IsRequired();
            entity.Property(e => e.ActivityFactId).IsRequired();
            entity.Property(e => e.State).HasColumnType("text").IsRequired();
            entity.Property(e => e.DissolvedReason).HasColumnType("text");   // nessun CHECK: i codici sono in Core.MatchReasons
            entity.Property(e => e.Score).HasColumnType("double precision");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp with time zone");

            entity.HasOne<CalendarEntry>().WithMany().HasForeignKey(e => e.CalendarEntryId).IsRequired().OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ActivityFact>().WithMany().HasForeignKey(e => e.ActivityFactId).IsRequired().OnDelete(DeleteBehavior.Cascade);

            // Una voce ha al massimo un abbinamento in vigore e un'attivita' e' abbinata al massimo a una voce.
            entity.HasIndex(e => e.CalendarEntryId).IsUnique().HasFilter(ActiveMatchFilter).HasDatabaseName(MatchesActiveEntryIndexName);
            entity.HasIndex(e => e.ActivityFactId).IsUnique().HasFilter(ActiveMatchFilter).HasDatabaseName(MatchesActiveActivityIndexName);
            entity.HasIndex(e => new { e.CalendarEntryId, e.ActivityFactId }).IsUnique().HasDatabaseName(MatchesPairIndexName);
        });

        modelBuilder.ApplyInbox();
    }
}
