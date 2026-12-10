using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Riservatezza delle letture (REQ-009, REQ-026; AC-022): con sentinelle nei valori del profilo e nello stream, le risposte di lettura non
/// riportano il profilo ne' lo stream (solo i risultati), e nessun log (Trace, comprese le query di EF) contiene valori, identificativi
/// dell'utente o dati di richieste non valide.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ReadPrivacyTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset ApiNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task NoReadResponseCarriesTheProfileOrTheStream_AndNoLogCarriesAnyOfThemOrTheUserId()
    {
        var logs = new CapturingLoggerProvider();
        var user = Guid.NewGuid();
        var data = Streams.Activity(
            $"ext-{Guid.NewGuid():N}",
            Sport.Ride,
            Streams.Build(1801, power: _ => 313.3131, heartRate: _ => 147.7171),
            new DateTimeOffset(2026, 9, 10, 8, 0, 0, TimeSpan.Zero),
            distance: 20_000,
            moving: 1800);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, data, T0.AddSeconds(1))));
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow, logs, traceLogs: true);
        string[] profileSecrets = ["77.31337", "181.23456", "1983-04-27", "197.4242", "43.5151", "287.6543", "1.3737", "3.9191"];
        var puts = new[]
        {
            await rig.PutValueAsync(user, "weight", "2026-01-01", 77.31337),
            await rig.PutValueAsync(user, "height", "2026-01-01", 181.23456),
            await rig.PutValueAsync(user, "birth_date", "2026-01-01", "1983-04-27"),
            await rig.PutValueAsync(user, "sex", "2026-01-01", "female"),
            await rig.PutValueAsync(user, "hr_max", "2026-01-01", 197.4242),
            await rig.PutValueAsync(user, "hr_rest", "2026-01-01", 43.5151),
            await rig.PutValueAsync(user, "css", "2026-01-01", 1.3737),
            await rig.PutValueAsync(user, "run_threshold_pace", "2026-01-01", 3.9191),
            await rig.PutValueAsync(user, "ftp", "2026-01-01", 287.6543),
        };
        Assert.All(puts, r => Assert.True(r.Code is 200 or 201, r.Body));

        var reads = new[]
        {
            await rig.GetAsync(user, $"/activities/{data.ActivityId}/metrics"),
            await rig.GetAsync(user, "/load?from=2026-08-01&to=2026-09-15"),
            await rig.GetAsync(user, "/summaries?period=week&from=2026-08-01&to=2026-09-15"),
            await rig.GetAsync(user, "/summaries?period=month&from=2026-08-01&to=2026-09-15"),
            await rig.GetAsync(user, "/records"),
            await rig.GetAsync(user, "/estimates"),
            await rig.GetAsync(user, "/compare?aFrom=2026-08-01&aTo=2026-08-31&bFrom=2026-09-01&bTo=2026-09-15"),
        };
        var bad = new[]
        {
            await rig.GetAsync(user, "/load?from=2026-09-10"),
            await rig.GetAsync(user, "/load?from=2026-09-10&to=2026-09-01"),
            await rig.GetAsync(user, "/summaries?period=zqxperiod&from=2026-08-01&to=2026-09-01"),
            await rig.GetAsync(user, $"/activities/{Guid.NewGuid()}/metrics"),
            await rig.GetAsync(user, "/estimates?to=2030-01-01"),
        };

        // Sanita': le risposte vere ci sono (la loro assenza dai log non e' casuale) e i risultati usano davvero i dati.
        Assert.All(reads, r => Assert.Equal(200, r.Code));
        Assert.All(bad, r => Assert.InRange(r.Code, 400, 404));
        Assert.Contains("313.3131", reads[4].Body, StringComparison.Ordinal);   // il record di potenza e' un risultato
        var messages = logs.Messages.ToArray();
        Assert.Contains(messages, m => m.Contains("DbCommand", StringComparison.Ordinal));

        foreach (var response in reads.Concat(bad))
        {
            foreach (var secret in profileSecrets.Append("147.7171").Append(user.ToString()).Append(user.ToString("N")))
            {
                Assert.DoesNotContain(secret, response.Body, StringComparison.Ordinal);
            }
        }

        var all = string.Join('\n', messages);
        foreach (var secret in profileSecrets.Append("313.3131").Append("147.7171").Append(user.ToString()).Append(user.ToString("N")).Append("female"))
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AFailureDueToStoredData_IsLoggedWithTheCodeOnly()
    {
        var logs = new CapturingLoggerProvider();
        var user = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", 123.4567);
        await ReadSeed.SetLoadSettingsAsync(db, user, 0, 7);
        var other = Guid.NewGuid();
        await ReadSeed.ActivityAsync(db, other, "2026-08-01T08:00:00Z", "ride", -5.4321);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow, logs);

        var constant = await rig.GetAsync(user, "/load?from=2026-08-01&to=2026-08-04");
        var input = await rig.GetAsync(other, "/summaries?period=week&from=2026-08-01&to=2026-08-04");

        Assert.Equal(("invalid-constant", 500), (constant.ProblemCode, constant.Code));
        Assert.Equal(("invalid-input", 500), (input.ProblemCode, input.Code));
        var messages = logs.Messages.ToArray();
        Assert.Contains(messages, m => m.Contains("invalid-constant", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("invalid-input", StringComparison.Ordinal));
        var all = string.Join('\n', messages);
        foreach (var secret in new[] { user.ToString(), user.ToString("N"), other.ToString(), other.ToString("N"), "123.4567", "5.4321", "2026-08-01" })
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }
    }
}
