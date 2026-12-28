using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary><c>migrate</c> e <c>healthcheck</c> sul processo vero di <c>activities</c> (vedi <see cref="Metrica.TestInfrastructure.MigrateCommandTests"/>).</summary>
public sealed class MigrateCommandTests(TimescaleFixture database) : Metrica.TestInfrastructure.MigrateCommandTests(database)
{
    protected override string AssemblyName => "Metrica.Activities";

    protected override string ConnectionName => "Activities";

    protected override string Schema => "activities";

    protected override IReadOnlyList<string> Migrations(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ActivitiesDbContext>();
        ActivitiesDbContext.Configure(options, connectionString);
        using var context = new ActivitiesDbContext(options.Options);
        return [.. context.Database.GetMigrations()];
    }
}
