using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Xunit;

namespace Metrica.Messaging.Tests;

/// <summary>Estensione <c>AddIfAbsentAsync</c> dell'outbox: se l'id esiste gia' (contesto o database) non si crea una seconda riga.</summary>
[Collection(NatsCollection.Name)]
[Trait("Category", "Outbox")]
public sealed class OutboxAddIfAbsentTests(TimescaleFixture db) : IAsyncLifetime
{
    private const string Subject = "ingestion.activity.deleted";

    private string ServiceConnection => db.ConnectionStringFor("ingestion");

    public Task InitializeAsync() => TestDbContext.RecreateTablesAsync(ServiceConnection);

    public Task DisposeAsync() => Task.CompletedTask;

    private static EventEnvelope<TestPayload> Envelope(Guid id) =>
        new(id, EventNames.ActivityDeleted, 1, DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(), new TestPayload("x", 1));

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o.UseNpgsql(ServiceConnection).UseSnakeCaseNamingConvention());
        services.AddOutbox<TestDbContext>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public async Task SameIdInTheSameContext_AddsOneRow()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        var context = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var envelope = Envelope(Guid.NewGuid());

        var first = await outbox.AddIfAbsentAsync(context, Subject, envelope);
        var second = await outbox.AddIfAbsentAsync(context, Subject, envelope);
        await context.SaveChangesAsync();

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(1, await context.Outbox.CountAsync(m => m.Id == envelope.Id));
    }

    [Fact]
    public async Task IdAlreadyInTheDatabase_AddsNothing_AndSaveDoesNotFail()
    {
        await using var provider = BuildProvider();
        var envelope = Envelope(Guid.NewGuid());
        await using (var scope = provider.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.True(await scope.ServiceProvider.GetRequiredService<IOutbox>().AddIfAbsentAsync(context, Subject, envelope));
            await context.SaveChangesAsync();
        }

        await using var other = provider.CreateAsyncScope();
        var otherContext = other.ServiceProvider.GetRequiredService<TestDbContext>();
        var added = await other.ServiceProvider.GetRequiredService<IOutbox>().AddIfAbsentAsync(otherContext, Subject, envelope);
        await otherContext.SaveChangesAsync();

        Assert.False(added);
        Assert.Equal(1, await otherContext.Outbox.CountAsync(m => m.Id == envelope.Id));
    }

    [Fact]
    public async Task DifferentIds_AreBothAdded()
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutbox>();
        var context = scope.ServiceProvider.GetRequiredService<TestDbContext>();

        Assert.True(await outbox.AddIfAbsentAsync(context, Subject, Envelope(Guid.NewGuid())));
        Assert.True(await outbox.AddIfAbsentAsync(context, Subject, Envelope(Guid.NewGuid())));
        await context.SaveChangesAsync();

        Assert.Equal(2, await context.Outbox.CountAsync());
    }
}
