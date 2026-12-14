using Microsoft.EntityFrameworkCore;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// <c>version</c> come token di concorrenza (DEC-017): incrementata da <c>SaveChanges</c> del DbContext per le entita' versionate modificate,
/// mai per salvataggi senza modifiche, e una versione superata dà <see cref="DbUpdateConcurrencyException"/>.
/// Il database e' creato dalla migrazione: finche' non esiste, questi test sono rossi (previsto).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Schema")]
[Trait("Needs", "Migration")]
public sealed class VersionTests(TimescaleFixture db)
{
    public static TheoryData<string> Kinds => ["template", "plan", "entry"];

    /// <summary>Crea la riga (versione 1) e restituisce l'id.</summary>
    private async Task<Guid> SeedAsync(string kind, Guid userId)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        Guid id;
        switch (kind)
        {
            case "template": var t = TrainingPlanSql.Template(userId); context.WorkoutTemplates.Add(t); id = t.Id; break;
            case "plan": var p = TrainingPlanSql.NewPlan(userId); context.Plans.Add(p); id = p.Id; break;
            default: var e = TrainingPlanSql.Entry(userId); context.CalendarEntries.Add(e); id = e.Id; break;
        }

        await context.SaveChangesAsync();
        return id;
    }

    /// <summary>Carica la riga, ne cambia un campo e restituisce il numero di versione in memoria dopo il salvataggio.</summary>
    private static async Task<int> ModifyAsync(TrainingPlanDbContext context, string kind, Guid id)
    {
        switch (kind)
        {
            case "template":
                var t = await context.WorkoutTemplates.SingleAsync(x => x.Id == id);
                t.Name += "+";
                await context.SaveChangesAsync();
                return t.Version;
            case "plan":
                var p = await context.Plans.SingleAsync(x => x.Id == id);
                p.Name += "+";
                await context.SaveChangesAsync();
                return p.Version;
            default:
                var e = await context.CalendarEntries.SingleAsync(x => x.Id == id);
                e.Title += "+";
                await context.SaveChangesAsync();
                return e.Version;
        }
    }

    private async Task<int> StoredVersionAsync(string kind, Guid id)
    {
        var table = kind switch { "template" => "workout_templates", "plan" => "plans", _ => "calendar_entries" };
        return Convert.ToInt32(await TrainingPlanSql.ScalarAsync(db, $"SELECT version FROM training_plan.{table} WHERE id = @id", ("id", id)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task NewRows_StartAtVersion1(string kind)
    {
        var id = await SeedAsync(kind, Guid.NewGuid());

        Assert.Equal(1, await StoredVersionAsync(kind, id));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task EachModification_IncrementsTheVersionByOne(string kind)
    {
        var id = await SeedAsync(kind, Guid.NewGuid());

        await using (var first = MigratedDatabase.NewContext(db))
        {
            Assert.Equal(2, await ModifyAsync(first, kind, id));
        }

        await using (var second = MigratedDatabase.NewContext(db))
        {
            Assert.Equal(3, await ModifyAsync(second, kind, id));
        }

        Assert.Equal(3, await StoredVersionAsync(kind, id));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ASaveWithoutChanges_DoesNotIncrementTheVersion(string kind)
    {
        var id = await SeedAsync(kind, Guid.NewGuid());

        await using (var context = MigratedDatabase.NewContext(db))
        {
            _ = kind switch
            {
                "template" => await context.WorkoutTemplates.SingleAsync(x => x.Id == id) is not null,
                "plan" => await context.Plans.SingleAsync(x => x.Id == id) is not null,
                _ => await context.CalendarEntries.SingleAsync(x => x.Id == id) is not null,
            };

            Assert.Equal(0, await context.SaveChangesAsync());
        }

        Assert.Equal(1, await StoredVersionAsync(kind, id));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AStaleVersion_RaisesDbUpdateConcurrencyException_AndKeepsTheOtherWriter(string kind)
    {
        var id = await SeedAsync(kind, Guid.NewGuid());

        await using var stale = MigratedDatabase.NewContext(db);
        switch (kind)   // il lettore "vecchio" carica la riga alla versione 1
        {
            case "template": _ = await stale.WorkoutTemplates.SingleAsync(x => x.Id == id); break;
            case "plan": _ = await stale.Plans.SingleAsync(x => x.Id == id); break;
            default: _ = await stale.CalendarEntries.SingleAsync(x => x.Id == id); break;
        }

        await using (var other = MigratedDatabase.NewContext(db))
        {
            Assert.Equal(2, await ModifyAsync(other, kind, id));   // un altro scrittore porta la riga alla versione 2
        }

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () =>
        {
            switch (kind)
            {
                case "template": stale.WorkoutTemplates.Local.Single().Name = "perso"; break;
                case "plan": stale.Plans.Local.Single().Name = "perso"; break;
                default: stale.CalendarEntries.Local.Single().Title = "perso"; break;
            }

            await stale.SaveChangesAsync();
        });
        Assert.Equal(2, await StoredVersionAsync(kind, id));
    }

    /// <summary>Come fara' l'<c>If-Match</c>: il chiamante imposta il valore ORIGINALE letto dal client; se e' superato l'UPDATE non trova la riga.</summary>
    [Fact]
    public async Task AnOriginalVersionSetByTheCaller_IsTheOneUsedInTheUpdateCondition()
    {
        var id = await SeedAsync("template", Guid.NewGuid());
        await using (var other = MigratedDatabase.NewContext(db))
        {
            await ModifyAsync(other, "template", id);   // ora la riga e' alla versione 2
        }

        await using var context = MigratedDatabase.NewContext(db);
        var template = await context.WorkoutTemplates.SingleAsync(x => x.Id == id);
        context.Entry(template).Property(x => x.Version).OriginalValue = 1;   // il client aveva l'ETag della versione 1
        template.Name = "cambiato";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
        Assert.Equal(2, await StoredVersionAsync("template", id));

        await using var fresh = MigratedDatabase.NewContext(db);
        var current = await fresh.WorkoutTemplates.SingleAsync(x => x.Id == id);
        fresh.Entry(current).Property(x => x.Version).OriginalValue = 2;   // ETag corretto
        current.Name = "cambiato";
        await fresh.SaveChangesAsync();
        Assert.Equal(3, await StoredVersionAsync("template", id));
    }

    [Fact]
    public async Task EntitiesWithoutAVersion_AreSavedNormally()
    {
        var userId = Guid.NewGuid();
        await using var context = MigratedDatabase.NewContext(db);
        await MigratedDatabase.EnsureAsync(db);
        var fact = TrainingPlanSql.Fact(userId);
        context.ActivityFacts.Add(fact);
        await context.SaveChangesAsync();

        fact.DistanceMeters = 1000;
        Assert.Equal(1, await context.SaveChangesAsync());
    }
}
