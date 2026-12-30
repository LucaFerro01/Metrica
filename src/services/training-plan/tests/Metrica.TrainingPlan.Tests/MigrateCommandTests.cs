using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary><c>migrate</c> e <c>healthcheck</c> sul processo vero di <c>training-plan</c> (vedi <see cref="Metrica.TestInfrastructure.MigrateCommandTests"/>).</summary>
public sealed class MigrateCommandTests(TimescaleFixture database) : Metrica.TestInfrastructure.MigrateCommandTests(database)
{
    protected override string AssemblyName => "Metrica.TrainingPlan";

    protected override string ConnectionName => "TrainingPlan";

    protected override string Schema => "training_plan";

    protected override IReadOnlyList<string> Migrations(string connectionString)
    {
        var options = new DbContextOptionsBuilder<TrainingPlanDbContext>();
        TrainingPlanDbContext.Configure(options, connectionString);
        using var context = new TrainingPlanDbContext(options.Options);
        return [.. context.Database.GetMigrations()];
    }
}
