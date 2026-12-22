using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// La chiusura dei dati caricati dal matching (T16, rinforzo di T18): <c>MatchingService.LoadAsync</c> carica le voci e i fatti della finestra, poi TUTTE le righe di abbinamento
/// che li toccano e, ripetutamente, le voci e i fatti che quelle righe nominano, fino a un punto fisso. Con una sola passata una voce lontana, trascinata nel calcolo da una riga
/// dissolta, risultava "libera" perche' la sua riga automatica verso un altro fatto (non caricato) era rimasta fuori: l'abbinamento nuovo violava l'indice univoco
/// (23505) e l'evento falliva.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Matching")]
public sealed class MatchingClosureTests(TimescaleFixture db)
{
    private static readonly DateOnly Near = new(2026, 3, 1);
    private static readonly DateOnly Far = new(2026, 4, 20);
    private static readonly DateTimeOffset FarStart = new(2026, 4, 20, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Fatto FA al 5 marzo, spostato da un aggiornamento al 1 marzo (finestra +-3 giorni: 26 feb - 4 mar). La voce L (2 marzo) ha una riga dissolta verso il fatto lontano F, e FA
    /// una riga dissolta verso la voce lontana E (20 aprile). E ha un abbinamento AUTOMATICO con G (anch'esso del 20 aprile e perfetto), che dalla finestra si raggiunge solo
    /// a due passi: finestra -> E (via FA) -> G (via E). F e' perfetto per E, ma E e' gia' abbinata a G.
    /// </summary>
    [Fact]
    public async Task AnUpdateWhoseWindowReachesAFarEntryThroughADissolvedRow_KeepsItsAutomaticMatch_AndDoesNotViolateTheUniqueIndex()
    {
        var user = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext-f", start: FarStart, moving: 700, distance: 2000), T0);   // scarto 17% e 11%: punteggio inferiore a G (1,0)
        await Apply.StoredAsync(db, user, Snapshot("ext-g", start: FarStart.AddMinutes(5)), T0);
        await Apply.StoredAsync(db, user, Snapshot("ext-fa", start: new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero), moving: 3000, distance: 9000), T0);
        var entryE = await EntrySeed.RunAsync(db, user, Far, "E-lontana");
        var entryL = await EntrySeed.RunAsync(db, user, new DateOnly(2026, 3, 2), "L-vicina");
        var f = (await MatchData.FactAsync(db, user, "ext-f"))!;
        var g = (await MatchData.FactAsync(db, user, "ext-g"))!;
        var fa = (await MatchData.FactAsync(db, user, "ext-fa"))!;
        await CalendarSql.SeedMatchAsync(db, user, entryE, g.Id, "automatic", 1.0);
        await CalendarSql.SeedMatchAsync(db, user, entryL, f.Id, "dissolved");
        await CalendarSql.SeedMatchAsync(db, user, entryE, fa.Id, "dissolved");
        Assert.Equal(["E-lontana:ext-g:automatic"], await MatchData.ActiveAsync(db, user));

        // FA passa al 1 marzo: la finestra comprende L e FA, non E, F e G.
        await Apply.UpdatedAsync(db, user, Snapshot("ext-fa", start: new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), moving: 3000, distance: 9000), T0.AddHours(5));

        Assert.True(new[] { "E-lontana:ext-g:automatic" }.SequenceEqual(await MatchData.ActiveAsync(db, user)), string.Join(" ; ", (await MatchData.MatchesAsync(db, user)).Select(m => $"{m.EntryTitle}:{m.ExternalId}:{m.State}:{m.Reason}:{m.Score}")));   // E resta con G: F non la sottrae
        Assert.Equal(Near, (await MatchData.FactAsync(db, user, "ext-fa"))!.Day);
        var matches = await MatchData.MatchesAsync(db, user);
        Assert.Equal(3, matches.Count);   // nessuna riga nuova: ne' E-F ne' L-FA (L e FA sono su giorni diversi e fuori tolleranza)
    }

    /// <summary>
    /// Una catena di tre giri: finestra -> F e F2 (righe dissolte di L) -> X (riga dissolta X-F) -> G (riga AUTOMATICA X-G). X e' perfetta per F2, ma e' abbinata a G (migliore):
    /// solo seguendo la catena fino in fondo si vede che X non e' libera. Il punto fisso la raggiunge, con qualunque numero di giri entro il tetto.
    /// </summary>
    [Fact]
    public async Task AChainOfThreeRounds_IsFollowedToItsEnd_AndTheFarEntryKeepsItsMatch()
    {
        var user = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext-f", start: FarStart, moving: 3000, distance: 9000), T0);
        await Apply.StoredAsync(db, user, Snapshot("ext-f2", start: FarStart.AddMinutes(1), moving: 700, distance: 2000), T0);
        await Apply.StoredAsync(db, user, Snapshot("ext-g", start: FarStart.AddMinutes(5)), T0);
        await Apply.StoredAsync(db, user, Snapshot("ext-fa", start: new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero), moving: 3000, distance: 9000), T0);
        var entryX = await EntrySeed.RunAsync(db, user, Far, "X-lontana");
        var entryL = await EntrySeed.RunAsync(db, user, new DateOnly(2026, 3, 2), "L-vicina");
        var f = (await MatchData.FactAsync(db, user, "ext-f"))!;
        var f2 = (await MatchData.FactAsync(db, user, "ext-f2"))!;
        var g = (await MatchData.FactAsync(db, user, "ext-g"))!;
        var fa = (await MatchData.FactAsync(db, user, "ext-fa"))!;
        await CalendarSql.SeedMatchAsync(db, user, entryL, fa.Id, "dissolved");
        await CalendarSql.SeedMatchAsync(db, user, entryL, f.Id, "dissolved");     // giro 1: la finestra -> F
        await CalendarSql.SeedMatchAsync(db, user, entryL, f2.Id, "dissolved");    // giro 1: la finestra -> F2
        await CalendarSql.SeedMatchAsync(db, user, entryX, f.Id, "dissolved");     // giro 2: F -> X
        await CalendarSql.SeedMatchAsync(db, user, entryX, g.Id, "automatic", 1.0);   // giro 3: X -> G

        await Apply.UpdatedAsync(db, user, Snapshot("ext-fa", start: new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero), moving: 3000, distance: 9000), T0.AddHours(5));

        Assert.Equal(["X-lontana:ext-g:automatic"], await MatchData.ActiveAsync(db, user));
    }
}
