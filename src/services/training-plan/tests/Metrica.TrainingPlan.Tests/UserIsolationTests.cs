using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Isolamento per utente nelle query (REQ-043): <see cref="UserScope.ForUser"/> restituisce solo le righe dell'utente, per ogni tabella con proprietario.</summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Schema")]
[Trait("Area", "Isolation")]
[Trait("Needs", "Migration")]
public sealed class UserIsolationTests(TimescaleFixture db)
{
    [Fact]
    public async Task ForUser_ReturnsOnlyTheRowsOfThatUser_ForEveryOwnedTable()
    {
        await MigratedDatabase.EnsureAsync(db);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var aliceEntry = TrainingPlanSql.Entry(alice);
        var bobEntry = TrainingPlanSql.Entry(bob);
        var aliceFact = TrainingPlanSql.Fact(alice);
        var bobFact = TrainingPlanSql.Fact(bob);

        await using (var seed = MigratedDatabase.NewContext(db))
        {
            seed.WorkoutTemplates.AddRange(TrainingPlanSql.Template(alice), TrainingPlanSql.Template(bob), TrainingPlanSql.Template(bob));
            seed.Plans.AddRange(TrainingPlanSql.NewPlan(alice), TrainingPlanSql.NewPlan(bob));
            seed.CalendarEntries.AddRange(aliceEntry, bobEntry);
            seed.ActivityFacts.AddRange(aliceFact, bobFact);
            await seed.SaveChangesAsync();
            seed.Matches.AddRange(
                new Match { Id = Guid.NewGuid(), UserId = alice, CalendarEntryId = aliceEntry.Id, ActivityFactId = aliceFact.Id, State = "manual", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow },
                new Match { Id = Guid.NewGuid(), UserId = bob, CalendarEntryId = bobEntry.Id, ActivityFactId = bobFact.Id, State = "automatic", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
        }

        await using var context = MigratedDatabase.NewContext(db);
        Assert.Equal(1, await context.WorkoutTemplates.ForUser(alice).CountAsync());
        Assert.Equal(2, await context.WorkoutTemplates.ForUser(bob).CountAsync());
        Assert.All(await context.Plans.ForUser(alice).ToListAsync(), p => Assert.Equal(alice, p.UserId));
        Assert.Equal(aliceEntry.Id, (await context.CalendarEntries.ForUser(alice).SingleAsync()).Id);
        Assert.Equal(bobFact.Id, (await context.ActivityFacts.ForUser(bob).SingleAsync()).Id);
        Assert.Equal("manual", (await context.Matches.ForUser(alice).SingleAsync()).State);
        Assert.Equal("automatic", (await context.Matches.ForUser(bob).SingleAsync()).State);
    }

    [Fact]
    public async Task ForUser_OfAnUnknownUser_IsEmpty_AndAnotherUsersIdDoesNotFindTheRow()
    {
        await MigratedDatabase.EnsureAsync(db);
        var owner = Guid.NewGuid();
        var template = TrainingPlanSql.Template(owner);
        await using (var seed = MigratedDatabase.NewContext(db))
        {
            seed.WorkoutTemplates.Add(template);
            await seed.SaveChangesAsync();
        }

        await using var context = MigratedDatabase.NewContext(db);
        Assert.Empty(await context.WorkoutTemplates.ForUser(Guid.NewGuid()).ToListAsync());
        Assert.Null(await context.WorkoutTemplates.ForUser(Guid.NewGuid()).FirstOrDefaultAsync(t => t.Id == template.Id));
        Assert.NotNull(await context.WorkoutTemplates.ForUser(owner).FirstOrDefaultAsync(t => t.Id == template.Id));
    }
}
