using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary><c>migrate</c> e <c>healthcheck</c> sul processo vero di <c>ingestion</c> (vedi <see cref="Metrica.TestInfrastructure.MigrateCommandTests"/>).</summary>
public sealed class MigrateCommandTests(TimescaleFixture database) : Metrica.TestInfrastructure.MigrateCommandTests(database)
{
    protected override string AssemblyName => "Metrica.Ingestion";

    protected override string ConnectionName => "Ingestion";

    protected override string Schema => "ingestion";

    protected override IReadOnlyList<string> Migrations(string connectionString)
    {
        var options = new DbContextOptionsBuilder<IngestionDbContext>();
        IngestionDbContext.Configure(options, connectionString);
        using var context = new IngestionDbContext(options.Options);
        return [.. context.Database.GetMigrations()];
    }
}
