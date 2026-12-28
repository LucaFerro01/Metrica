using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary><c>migrate</c> e <c>healthcheck</c> sul processo vero di <c>analytics</c> (vedi <see cref="Metrica.TestInfrastructure.MigrateCommandTests"/>).</summary>
public sealed class MigrateCommandTests(TimescaleFixture database) : Metrica.TestInfrastructure.MigrateCommandTests(database)
{
    protected override string AssemblyName => "Metrica.Analytics";

    protected override string ConnectionName => "Analytics";

    protected override string Schema => "analytics";

    protected override IReadOnlyList<string> Migrations(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AnalyticsDbContext>();
        AnalyticsDbContext.Configure(options, connectionString);
        using var context = new AnalyticsDbContext(options.Options);
        return [.. context.Database.GetMigrations()];
    }
}
