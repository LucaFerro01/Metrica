using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Metrica.TrainingPlan;

/// <summary>
/// Usata solo da <c>dotnet ef</c> (migrazioni): costruisce il contesto senza avviare l'host. La stringa di connessione
/// e' di sola progettazione, fissa e senza segreti: <c>migrations add</c> non apre alcuna connessione.
/// </summary>
internal sealed class TrainingPlanDesignTimeFactory : IDesignTimeDbContextFactory<TrainingPlanDbContext>
{
    private const string DesignTimeConnectionString =
        "Host=localhost;Database=design_time_only;Username=design_time_only;Password=design_time_only";

    public TrainingPlanDbContext CreateDbContext(string[] args)
    {
        var builder = new DbContextOptionsBuilder<TrainingPlanDbContext>();
        TrainingPlanDbContext.Configure(builder, DesignTimeConnectionString);
        return new TrainingPlanDbContext(builder.Options);
    }
}
