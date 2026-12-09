using Microsoft.EntityFrameworkCore;

namespace Metrica.Analytics;

/// <summary>
/// Database del servizio (schema <c>analytics</c>, ruolo <c>analytics_svc</c>). Vuoto nello scheletro (T06): le entita', l'inbox e
/// la prima migrazione arrivano con T07. I nomi di tabelle e colonne saranno in snake_case (convenzione impostata alla registrazione).
/// </summary>
public sealed class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options) : DbContext(options)
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "analytics";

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

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema(SchemaName);
}
