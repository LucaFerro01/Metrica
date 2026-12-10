using System.Diagnostics;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Tetto di valori del profilo per (utente, tipo) e costo della verifica di coerenza tra FC a riposo e massima al tetto (REQ-007, REQ-009):
/// oltre il tetto un valore con una data nuova e' rifiutato con 409 e un <c>type</c> fisso; la correzione di un valore esistente e la
/// cancellazione restano possibili; gli altri tipi e gli altri utenti non sono toccati.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Profile")]
public sealed class ProfileValueLimitTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset ApiNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Inserisce <paramref name="count"/> valori numerici dal 2000-01-01, uno al giorno (come superutente: l'API non permetterebbe di arrivarci in fretta).</summary>
    private Task FillAsync(Guid user, string kind, int count, double value) =>
        AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.profile_values (id, user_id, kind, valid_from, value_number, created_at)
            SELECT gen_random_uuid(), @u, @k, DATE '2000-01-01' + g, @v, now() FROM generate_series(0, @n - 1) AS g
            """,
            ("u", user), ("k", kind), ("v", value), ("n", count));

    [Fact]
    public void TheCapIsAboutOneThousandValuesPerKind() => Assert.Equal(1000, ProfileLimits.MaxValuesPerKind);

    [Fact]
    public async Task AtTheCap_ANewDateIsRefusedWithAFixedConflict_ButACorrectionOfAnExistingDateIsAccepted()
    {
        await MigratedDatabase.EnsureAsync(db);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await FillAsync(user, "weight", ProfileLimits.MaxValuesPerKind - 1, 70);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        // Il 1000-esimo valore e' ancora accettato; il 1001-esimo no.
        var last = await rig.PutValueAsync(user, "weight", "2026-01-01", 71);
        Assert.Equal(201, last.Code);
        var refused = await rig.PutValueAsync(user, "weight", "2026-01-02", 72);
        Assert.Equal(409, refused.Code);
        Assert.Equal("profile-value-limit", refused.ProblemCode);
        Assert.Equal("application/problem+json", refused.ContentType);
        Assert.DoesNotContain("weight", refused.Body, StringComparison.Ordinal);
        Assert.Equal(ProfileLimits.MaxValuesPerKind, (await ApiData.ValuesAsync(db, user, "weight")).Count);

        // Correggere un valore esistente (stessa data) non aumenta il numero: ammesso. Stessa richiesta ripetuta: ammessa.
        Assert.Equal(200, (await rig.PutValueAsync(user, "weight", "2026-01-01", 73)).Code);
        Assert.Equal(200, (await rig.PutValueAsync(user, "weight", "2026-01-01", 73)).Code);

        // Gli altri tipi e gli altri utenti non sono toccati.
        Assert.Equal(201, (await rig.PutValueAsync(user, "height", "2026-01-02", 180)).Code);
        Assert.Equal(201, (await rig.PutValueAsync(other, "weight", "2026-01-02", 72)).Code);

        // Dopo una cancellazione si torna sotto il tetto.
        var anyId = (await ApiData.ValuesAsync(db, user, "weight"))[0].Id;
        Assert.Equal(204, (await rig.DeleteAsync(user, $"/profile/values/{anyId}")).Code);
        Assert.Equal(201, (await rig.PutValueAsync(user, "weight", "2026-01-02", 72)).Code);
    }

    [Fact]
    public async Task ConfirmingAProposalAtTheCap_IsTheSameFixedConflict_AndTheProposalStaysPending()
    {
        await MigratedDatabase.EnsureAsync(db);
        var user = Guid.NewGuid();
        await FillAsync(user, "ftp", ProfileLimits.MaxValuesPerKind, 250);
        var proposal = await ApiData.InsertProposalAsync(db, user, "ftp", 300);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var response = await rig.PostAsync(user, $"/profile/proposals/{proposal}/confirm");

        Assert.Equal(409, response.Code);
        Assert.Equal("profile-value-limit", response.ProblemCode);
        Assert.Equal("pending", await ApiData.ProposalStatusAsync(db, proposal));
        Assert.Equal(ProfileLimits.MaxValuesPerKind, (await ApiData.ValuesAsync(db, user, "ftp")).Count);
    }

    [Fact]
    public async Task AtTheCap_TheHeartRateConsistencyCheckOfAWriteIsFast()
    {
        await MigratedDatabase.EnsureAsync(db);
        var user = Guid.NewGuid();
        await FillAsync(user, "hr_max", ProfileLimits.MaxValuesPerKind - 1, 190);
        await FillAsync(user, "hr_rest", ProfileLimits.MaxValuesPerKind, 50);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        await rig.GetAsync(user, "/profile");   // riscalda l'host

        var watch = Stopwatch.StartNew();
        var accepted = await rig.PutValueAsync(user, "hr_max", "2026-01-01", 185);
        var rejected = await rig.PutValueAsync(user, "hr_rest", "2000-01-01", 199);
        watch.Stop();

        Assert.Equal(201, accepted.Code);
        Assert.Equal(400, rejected.Code);   // la FC a riposo non sarebbe inferiore a quella massima
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"troppo lento: {watch.Elapsed}");
    }

    [Fact]
    public void TheLinearConsistencyCheck_GivesTheSameAnswerAsTheDirectDefinition_OnRandomHistories()
    {
        var random = new Random(20261210);
        for (var round = 0; round < 3000; round++)
        {
            var max = RandomHistory(random);
            var rest = RandomHistory(random);

            Assert.Equal(Reference(max, rest), ProfileLimits.IsHeartRateConsistent(max, rest));
        }
    }

    [Fact]
    public void TheLinearConsistencyCheck_AtTheCapOnBothSeries_ScalesLinearly()
    {
        var first = new DateOnly(2000, 1, 1);
        (DateOnly, double)[] max = [.. Enumerable.Range(0, ProfileLimits.MaxValuesPerKind).Select(i => (first.AddDays(i * 2), 190.0))];
        (DateOnly, double)[] rest = [.. Enumerable.Range(0, ProfileLimits.MaxValuesPerKind).Select(i => (first.AddDays((i * 2) + 1), 50.0))];

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            Assert.True(ProfileLimits.IsHeartRateConsistent(max, rest));
        }

        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"200 verifiche con 2 x 1000 valori: {watch.Elapsed}");
    }

    private static (DateOnly ValidFrom, double Value)[] RandomHistory(Random random)
    {
        var count = random.Next(0, 7);
        var dates = Enumerable.Range(0, 12).OrderBy(_ => random.Next()).Take(count).ToArray();
        return [.. dates.Select(d => (new DateOnly(2026, 1, 1).AddDays(d * 5), (double)random.Next(40, 200)))];
    }

    /// <summary>Definizione diretta (quadratica): a ogni data in cui cambia uno dei due il riposo deve essere inferiore al massimo.</summary>
    private static bool Reference((DateOnly ValidFrom, double Value)[] max, (DateOnly ValidFrom, double Value)[] rest)
    {
        if (max.Length == 0 || rest.Length == 0)
        {
            return true;
        }

        static double InForce((DateOnly ValidFrom, double Value)[] values, DateOnly date)
        {
            var sorted = values.OrderBy(v => v.ValidFrom).ToList();
            var chosen = sorted[0];
            foreach (var candidate in sorted)
            {
                if (candidate.ValidFrom <= date)
                {
                    chosen = candidate;
                }
            }

            return chosen.Value;
        }

        return max.Concat(rest).Select(v => v.ValidFrom).Distinct().All(date => InForce(rest, date) < InForce(max, date));
    }
}
