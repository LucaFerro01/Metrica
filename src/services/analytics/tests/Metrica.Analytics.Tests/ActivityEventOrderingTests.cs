using Npgsql;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Commutativita' (REQ-005; AC-002; DEC-002): lo stato finale di una chiave non dipende dall'ordine di arrivo, provato con TUTTE le
/// permutazioni di un insieme di eventi; e serializzazione dei gestori per utente e fonte con il blocco di transazione.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Consumers")]
public sealed class ActivityEventOrderingTests(TimescaleFixture db)
{
    private const string Source = "strava";

    private static IEnumerable<T[]> Permutations<T>(T[] items)
    {
        if (items.Length <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Length; i++)
        {
            var rest = items.Where((_, index) => index != i).ToArray();
            foreach (var tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }

    /// <summary>Cinque eventi per la stessa chiave a istanti distinti, con dati diversi; <paramref name="lastIsRemoval"/> decide il piu' recente.</summary>
    private static AppliedEvent[] Events(Guid userId, string externalId, bool lastIsRemoval)
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        return
        [
            new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, id1, distance: 1000), T0.AddSeconds(1))),
            new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, id2, distance: 2000), T0.AddSeconds(2))),
            new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(3))),
            new AppliedEvent.Stored(Stored(userId, Snapshot(Source, externalId, id3, distance: 4000), T0.AddSeconds(4))),
            lastIsRemoval
                ? new AppliedEvent.Removed(Removed(userId, Source, externalId, T0.AddSeconds(5)))
                : new AppliedEvent.Updated(Updated(userId, Snapshot(Source, externalId, id3, distance: 5000), T0.AddSeconds(5))),
        ];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryArrivalOrder_ProducesTheSameFinalState_AsTheCorrectOrder(bool lastIsRemoval)
    {
        // Riferimento: l'ordine corretto, per istante, su un utente a parte.
        var referenceUser = Guid.NewGuid();
        var referenceExternalId = $"ref-{Guid.NewGuid():N}";
        await Apply.AllAsync(db, Events(referenceUser, referenceExternalId, lastIsRemoval));
        var reference = await AnalyticsData.StateAsync(db, referenceUser, Source, referenceExternalId);
        Assert.Equal(!lastIsRemoval, reference.Alive);
        Assert.Equal(lastIsRemoval ? T0.AddSeconds(5).UtcDateTime : (DateTime?)null, reference.TombstoneAt);

        Assert.Equal(120, Permutations([0, 1, 2, 3, 4]).Count());

        var run = 0;
        foreach (var indexes in Permutations([0, 1, 2, 3, 4]))
        {
            var userId = Guid.NewGuid();
            var externalId = $"perm-{run++}";
            var events = Events(userId, externalId, lastIsRemoval);
            await Apply.AllAsync(db, indexes.Select(i => events[i]));

            var state = await AnalyticsData.StateAsync(db, userId, Source, externalId);
            // L'esito e' quello dell'evento piu' recente, qualunque sia l'ordine (activity_id: un Guid per esecuzione, si confronta la forma).
            Assert.Equal(reference.Alive, state.Alive);
            Assert.Equal(reference.Distance, state.Distance);
            Assert.Equal(reference.LastEventAt, state.LastEventAt);
            Assert.Equal(reference.TombstoneAt, state.TombstoneAt);
            if (state.Alive)
            {
                // L'attivita' viva e' quella dell'ultima versione: l'id di activities e' quello dei due eventi piu' recenti.
                Assert.Equal(((AppliedEvent.Stored)events[3]).Envelope.Data.ActivityId, state.ActivityId);
            }
        }
    }

    [Fact]
    public async Task DuplicatedAndInterleavedDeliveries_ProduceTheSameFinalState()
    {
        var userId = Guid.NewGuid();
        var externalId = $"dup-{Guid.NewGuid():N}";
        var events = Events(userId, externalId, lastIsRemoval: false);

        // Ogni evento arriva due volte e in ordine invertito a coppie.
        await Apply.AllAsync(db, [events[4], events[4], events[1], events[0], events[2], events[2], events[3], events[0], events[4]]);

        var state = await AnalyticsData.StateAsync(db, userId, Source, externalId);
        Assert.True(state.Alive);
        Assert.Equal(5000, state.Distance);
        Assert.Equal(T0.AddSeconds(5).UtcDateTime, state.LastEventAt);
        Assert.Null(state.TombstoneAt);
        Assert.Equal(1, await AnalyticsData.CountAsync(db, "activities", userId));
    }

    private async Task<long> LockWaitersAsync()
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE usename = 'analytics_svc' AND wait_event_type = 'Lock'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"Condizione non raggiunta entro 15 s: {description}");
    }

    [Fact]
    public async Task SameUserAndSource_TheSecondHandlerWaitsForTheFirstTransaction_ThenSeesItsEffects()
    {
        await MigratedDatabase.EnsureAsync(db);
        var userId = Guid.NewGuid();
        var externalId = $"lock-{Guid.NewGuid():N}";
        await using var first = MigratedDatabase.NewContext(db);
        await using var second = MigratedDatabase.NewContext(db);
        await using var transactionA = await first.Database.BeginTransactionAsync();
        await new ActivityStoredHandler(first, TestCalculator.For(first)).HandleAsync(Stored(userId, Snapshot(Source, externalId), T0), CancellationToken.None);   // scritto, NON confermato

        await using var transactionB = await second.Database.BeginTransactionAsync();
        // Una cancellazione piu' recente della STESSA fonte (anche per un altro id esterno e' serializzata: il blocco e' per utente e fonte).
        var handlingB = Task.Run(() => new ActivityRemovedHandler(second, TestCalculator.For(second)).HandleAsync(Removed(userId, Source, externalId, T0.AddSeconds(2)), CancellationToken.None));

        await WaitUntilAsync(async () => await LockWaitersAsync() >= 1, "il secondo gestore deve attendere il blocco di utente e fonte");
        Assert.False(handlingB.IsCompleted);

        await transactionA.CommitAsync();
        await handlingB.WaitAsync(TimeSpan.FromSeconds(15));
        await transactionB.CommitAsync();

        // Senza il blocco la cancellazione non avrebbe visto l'attivita' e l'avrebbe lasciata viva accanto alla lapide.
        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, externalId));
        Assert.Equal(T0.AddSeconds(2).UtcDateTime, await AnalyticsData.TombstoneAsync(db, userId, Source, externalId));
    }

    [Fact]
    public async Task AnotherUser_IsNotSerialized_AndAnotherSourceOfTheSameUserWaitsOnlyForTheProposalsLock()
    {
        await MigratedDatabase.EnsureAsync(db);
        var userId = Guid.NewGuid();
        await using var first = MigratedDatabase.NewContext(db);
        await using var transactionA = await first.Database.BeginTransactionAsync();
        await new ActivityStoredHandler(first, TestCalculator.For(first)).HandleAsync(Stored(userId, Snapshot(Source, "a1"), T0), CancellationToken.None);   // blocchi tenuti

        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(Guid.NewGuid(), Snapshot(Source, "c1"), T0)))
            .WaitAsync(TimeSpan.FromSeconds(15));   // altro utente: nessuna attesa

        // Altra fonte dello stesso utente: il blocco (utente, fonte) e' diverso, ma le proposte sono per utente (ordine fisso: fonte, poi
        // utente), quindi l'evento attende il commit della prima transazione.
        var otherSource = Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Snapshot("file", "b1"), T0)));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.False(otherSource.IsCompleted);

        await transactionA.RollbackAsync();
        await otherSource.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(await AnalyticsData.ActivityAsync(db, userId, Source, "a1"));
        Assert.NotNull(await AnalyticsData.ActivityAsync(db, userId, "file", "b1"));
    }
}
