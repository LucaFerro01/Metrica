using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Commutativita' (REQ-022; AC-014, AC-017; DEC-010): lo stato finale dei fatti E DEGLI ABBINAMENTI non dipende dall'ordine di arrivo ne' dai duplicati,
/// provato con TUTTE le permutazioni di un insieme di eventi (salvataggio, aggiornamento, rimozione, rinascita dopo la rimozione).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Consumers")]
public sealed class ActivityEventOrderingTests(TimescaleFixture db)
{
    internal static IEnumerable<T[]> Permutations<T>(T[] items)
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

    /// <summary>Un utente con una voce di corsa (600 s, 1800 m) nel giorno degli eventi.</summary>
    private async Task<Guid> UserWithEntryAsync(string title = "Corsa")
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day, title);
        return user;
    }

    /// <summary>Cinque eventi per la stessa chiave a istanti distinti: abbinata, fuori tolleranza, rimossa, rinata (abbinata), poi rimossa o aggiornata.</summary>
    private static AppliedEvent[] Events(Guid userId, bool lastIsRemoval)
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        return
        [
            new AppliedEvent.Stored(Stored(userId, Snapshot("K", id1, moving: 600, distance: 1800), T0.AddSeconds(1))),
            new AppliedEvent.Updated(Updated(userId, Snapshot("K", id2, moving: 2000, distance: 6000), T0.AddSeconds(2))),
            new AppliedEvent.Removed(Removed(userId, "K", T0.AddSeconds(3), id2)),
            new AppliedEvent.Stored(Stored(userId, Snapshot("K", id3, moving: 620, distance: 1850), T0.AddSeconds(4))),
            lastIsRemoval
                ? new AppliedEvent.Removed(Removed(userId, "K", T0.AddSeconds(5), id3))
                : new AppliedEvent.Updated(Updated(userId, Snapshot("K", id3, moving: 640, distance: 1900), T0.AddSeconds(5))),
        ];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryArrivalOrder_ProducesTheSameFactsAndMatches_AsTheCorrectOrder(bool lastIsRemoval)
    {
        // Riferimento: l'ordine corretto, per istante, su un utente a parte.
        var referenceUser = await UserWithEntryAsync();
        var referenceEvents = Events(referenceUser, lastIsRemoval);
        await Apply.AllAsync(db, referenceEvents);
        var reference = Normalize(await MatchData.StateAsync(db, referenceUser), referenceEvents);
        var referenceActive = await MatchData.ActiveAsync(db, referenceUser);
        Assert.Equal(lastIsRemoval ? [] : ["Corsa:K:automatic"], referenceActive);
        Assert.Contains(lastIsRemoval ? "|other|" : "|run|", reference);

        Assert.Equal(120, Permutations([0, 1, 2, 3, 4]).Count());
        foreach (var indexes in Permutations([0, 1, 2, 3, 4]))
        {
            var user = await UserWithEntryAsync();
            var events = Events(user, lastIsRemoval);
            await Apply.AllAsync(db, indexes.Select(i => events[i]));

            // Gli id di attivita' sono gli stessi per costruzione (un Guid per evento, ma vince l'ultimo): si confronta la forma, con gli id sostituiti.
            Assert.Equal(reference, Normalize(await MatchData.StateAsync(db, user), events));
        }
    }

    /// <summary>Sostituisce gli id di attivita' degli eventi (diversi a ogni esecuzione) con segnaposto stabili, nell'ordine degli eventi.</summary>
    private static string Normalize(string state, AppliedEvent[] events)
    {
        var ids = events.Select(e => e switch
        {
            AppliedEvent.Stored s => s.Envelope.Data.ActivityId,
            AppliedEvent.Updated u => u.Envelope.Data.ActivityId,
            AppliedEvent.Removed r => r.Envelope.Data.ActivityId,
            _ => Guid.Empty,
        }).ToArray();
        for (var i = 0; i < ids.Length; i++)
        {
            state = state.Replace(ids[i].ToString(), $"<id{i}>", StringComparison.Ordinal);
        }

        return state;
    }

    [Fact]
    public async Task DuplicatedAndInterleavedDeliveries_ProduceTheSameFinalState()
    {
        var user = await UserWithEntryAsync();
        var events = Events(user, lastIsRemoval: false);

        // Ogni evento arriva due volte e in ordine invertito a coppie.
        await Apply.AllAsync(db, [events[4], events[4], events[1], events[0], events[2], events[2], events[3], events[0], events[4]]);

        var fact = await MatchData.FactAsync(db, user, "K");
        Assert.NotNull(fact);
        Assert.Null(fact.DeletedAt);
        Assert.Equal(640, fact.MovingSeconds);
        Assert.Equal(["Corsa:K:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(1, await MatchData.CountAsync(db, "activity_facts", user));
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", user));
    }

    /// <summary>Due attivita' identiche (stesso inizio e stessa durata) per una voce: vince sempre la stessa, qualunque sia l'ordine (spareggio stabile, AC-014).</summary>
    [Fact]
    public async Task TwoIdenticalCandidates_AreResolvedTheSameWayInEveryOrder()
    {
        static AppliedEvent[] Set(Guid user) =>
        [
            new AppliedEvent.Stored(Stored(user, Snapshot("A", Guid.NewGuid()), T0.AddSeconds(1))),
            new AppliedEvent.Stored(Stored(user, Snapshot("B", Guid.NewGuid()), T0.AddSeconds(2))),
            new AppliedEvent.Updated(Updated(user, Snapshot("B", Guid.NewGuid()), T0.AddSeconds(3))),
            new AppliedEvent.Updated(Updated(user, Snapshot("A", Guid.NewGuid()), T0.AddSeconds(4))),
        ];

        // Lo spareggio del Core e' sull'id (ordinale): gli id sono derivati dalla chiave, quindi per ogni utente vince sempre la stessa chiave
        // (quella con l'id minore), qualunque sia l'ordine di arrivo.
        foreach (var indexes in Permutations([0, 1, 2, 3]))
        {
            var user = await UserWithEntryAsync();
            var events = Set(user);
            await Apply.AllAsync(db, indexes.Select(i => events[i]));

            var winner = string.CompareOrdinal(ActivityFactKey.IdFor(user, Source, "A").ToString("D"), ActivityFactKey.IdFor(user, Source, "B").ToString("D")) < 0 ? "A" : "B";
            Assert.Equal([$"Corsa:{winner}:automatic"], await MatchData.ActiveAsync(db, user));
        }
    }

    /// <summary>AC-014: una voce, due corse nello stesso giorno (una compatibile, una molto piu' breve), eventi in ogni ordine: sempre la compatibile.</summary>
    [Fact]
    public async Task Ac014_TwoActivitiesSameDay_TheCompatibleOneIsMatched_InEveryOrder()
    {
        static AppliedEvent[] Set(Guid user) =>
        [
            new AppliedEvent.Stored(Stored(user, Snapshot("long", Guid.NewGuid(), moving: 590, distance: 1750, start: T0), T0.AddSeconds(1))),
            new AppliedEvent.Stored(Stored(user, Snapshot("short", Guid.NewGuid(), moving: 120, distance: 360, start: T0.AddHours(3)), T0.AddSeconds(2))),
            new AppliedEvent.Updated(Updated(user, Snapshot("short", Guid.NewGuid(), moving: 150, distance: 450, start: T0.AddHours(3)), T0.AddSeconds(3))),
        ];

        foreach (var indexes in Permutations([0, 1, 2]))
        {
            var user = await UserWithEntryAsync();
            var events = Set(user);
            await Apply.AllAsync(db, indexes.Select(i => events[i]));

            Assert.Equal(["Corsa:long:automatic"], await MatchData.ActiveAsync(db, user));
        }
    }
}
