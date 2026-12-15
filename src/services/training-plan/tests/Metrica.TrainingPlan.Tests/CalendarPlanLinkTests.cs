using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Collegamento di una voce al piano (REQ-012): <c>planId</c> e <c>phase</c> si leggono se presenti (qui preparati in SQL: i piani li genera T15),
/// le voci create dall'atleta non li hanno, spostare o modificare li conserva, copiare li toglie, e cancellando il piano la voce resta senza piano.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Calendar")]
public sealed class CalendarPlanLinkTests(TimescaleFixture db)
{
    private const string Day = "2026-09-20";

    private async Task<(Guid Plan, Guid Entry)> SeedAsync(Guid user, string phase = "base", bool edited = false)
    {
        var plan = Guid.NewGuid();
        var entry = Guid.NewGuid();
        await TrainingPlanSql.InsertPlanAsync(db, plan, user);
        await CalendarSql.SeedEntryAsync(db, user, DateOnly.Parse(Day), "Da piano", id: entry, planId: plan, phase: phase, edited: edited);
        return (plan, entry);
    }

    [Fact]
    public async Task APlanEntry_ReturnsPlanIdAndPhase_InTheListAndTheDetail()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var (plan, entry) = await SeedAsync(user, "taper");

        var list = await rig.CalendarAsync(user, Day, Day);
        var detail = await rig.GetEntryAsync(user, entry);

        var item = list.Entry(entry);
        Assert.Equal(plan, item.GetProperty("planId").GetGuid());
        Assert.Equal("taper", item.GetProperty("phase").GetString());
        Assert.False(item.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(plan, detail.Json.GetProperty("planId").GetGuid());
        Assert.Equal("taper", detail.Json.GetProperty("phase").GetString());
    }

    [Fact]
    public async Task AnEntryCreatedByTheAthlete_HasNoPlanLink()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Ac001());

        var fromDocument = await rig.CreateEntryAsync(user, CalendarSamples.Run(Day));
        var fromTemplate = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(Day, template.Id));

        var list = await rig.CalendarAsync(user, Day, Day);
        foreach (var id in new[] { fromDocument.Id, fromTemplate.Id })
        {
            Assert.Equal(JsonValueKind.Null, list.Entry(id).GetProperty("planId").ValueKind);
            Assert.Equal(JsonValueKind.Null, list.Entry(id).GetProperty("phase").ValueKind);
        }
    }

    [Fact]
    public async Task DeletingThePlan_KeepsTheEntry_WithoutPlanOrPhase_AndItStaysReadableAndEditable()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var (plan, entry) = await SeedAsync(user);
        Assert.Equal(1, (await rig.GetEntryAsync(user, entry)).Json.GetProperty("version").GetInt32());

        var deleted = await TrainingPlanSql.ExecuteAsync(db, "DELETE FROM training_plan.plans WHERE id = @p", ("p", plan));

        Assert.Equal(1, deleted);
        var list = await rig.CalendarAsync(user, Day, Day);
        var item = list.Entry(entry);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("planId").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("phase").ValueKind);   // la fase senza piano non ha senso: non si mostra
        Assert.Equal("Da piano", item.GetProperty("title").GetString());
        var detail = await rig.GetEntryAsync(user, entry);
        Assert.Equal(200, detail.Code);
        Assert.Equal(200, (await rig.MoveAsync(user, entry, CalendarSamples.DayBody("2026-09-21"), detail.ETag)).Code);
    }

    [Fact]
    public async Task MoveAndPut_KeepThePlanLink_AndSetEditedByUser_CopyDropsIt()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var (plan, entry) = await SeedAsync(user, "peak");

        var moved = await rig.MoveAsync(user, entry, CalendarSamples.DayBody("2026-09-21"), "\"1\"");
        Assert.Equal(200, moved.Code);
        Assert.Equal(plan, moved.Json.GetProperty("planId").GetGuid());
        Assert.Equal("peak", moved.Json.GetProperty("phase").GetString());
        Assert.True(moved.Json.GetProperty("editedByUser").GetBoolean());

        var put = await rig.PutEntryAsync(user, entry, CalendarSamples.Replace("Rivista", "run", TemplateSamples.MinimalDocument), moved.ETag);
        Assert.Equal(200, put.Code);
        Assert.Equal(plan, put.Json.GetProperty("planId").GetGuid());
        Assert.Equal("peak", put.Json.GetProperty("phase").GetString());

        var copy = await rig.CopyAsync(user, entry, CalendarSamples.DayBody("2026-09-22"), put.ETag);
        Assert.Equal(201, copy.Code);
        Assert.Equal(JsonValueKind.Null, copy.Json.GetProperty("planId").ValueKind);
        Assert.Equal(JsonValueKind.Null, copy.Json.GetProperty("phase").ValueKind);
        Assert.False(copy.Json.GetProperty("editedByUser").GetBoolean());
        Assert.Equal(plan, (await rig.GetEntryAsync(user, entry)).Json.GetProperty("planId").GetGuid());
    }

    [Fact]
    public async Task APlanEntryAlreadyEditedByHand_StaysEdited_AfterAnotherMove()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var (_, entry) = await SeedAsync(user, "base", edited: true);

        var moved = await rig.MoveAsync(user, entry, CalendarSamples.DayBody("2026-09-23"), "\"1\"");

        Assert.True(moved.Json.GetProperty("editedByUser").GetBoolean());
    }
}
