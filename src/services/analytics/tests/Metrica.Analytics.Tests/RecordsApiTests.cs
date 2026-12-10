using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// <c>GET /records</c> (REQ-014; AC-013): per ogni sport e finestra il migliore tra le attivita' dell'utente, con attivita' e giorno di
/// provenienza e unita'; una finestra senza dati e' presente con il motivo. Il record segue le modifiche, le cancellazioni e i ricalcoli.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class RecordsApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    private static ActivitySnapshot Ride(double watts, DateTimeOffset start) =>
        Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(1301, power: _ => watts), start, distance: 20_000, moving: 1300);

    private static ActivitySnapshot Run(double speed, DateTimeOffset start) =>
        Streams.Activity(NewExternalId(), Sport.Run, Streams.Build(1301, speed: _ => speed), start, distance: speed * 1300, moving: 1300);

    private async Task StoreAsync(Guid user, ActivitySnapshot data, int second) =>
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, data, T0.AddSeconds(second))));

    private static JsonElement Item(JsonElement records, string sport, string windowKey) =>
        records.Items("items").Single(i => i.Str("sport") == sport && i.Str("windowKey") == windowKey);

    private static void AssertRecord(JsonElement item, double value, Guid activityId, string day, double tolerance = 1e-6)
    {
        Assert.InRange(item.Num("value"), value - tolerance, value + tolerance);
        Assert.Equal(activityId, item.Prop("activityId").GetGuid());
        Assert.Equal(day, item.Str("day"));
        Assert.True(item.IsNull("omittedReason"));
    }

    private static void AssertMissing(JsonElement item)
    {
        Assert.True(item.IsNull("value"));
        Assert.True(item.IsNull("activityId"));
        Assert.True(item.IsNull("day"));
        Assert.Equal("insufficient-data", item.Str("omittedReason"));
    }

    [Fact]
    public async Task Ac013_TheBestOfSeveralActivities_ComesWithItsSourceAndUnit_AndMissingWindowsAreListedWithAReason()
    {
        var user = Guid.NewGuid();
        var (rideA, rideB) = (Ride(250, new DateTimeOffset(2026, 8, 20, 8, 0, 0, TimeSpan.Zero)), Ride(300, new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero)));
        var (runA, runB) = (Run(4.0, new DateTimeOffset(2026, 8, 25, 7, 0, 0, TimeSpan.Zero)), Run(3.5, new DateTimeOffset(2026, 9, 2, 7, 0, 0, TimeSpan.Zero)));
        foreach (var (data, second) in new[] { (rideA, 1), (rideB, 2), (runA, 3), (runB, 4) })
        {
            await StoreAsync(user, data, second);
        }

        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(user, "/records");

        Assert.Equal(200, response.Code);
        var json = response.Json;
        Assert.Equal(AlgorithmInfoVersion(), json.Prop("algorithmVersion").GetInt32());
        Assert.False(json.Prop("recomputing").GetBoolean());

        // Tutte le chiavi del catalogo, nell'ordine run, ride, swim.
        Assert.Equal(
            [
                "run/1km", "run/5km", "run/10km", "run/half", "run/marathon",
                "ride/5s", "ride/1min", "ride/5min", "ride/20min", "ride/60min",
                "swim/100m", "swim/400m", "swim/1500m",
            ],
            json.Items("items").Select(i => $"{i.Str("sport")}/{i.Str("windowKey")}"));
        Assert.All(json.Items("items").Where(i => i.Str("sport") == "ride"), i => Assert.Equal(("power", "W"), (i.Str("kind"), i.Str("unit"))));
        Assert.All(json.Items("items").Where(i => i.Str("sport") != "ride"), i => Assert.Equal(("time", "s"), (i.Str("kind"), i.Str("unit"))));

        // Bici: 300 W (la seconda uscita) batte i 250 W della prima su 5 s, 1, 5 e 20 minuti; il 60 minuti non c'e' (1300 s di stream).
        foreach (var key in new[] { "5s", "1min", "5min", "20min" })
        {
            AssertRecord(Item(json, "ride", key), 300, rideB.ActivityId, "2026-09-01");
        }

        AssertMissing(Item(json, "ride", "60min"));

        // Corsa: 1 km a 4 m/s = 250 s (3,5 m/s darebbe 285,7 s): vince il tempo minore. 5 km = 1250 s; oltre i 5,2 km di stream non c'e' nulla.
        AssertRecord(Item(json, "run", "1km"), 250, runA.ActivityId, "2026-08-25");
        AssertRecord(Item(json, "run", "5km"), 1250, runA.ActivityId, "2026-08-25");
        foreach (var key in new[] { "10km", "half", "marathon" })
        {
            AssertMissing(Item(json, "run", key));
        }

        // Nuoto: nessuna nuotata.
        foreach (var key in new[] { "100m", "400m", "1500m" })
        {
            AssertMissing(Item(json, "swim", key));
        }
    }

    private static int AlgorithmInfoVersion() => Metrica.Analytics.Formulas.AlgorithmInfo.Version;

    [Fact]
    public async Task ATieOnTheValue_GoesToTheOlderActivity()
    {
        var user = Guid.NewGuid();
        var newer = Ride(280, new DateTimeOffset(2026, 9, 5, 8, 0, 0, TimeSpan.Zero));
        var older = Ride(280, new DateTimeOffset(2026, 8, 5, 8, 0, 0, TimeSpan.Zero));
        await StoreAsync(user, newer, 1);
        await StoreAsync(user, older, 2);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var json = (await rig.GetAsync(user, "/records")).Json;

        AssertRecord(Item(json, "ride", "20min"), 280, older.ActivityId, "2026-08-05");
    }

    [Fact]
    public async Task TheRecordFollowsUpdatesDeletionsAndRecomputes()
    {
        var user = Guid.NewGuid();
        var (rideA, rideB) = (Ride(250, new DateTimeOffset(2026, 8, 20, 8, 0, 0, TimeSpan.Zero)), Ride(300, new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero)));
        await StoreAsync(user, rideA, 1);
        await StoreAsync(user, rideB, 2);
        await using var rig = await ApiRig.StartAsync(db, nats);
        AssertRecord(Item((await rig.GetAsync(user, "/records")).Json, "ride", "20min"), 300, rideB.ActivityId, "2026-09-01");

        // La seconda attivita' cambia (200 W): il record torna alla prima.
        var weaker = rideB with { Stream = Streams.Build(1301, power: _ => 200.0) };
        await Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(user, weaker, T0.AddSeconds(10))));
        AssertRecord(Item((await rig.GetAsync(user, "/records")).Json, "ride", "20min"), 250, rideA.ActivityId, "2026-08-20");

        // Si cancella la prima: resta la seconda (200 W).
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(user, rideA.Source, rideA.ExternalId, T0.AddSeconds(20), rideA.ActivityId)));
        AssertRecord(Item((await rig.GetAsync(user, "/records")).Json, "ride", "20min"), 200, rideB.ActivityId, "2026-09-01");

        // Un ricalcolo (cambio di FTP) riscrive i record senza duplicarli ne' perderli.
        await MetricsData.SetFullProfileAsync(db, user);
        Assert.True((await rig.PutValueAsync(user, "ftp", "2026-01-01", 210)).Code is 200 or 201);
        using (var processor = ProcessorRig.Create(db))
        {
            Assert.True(await processor.RunAllAsync() >= 1);
        }

        var after = (await rig.GetAsync(user, "/records")).Json;
        AssertRecord(Item(after, "ride", "20min"), 200, rideB.ActivityId, "2026-09-01");
        Assert.Equal(13, after.Items("items").Count);

        // Cancellata anche l'ultima: tutte le finestre della bici tornano senza dati.
        await Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(user, rideB.Source, rideB.ExternalId, T0.AddSeconds(30), rideB.ActivityId)));
        var empty = (await rig.GetAsync(user, "/records")).Json;
        Assert.All(empty.Items("items"), AssertMissing);
    }

    [Fact]
    public async Task RecordsOfAnotherUser_AreNeverMixedIn()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var bobRide = Ride(400, new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero));
        var aliceRide = Ride(220, new DateTimeOffset(2026, 8, 1, 8, 0, 0, TimeSpan.Zero));
        await StoreAsync(alice, aliceRide, 1);
        await StoreAsync(bob, bobRide, 2);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var aliceRecords = (await rig.GetAsync(alice, "/records")).Json;
        var bobRecords = (await rig.GetAsync(bob, "/records")).Json;

        AssertRecord(Item(aliceRecords, "ride", "20min"), 220, aliceRide.ActivityId, "2026-08-01");
        AssertRecord(Item(bobRecords, "ride", "20min"), 400, bobRide.ActivityId, "2026-09-01");
        Assert.DoesNotContain(bobRide.ActivityId.ToString(), aliceRecords.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCatalogOfWindows_MatchesTheKeysThatTheFormulasProduce()
    {
        foreach (var (sport, formulaSport) in new[]
        {
            ("run", Metrica.Analytics.Formulas.FormulaSport.Run),
            ("ride", Metrica.Analytics.Formulas.FormulaSport.Ride),
            ("swim", Metrica.Analytics.Formulas.FormulaSport.Swim),
        })
        {
            var produced = Metrica.Analytics.Formulas.BestEfforts.Compute(formulaSport, null, null, null, null, null)
                .Select(r => $"{r.Kind}/{r.WindowKey}");
            Assert.Equal(produced, RecordCatalog.Windows(sport).Select(w => $"{w.Kind}/{w.WindowKey}"));
        }

        Assert.Empty(RecordCatalog.Windows("other"));
    }
}
