using System.Text;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// I limiti di REQ-042 sull'API: 500 template, 200 step per documento, 50 piani, 104 settimane per piano, 5000 voci di calendario, e il corpo massimo delle scritture.
/// I limiti gia' provati a fondo altrove (500 template: TemplateEndpointsTests; 200 step dei template: TemplateValidationTests; 50 piani: PlanEndpointsTests; 5000 voci:
/// CalendarEndpointsTests e PlanApplyTests) non si ripetono: qui mancano i 200 step di una VOCE, le 104 settimane DI UN PIANO e il registro, che costringe ogni nuova
/// operazione di creazione a dichiarare il proprio limite (e un test che lo prova).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Limits")]
public sealed class LimitsTests(TimescaleFixture db)
{
    private const int BodyLimit = 256 * 1024;

    /// <summary>
    /// Per ogni operazione che aggiunge una risorsa (creazione, copia, applicazione di un piano): il limite che la governa e il test che lo prova. Un'operazione di creazione
    /// nuova nel registro senza una riga qui fa fallire <see cref="EveryCreatingOperation_DeclaresItsLimit_AndTheTestThatProvesIt"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ResourceLimits = new Dictionary<string, string>
    {
        ["CreateTemplate"] = "500 template per utente: TemplateEndpointsTests",
        ["CreateCalendarEntry"] = "5000 voci per utente: CalendarEndpointsTests",
        ["CopyCalendarEntry"] = "5000 voci per utente: CalendarEndpointsTests",
        ["ApplyPlan"] = "5000 voci per utente: PlanApplyTests",
        ["CreatePlan"] = "50 piani per utente: PlanEndpointsTests",
        ["DraftPlan"] = "senza stato: nessuna risorsa creata (corpo massimo 256 KiB e 104 settimane: LimitsTests)",
    };

    private static string Steps(int count) =>
        $$"""{"schemaVersion":1,"sport":"run","nodes":[{{string.Join(",", Enumerable.Repeat("""{"type":"step","kind":"work","duration":{"kind":"time","value":600}}""", count))}}]}""";

    /// <summary>Un piano di <paramref name="weeks"/> settimane: mesocicli di base da 4 microcicli, e un eventuale ultimo da una settimana (scarico).</summary>
    private static string PlanOf(int weeks, string template)
    {
        string Week() => PlanSamples.Micro(300, 5, false, PlanSamples.Work(0, template));
        var mesocycles = Enumerable.Range(0, weeks / 4).Select(_ => PlanSamples.Meso("base", [Week(), Week(), Week(), Week()])).ToList();
        if (weeks % 4 != 0)
        {
            mesocycles.Add(PlanSamples.Meso("recovery", Enumerable.Range(0, weeks % 4).Select(_ => Week())));
        }

        return PlanSamples.Document("run", mesocycles);
    }

    private static int WeeksOf(ApiReply plan) =>
        plan.Doc().GetProperty("mesocycles").EnumerateArray().Sum(m => m.GetProperty("microcycles").GetArrayLength());

    [Fact]
    public void EveryCreatingOperation_DeclaresItsLimit_AndTheTestThatProvesIt()
    {
        var creating = ApiOps.All.Where(o => o.Kind is OpKind.Create or OpKind.Stateless || o.Operation is "CopyCalendarEntry" or "ApplyPlan")
            .Select(o => o.Operation).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(ResourceLimits.Keys.Order(StringComparer.Ordinal), creating);
        Assert.All(ResourceLimits.Values, v => Assert.False(string.IsNullOrWhiteSpace(v)));
    }

    [Fact]
    public async Task AnEntryDocument_Accepts200Steps_AndRejects201_OnCreateAndReplace()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var ok = await rig.PostEntryAsync(user, CalendarSamples.NewEntry("2026-03-02", "Duecento", "run", Steps(200)));
        Assert.Equal(201, ok.Code);

        var many = await rig.PostEntryAsync(user, CalendarSamples.NewEntry("2026-03-02", "Duecentouno", "run", Steps(201)));
        Assert.Equal(400, many.Code);
        Assert.Equal("validation-failed", many.ProblemCode);
        Assert.Equal(["document.nodes=too-many-steps"], many.FieldErrors);

        var replaceMany = await rig.PutEntryAsync(user, ok.Id, CalendarSamples.Replace("Ancora", "run", Steps(201)), ok.ETag);
        Assert.Equal(400, replaceMany.Code);
        Assert.Equal(["document.nodes=too-many-steps"], replaceMany.FieldErrors);
        Assert.Equal(200, (await rig.PutEntryAsync(user, ok.Id, CalendarSamples.Replace("Ancora", "run", Steps(200)), ok.ETag)).Code);
    }

    [Fact]
    public async Task APlan_Accepts104Weeks_AndRejects105_OnCreateAndReplace()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = await rig.RunTemplateAsync(user, "Facile");
        var t = template.ToString("D");

        var ok = await rig.PostPlanAsync(user, PlanSamples.Body("Due anni", "run", PlanOf(104, t)));
        Assert.True(ok.Code == 201, $"{ok.Code} {ok.Body}");
        Assert.Equal(104, WeeksOf(await rig.GetPlanAsync(user, ok.Id)));

        var over = await rig.PostPlanAsync(user, PlanSamples.Body("Troppo lungo", "run", PlanOf(105, t)));
        Assert.Equal(400, over.Code);
        Assert.Equal("validation-failed", over.ProblemCode);
        Assert.Contains(over.FieldErrors, e => e.StartsWith("document.mesocycles=", StringComparison.Ordinal));

        var replaceOver = await rig.PutPlanAsync(user, ok.Id, PlanSamples.Body("Troppo lungo", "run", PlanOf(105, t)), ok.ETag);
        Assert.Equal(400, replaceOver.Code);
        Assert.Contains(replaceOver.FieldErrors, e => e.StartsWith("document.mesocycles=", StringComparison.Ordinal));
        Assert.Equal(104, WeeksOf(await rig.GetPlanAsync(user, ok.Id)));   // il rifiuto non ha toccato il piano

        // 104 settimane si applicano interamente (416 voci con due allenamenti... qui uno a settimana: 104 voci).
        var applied = await rig.ApplyAsync(user, ok.Id, "2026-10-05", ok.ETag);
        Assert.True(applied.Code == 200, $"{applied.Code} {applied.Body}");
    }

    [Fact]
    public async Task EveryWriteWithABody_RejectsABodyOverTheLimit_With400_ForEveryOperationOfTheRegistry()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var world = await World.CreateAsync(db, rig, Guid.NewGuid());
        var huge = $$"""{"name":"Grande","description":"{{new string('x', BodyLimit)}}"}""";
        Assert.True(Encoding.UTF8.GetByteCount(huge) > BodyLimit);
        var before = await world.SnapshotAsync(rig);

        var exercised = new List<string>();
        foreach (var op in ApiOps.All.Where(o => o.Body is not null))
        {
            var etag = op.IfMatch ? await world.ETagAsync(rig, op.Subject) : null;
            var reply = await op.SendAsync(rig, world.User, world, etag, body: huge);

            Assert.True(reply.Code is 400 or 413, $"{op.Key}: corpo oltre il limite -> {reply.Code} {reply.Body.Length}");
            Assert.StartsWith("urn:metrica:problem:", reply.Json.GetProperty("type").GetString(), StringComparison.Ordinal);
            exercised.Add(op.Operation);
        }

        Assert.Equal(ApiOps.All.Where(o => o.Body is not null).Select(o => o.Operation), exercised);
        Assert.Equal(before, await world.SnapshotAsync(rig));
    }
}
