using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary><c>migrate</c> e <c>healthcheck</c> sul processo vero di <c>identity</c> (vedi <see cref="Metrica.TestInfrastructure.MigrateCommandTests"/>).</summary>
public sealed class MigrateCommandTests(TimescaleFixture database) : Metrica.TestInfrastructure.MigrateCommandTests(database)
{
    protected override string AssemblyName => "Metrica.Identity";

    protected override string ConnectionName => "Identity";

    protected override string Schema => "identity";

    protected override IReadOnlyList<string> Migrations(string connectionString)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>();
        IdentityDbContext.Configure(options, connectionString);
        using var context = new IdentityDbContext(options.Options);
        return [.. context.Database.GetMigrations()];
    }
}
