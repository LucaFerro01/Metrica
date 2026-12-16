using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Matching automatico persistito (REQ-023, REQ-024; AC-013, AC-014; DEC-013): stesso sport e stesso giorno UTC con durata o distanza entro +-30% (inclusa),
/// miglior punteggio, spareggio stabile, uno-a-uno. Gli eventi passano dai gestori veri; le voci sono preparate in SQL (la loro modifica passa dal calendario:
/// vedi <c>MatchLifecycleTests</c>).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Matching")]
public sealed class MatchingTests(TimescaleFixture db)
{
    /// <summary>Corsa di 1200 s e 3600 m (un solo step a tempo a 3 m/s).</summary>
    private const string Run1200 = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":1200},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}""";

    [Fact]
    public async Task Ac013_ARunOnTheSameDayWithACompatibleDuration_IsMatchedAutomatically_WithTheScore()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 660, distance: 0), T0);   // 600 s pianificati: scarto 10%, distanza non confrontabile (0 m)

        var match = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal((entry, "ext-1", "automatic", null), (match.EntryId, match.ExternalId, match.State, match.Reason));
        Assert.Equal(0.9, match.Score!.Value, 6);
    }

    [Theory]
    [InlineData(780, true)]    // +30% esatto: incluso
    [InlineData(781, false)]
    [InlineData(420, true)]    // -30% esatto: incluso
    [InlineData(419, false)]
    public async Task TheToleranceIsPlusOrMinus30Percent_BoundariesIncluded(double moving, bool matched)
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);

        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: moving, distance: 0), T0);

        Assert.Equal(matched ? 1 : 0, (await MatchData.ActiveAsync(db, user)).Count);
    }

    [Fact]
    public async Task ACompatibleDistance_IsEnough_EvenIfTheDurationIsNot()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);

        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 100, distance: 1900), T0);   // 1800 m pianificati: scarto 5,6%

        var match = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal(1 - 100.0 / 1800, match.Score!.Value, 6);
    }

    [Fact]
    public async Task ADifferentDay_ADifferentSport_OrAnUnreadableEntry_AreNotMatchedAutomatically()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day, "Corsa");
        await CalendarSql.SeedEntryAsync(db, user, Day, "Illeggibile", "run", "{}");   // documento senza step: nessun valore pianificato

        await Apply.StoredAsync(db, user, Snapshot("next-day", start: T0.AddDays(1)), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("swim", sport: Sport.Swim), T0.AddSeconds(2));
        Assert.Empty(await MatchData.ActiveAsync(db, user));

        await Apply.StoredAsync(db, user, Snapshot("same-day"), T0.AddSeconds(3));

        Assert.Equal(["Corsa:same-day:automatic"], await MatchData.ActiveAsync(db, user));   // l'illeggibile non e' mai candidata
    }

    [Fact]
    public async Task Ac014_TwoCandidates_TheBestScoreWins_AndTheOtherStaysUnmatched()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);

        await Apply.StoredAsync(db, user, Snapshot("ok", moving: 570, distance: 1700, start: T0), T0.AddSeconds(1));       // scarto minore 5,6%: punteggio 0,944
        await Apply.StoredAsync(db, user, Snapshot("better", moving: 600, distance: 1800, start: T0.AddHours(2)), T0.AddSeconds(2));   // scarto 0: punteggio 1
        await Apply.StoredAsync(db, user, Snapshot("short", moving: 120, distance: 360, start: T0.AddHours(4)), T0.AddSeconds(3));

        Assert.Equal(["Corsa:better:automatic"], await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task OneToOne_AnActivityMatchesAtMostOneEntry_AndAnEntryAtMostOneActivity()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day, "Uno");
        await EntrySeed.RunAsync(db, user, Day, "Due");

        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));

        var active = await MatchData.ActiveAsync(db, user);
        Assert.Single(active);   // due voci identiche, una sola attivita': una sola coppia (lo spareggio e' per id, stabile)

        await Apply.StoredAsync(db, user, Snapshot("ext-2", start: T0.AddHours(1)), T0.AddSeconds(2));

        Assert.Equal(2, (await MatchData.ActiveAsync(db, user)).Count);
        Assert.Equal(2, (await MatchData.MatchesAsync(db, user)).Select(m => m.ExternalId).Distinct().Count());
        Assert.Equal(2, (await MatchData.MatchesAsync(db, user)).Select(m => m.EntryId).Distinct().Count());
    }

    [Fact]
    public async Task TwoEntriesAndTwoActivities_ArePairedByScore_NotByArrivalOrder()
    {
        var user = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Day, "Breve", "run", TemplateSamples.MinimalDocument);      // 600 s, 1800 m
        await CalendarSql.SeedEntryAsync(db, user, Day, "Lunga", "run", Run1200);                              // 1200 s, 3600 m

        await Apply.StoredAsync(db, user, Snapshot("lunga", moving: 1200, distance: 3600, start: T0), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("breve", moving: 600, distance: 1800, start: T0.AddHours(3)), T0.AddSeconds(2));

        Assert.Equal(["Breve:breve:automatic", "Lunga:lunga:automatic"], await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task AnActivityThatBetterFitsAnotherEntry_TakesItOverFromTheFirstOne()
    {
        var user = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Day, "Breve", "run", TemplateSamples.MinimalDocument);
        await CalendarSql.SeedEntryAsync(db, user, Day, "Lunga", "run", Run1200);

        // 640 s sta nella tolleranza di Breve (scarto 6,7%) e non in quella di Lunga (scarto 47%): prima abbinata a Breve.
        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 640, distance: 0), T0.AddSeconds(1));
        Assert.Equal(["Breve:ext-1:automatic"], await MatchData.ActiveAsync(db, user));

        // Aggiornata a 1150 s: ora e' di Lunga (scarto 4,2%); il vecchio abbinamento e' tolto (nessuna memoria: era automatico).
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 1150, distance: 0), T0.AddSeconds(2));
        Assert.Equal(["Lunga:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", user));
    }

    [Fact]
    public async Task TheScoreOfAnAutomaticMatch_FollowsTheUpdatedActivity_WithoutChangingTheEntryVersion()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 660, distance: 0), T0.AddSeconds(1));
        Assert.Equal(0.9, (await MatchData.MatchesAsync(db, user)).Single().Score!.Value, 6);
        var version = await MatchData.VersionAsync(db, entry);

        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 630, distance: 0), T0.AddSeconds(2));

        Assert.Equal(0.95, (await MatchData.MatchesAsync(db, user)).Single().Score!.Value, 6);
        Assert.Equal(version, await MatchData.VersionAsync(db, entry));   // lo stato non e' cambiato: la versione resta
    }
}
