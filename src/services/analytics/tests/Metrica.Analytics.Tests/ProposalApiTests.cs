using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Stime proposte e confermate (REQ-008; AC-008; DEC-016): la proposta si legge con spiegazione e confidenza e non cambia la soglia; la
/// conferma crea il valore con <c>valid_from</c> = oggi UTC e il lavoro di ricalcolo nella stessa transazione; il rifiuto non si ripropone
/// per gli stessi dati; una proposta non in attesa non si conferma; confermare due volte o confermare e rifiutare insieme non duplica nulla.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Profile")]
public sealed class ProposalApiTests(TimescaleFixture db, NatsFixture nats)
{
    /// <summary>"Oggi" delle API in questi test: il giorno dopo l'orologio del calcolatore di prova (15 marzo 2026).</summary>
    private static readonly DateTimeOffset ApiNow = new(2026, 3, 16, 23, 30, 0, TimeSpan.Zero);

    private async Task SeedEffortAsync(Guid user, double watts = 250)
    {
        var data = Streams.Activity(
            $"ext-{Guid.NewGuid():N}", Sport.Ride, Streams.Build(1201, power: _ => watts), new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), moving: 1200);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, data, T0.AddSeconds(1))));
    }

    private async Task<Guid> PendingFtpProposalAsync(Guid user)
    {
        await SeedEffortAsync(user);
        return Assert.Single(await MetricsData.ProposalsAsync(db, user, "ftp")).Id;
    }

    [Fact]
    public async Task Ac008_AGoodTwentyMinuteEffort_IsProposedWithExplanationAndConfidence_AndTheThresholdDoesNotChange()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var list = await rig.GetAsync(user, "/profile/proposals");
        var profile = (await rig.GetAsync(user, "/profile")).Json;

        Assert.Equal(200, list.Code);
        var proposal = Assert.Single(list.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(id, proposal.GetProperty("id").GetGuid());
        Assert.Equal("ftp", proposal.GetProperty("kind").GetString());
        Assert.Equal(238, proposal.GetProperty("value").GetDouble());   // 95% di 250 W
        Assert.Equal("low", proposal.GetProperty("confidence").GetString());
        Assert.Equal("pending", proposal.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, proposal.GetProperty("decidedAt").ValueKind);
        var explanation = proposal.GetProperty("explanation");
        Assert.Equal("ftp-95pct-20min", explanation.GetProperty("method").GetString());
        Assert.Equal(250, explanation.GetProperty("best20min").GetDouble());
        // Spiegazione fatta di codici e numeri: nessun testo libero.
        foreach (var property in explanation.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
        {
            Assert.Matches("^[A-Za-z0-9._-]+$", property.Value.GetString()!);
        }

        // Il profilo la riassume tra le proposte in attesa, ma la soglia non e' cambiata.
        Assert.Equal(id, Assert.Single(profile.GetProperty("pendingProposals").EnumerateArray()).GetProperty("id").GetGuid());
        var ftp = profile.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "ftp");
        Assert.Equal(JsonValueKind.Null, ftp.GetProperty("inForce").ValueKind);
        Assert.Empty(await ValuesAsync(db, user, "ftp"));
        Assert.Empty(await JobsAsync(db, user));
    }

    [Fact]
    public async Task Ac008_Confirm_CreatesTheValueFromTodayUtc_AndTheRecomputeJob_InOneStep()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var confirmed = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");

        Assert.Equal(200, confirmed.Code);
        Assert.Equal("confirmed", confirmed.Json.GetProperty("proposal").GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, confirmed.Json.GetProperty("proposal").GetProperty("decidedAt").ValueKind);
        var value = confirmed.Json.GetProperty("value");
        Assert.Equal("ftp", value.GetProperty("kind").GetString());
        Assert.Equal("2026-03-16", value.GetProperty("validFrom").GetString());   // oggi UTC, anche alle 23:30
        Assert.Equal(238, value.GetProperty("valueNumber").GetDouble());
        var row = Assert.Single(await ValuesAsync(db, user, "ftp"));
        Assert.Equal(value.GetProperty("id").GetGuid(), row.Id);
        Assert.Equal(D("2026-03-16"), row.ValidFrom);
        Assert.Equal(238, row.Number);
        var job = Assert.Single(await JobsAsync(db, user));
        Assert.Equal(("profile:ftp", null, null, "queued"), (job.Reason, job.From, job.To, job.State));
        Assert.Equal("confirmed", await ProposalStatusAsync(db, id));
        Assert.Equal(238, (await rig.GetAsync(user, "/profile")).Json.GetProperty("kinds").EnumerateArray()
            .Single(k => k.GetProperty("kind").GetString() == "ftp").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
    }

    [Fact]
    public async Task Ac008_ConfirmingAgain_IsAConflictWithoutData_AndCreatesNothingMore()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");

        var again = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");
        var reject = await rig.PostAsync(user, $"/profile/proposals/{id}/reject");

        foreach (var response in new[] { again, reject })
        {
            Assert.Equal(409, response.Code);
            Assert.Equal("application/problem+json", response.ContentType);
            Assert.Equal("proposal-not-pending", response.ProblemCode);
            Assert.DoesNotContain("238", response.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("valueNumber", response.Body, StringComparison.Ordinal);
        }

        Assert.Single(await ValuesAsync(db, user, "ftp"));
        Assert.Single(await JobsAsync(db, user));
        Assert.Equal("confirmed", await ProposalStatusAsync(db, id));
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("rejected")]
    [InlineData("confirmed")]
    public async Task Ac008_AProposalThatIsNotPending_CannotBeConfirmedNorRejected(string status)
    {
        var user = Guid.NewGuid();
        var id = await InsertProposalAsync(db, user, "ftp", 260, status);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var confirm = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");
        var reject = await rig.PostAsync(user, $"/profile/proposals/{id}/reject");

        Assert.Equal([409, 409], new[] { confirm.Code, reject.Code });
        Assert.Equal(["proposal-not-pending", "proposal-not-pending"], new[] { confirm.ProblemCode, reject.ProblemCode });
        Assert.Equal(status, await ProposalStatusAsync(db, id));
        Assert.Empty(await ValuesAsync(db, user));
        Assert.Empty(await JobsAsync(db, user));
    }

    [Fact]
    public async Task Ac008_AConfirmedValueOnADateThatAlreadyHasOne_ReplacesIt()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        var existing = await rig.SeedValueAsync(user, "ftp", "2026-03-16", 200);
        var jobsBefore = (await JobsAsync(db, user)).Count;

        var confirmed = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");

        Assert.Equal(200, confirmed.Code);
        var row = Assert.Single(await ValuesAsync(db, user, "ftp"));
        Assert.Equal((existing, 238), (row.Id, row.Number));
        Assert.Equal(jobsBefore + 1, (await JobsAsync(db, user)).Count);
    }

    [Fact]
    public async Task Ac008_Reject_MarksTheProposal_AndTheSameDataAreNotProposedAgain()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var rejected = await rig.PostAsync(user, $"/profile/proposals/{id}/reject");

        Assert.Equal(200, rejected.Code);
        Assert.Equal("rejected", rejected.Json.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, rejected.Json.GetProperty("decidedAt").ValueKind);
        Assert.Empty(await ValuesAsync(db, user, "ftp"));
        Assert.Empty(await JobsAsync(db, user));
        // Il calcolo che si ripete sugli stessi dati (altra attivita' piu' debole, riallineamento) non la rimette in attesa.
        await SeedEffortAsync(user, 240);
        await using (var context = MigratedDatabase.NewContext(db))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            await TestCalculator.For(context).UpdateThresholdProposalsAsync(user, CancellationToken.None);
            await transaction.CommitAsync();
        }

        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, user, "ftp"));
        Assert.Equal("rejected", proposal.Status);
        var list = (await rig.GetAsync(user, "/profile/proposals")).Json.GetProperty("items");
        Assert.Equal("rejected", Assert.Single(list.EnumerateArray()).GetProperty("status").GetString());
        Assert.Empty((await rig.GetAsync(user, "/profile")).Json.GetProperty("pendingProposals").EnumerateArray());
    }

    [Fact]
    public async Task AProposalWhoseValueIsOutOfTheValidRange_CannotBeConfirmed_AndStaysPending()
    {
        var user = Guid.NewGuid();
        var id = await InsertProposalAsync(db, user, "hr_max", 95);   // 95 bpm: sotto il minimo accettato per il profilo
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var response = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");

        Assert.Equal(409, response.Code);
        Assert.Equal("proposal-value-invalid", response.ProblemCode);
        Assert.Equal("pending", await ProposalStatusAsync(db, id));
        Assert.Empty(await ValuesAsync(db, user));
        Assert.Empty(await JobsAsync(db, user));
    }

    [Fact]
    public async Task AHeartRateMaxProposalThatWouldLeaveRestAboveIt_CannotBeConfirmed()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 190);
        await rig.SeedValueAsync(user, "hr_rest", "2026-01-01", 110);
        var id = await InsertProposalAsync(db, user, "hr_max", 105);
        var jobsBefore = (await JobsAsync(db, user)).Count;

        var response = await rig.PostAsync(user, $"/profile/proposals/{id}/confirm");

        Assert.Equal(409, response.Code);
        Assert.Equal("proposal-value-invalid", response.ProblemCode);
        Assert.Equal("pending", await ProposalStatusAsync(db, id));
        Assert.Equal(jobsBefore, (await JobsAsync(db, user)).Count);
    }

    [Fact]
    public async Task APendingProposalThatNowCoincidesWithTheThreshold_BecomesSuperseded_WhenTheValueIsEnteredByHand()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        var unrelated = await InsertProposalAsync(db, user, "hr_max", 190);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        // 239 W e' entro 2 W dal valore proposto (238): la proposta non ha piu' senso. Quella di un altro tipo non si tocca.
        await rig.SeedValueAsync(user, "ftp", "2026-03-16", 239);

        Assert.Equal("superseded", await ProposalStatusAsync(db, id));
        Assert.Equal("pending", await ProposalStatusAsync(db, unrelated));
    }

    [Fact]
    public async Task ProposalListing_ShowsAllStatuses_NewestFirst_AndOnlyTheUsersOwn()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var first = await InsertProposalAsync(db, alice, "ftp", 250, "rejected");
        await Task.Delay(20);
        var second = await InsertProposalAsync(db, alice, "ftp", 260, "pending");
        await InsertProposalAsync(db, bob, "ftp", 300, "pending");
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var items = (await rig.GetAsync(alice, "/profile/proposals")).Json.GetProperty("items").EnumerateArray().ToList();

        Assert.Equal([second, first], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.DoesNotContain(items, i => i.GetProperty("value").GetDouble() == 300);
        Assert.Equal(["pending", "rejected"], items.Select(i => i.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task ConcurrentConfirmClicks_CreateExactlyOneValueAndOneJob()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => rig.PostAsync(user, $"/profile/proposals/{id}/confirm")));

        Assert.Equal(1, responses.Count(r => r.Code == 200));
        Assert.Equal(7, responses.Count(r => r.Code == 409 && r.ProblemCode == "proposal-not-pending"));
        Assert.Single(await ValuesAsync(db, user, "ftp"));
        Assert.Single(await JobsAsync(db, user));
        Assert.Equal("confirmed", await ProposalStatusAsync(db, id));
    }

    [Fact]
    public async Task ConcurrentConfirmAndReject_LeaveAConsistentOutcome_WhicheverWins()
    {
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        for (var round = 0; round < 4; round++)
        {
            var user = Guid.NewGuid();
            var id = await PendingFtpProposalAsync(user);

            var results = await Task.WhenAll(
                rig.PostAsync(user, $"/profile/proposals/{id}/confirm"), rig.PostAsync(user, $"/profile/proposals/{id}/reject"));
            var codes = results.Select(r => r.Code).ToArray();

            var status = await ProposalStatusAsync(db, id);
            Assert.Contains(status, new[] { "confirmed", "rejected" });
            Assert.Equal(1, codes.Count(c => c == 200));
            Assert.Equal(1, codes.Count(c => c == 409));
            Assert.Equal(status == "confirmed" ? 1 : 0, (await ValuesAsync(db, user, "ftp")).Count);
            Assert.Equal(status == "confirmed" ? 1 : 0, (await JobsAsync(db, user)).Count);
        }
    }

    [Fact]
    public async Task ConfirmingAProposalWhileTheCalculationUpdatesProposals_DoesNotDeadlock_OrCorruptState()
    {
        var user = Guid.NewGuid();
        var id = await PendingFtpProposalAsync(user);
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        // Il calcolo prende il lock per utente delle proposte (come ThresholdProposalUpdater) mentre arrivano le conferme.
        var updates = Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var context = MigratedDatabase.NewContext(db);
            await using var transaction = await context.Database.BeginTransactionAsync();
            await TestCalculator.For(context).UpdateThresholdProposalsAsync(user, CancellationToken.None);
            await transaction.CommitAsync();
        });
        var confirms = Enumerable.Range(0, 3).Select(_ => rig.PostAsync(user, $"/profile/proposals/{id}/confirm"));

        var results = await Task.WhenAll(confirms);
        await Task.WhenAll(updates);

        Assert.Equal(1, results.Count(r => r.Code == 200));
        Assert.Single(await ValuesAsync(db, user, "ftp"));
        Assert.Equal("confirmed", await ProposalStatusAsync(db, id));
    }
}
