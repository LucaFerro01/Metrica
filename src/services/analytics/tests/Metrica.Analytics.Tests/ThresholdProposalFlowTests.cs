using System.Text.RegularExpressions;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Le proposte di soglia generate dopo il calcolo di ogni attivita' (REQ-008; AC-008; DEC-016): inserimento, rifiuto non riproposto,
/// nuove proposte con <c>superseded</c>, hash tornato in attesa e proposta resa superflua dalla soglia in vigore. "Oggi" e' il 15 marzo
/// 2026 (orologio fisso del calcolatore di prova): le attivita' dei test sono di poche settimane prima.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Metrics")]
public sealed partial class ThresholdProposalFlowTests(TimescaleFixture db)
{
    private static string NewExternalId() => $"ext-{Guid.NewGuid():N}";

    /// <summary>Una pedalata di 20 minuti a potenza costante: il record a 20 minuti vale <paramref name="watts"/>.</summary>
    private static ActivitySnapshot Effort(string externalId, double watts, int dayOfMarch = 1) =>
        Streams.Activity(
            externalId, Sport.Ride, Streams.Build(1201, power: _ => watts), new DateTimeOffset(2026, 3, dayOfMarch, 8, 0, 0, TimeSpan.Zero), moving: 1200);

    private Task StoreAsync(Guid userId, ActivitySnapshot data, int second) =>
        Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, data, T0.AddSeconds(second))));

    private Task UpdateAsync(Guid userId, ActivitySnapshot data, int second) =>
        Apply.InTransactionAsync(db, new AppliedEvent.Updated(Updated(userId, data, T0.AddSeconds(second))));

    private Task RemoveAsync(Guid userId, string externalId, int second) =>
        Apply.InTransactionAsync(db, new AppliedEvent.Removed(Removed(userId, "file", externalId, T0.AddSeconds(second))));

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex CodeOnly();

    [Fact]
    public async Task Ac008_AGoodTwentyMinuteEffort_ProducesAPendingFtpProposal_WithCodesOnly()
    {
        var userId = Guid.NewGuid();

        await StoreAsync(userId, Effort(NewExternalId(), 250), 1);

        // 95% di 250 W = 237,5 W, arrotondato al watt: 238. Un solo sforzo: confidenza bassa.
        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        Assert.Equal("pending", proposal.Status);
        Assert.Equal(238, proposal.Value);
        Assert.Equal("low", proposal.Confidence);
        Assert.Null(proposal.DecidedAt);
        Assert.Equal(64, proposal.BasisHash.Length);
        using var basis = JsonDocument.Parse(proposal.Basis);
        Assert.Equal("ftp-95pct-20min", basis.RootElement.GetProperty("method").GetString());
        Assert.Equal(238, basis.RootElement.GetProperty("value").GetDouble());
        Assert.Equal(250, basis.RootElement.GetProperty("best20min").GetDouble());
        // Nessun testo libero: ogni valore testuale e' un codice (lettere, cifre, punto, trattino).
        foreach (var property in basis.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
        {
            Assert.Matches(CodeOnly(), property.Value.GetString()!);
        }

        Assert.Empty(await MetricsData.ProposalsAsync(db, userId, "hr_max"));   // un'attivita' sola non basta per la FC massima
    }

    [Fact]
    public async Task ARejectedProposal_IsNotProposedAgainForTheSameData()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var effort = Effort(externalId, 250);
        await StoreAsync(userId, effort, 1);
        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        await MetricsData.SetProposalStatusAsync(db, proposal.Id, "rejected");

        await UpdateAsync(userId, effort, 5);                              // stessi dati ricalcolati
        await StoreAsync(userId, Effort(NewExternalId(), 200, 2), 6);      // uno sforzo piu' debole: il migliore non cambia

        var after = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        Assert.Equal("rejected", after.Status);
        Assert.Equal(proposal.Id, after.Id);
    }

    [Fact]
    public async Task NewerDataProduceANewProposal_AndSupersedeThePendingOne_ThenTheOldHashComesBackWhenTheNewDataIsGone()
    {
        var userId = Guid.NewGuid();
        await StoreAsync(userId, Effort(NewExternalId(), 250), 1);
        var first = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));

        var strongerId = NewExternalId();
        await StoreAsync(userId, Effort(strongerId, 300, 2), 2);

        // 95% di 300 W = 285: la proposta nuova e' in attesa, la vecchia superata.
        var both = await MetricsData.ProposalsAsync(db, userId, "ftp");
        Assert.Equal(2, both.Count);
        Assert.Equal("superseded", both.Single(p => p.Id == first.Id).Status);
        Assert.NotNull(both.Single(p => p.Id == first.Id).DecidedAt);
        var second = both.Single(p => p.Id != first.Id);
        Assert.Equal("pending", second.Status);
        Assert.Equal(285, second.Value);

        // Lo sforzo piu' forte sparisce: i dati tornano quelli di prima, e la prima proposta (stesso hash) si rimette in attesa.
        await RemoveAsync(userId, strongerId, 10);

        var final = await MetricsData.ProposalsAsync(db, userId, "ftp");
        Assert.Equal(2, final.Count);   // nessun doppione: l'upsert e' per (utente, tipo, hash)
        Assert.Equal("pending", final.Single(p => p.Id == first.Id).Status);
        Assert.Null(final.Single(p => p.Id == first.Id).DecidedAt);
        Assert.Equal("superseded", final.Single(p => p.Id == second.Id).Status);
    }

    [Fact]
    public async Task APendingProposal_MadeRedundantByTheThresholdInForce_BecomesSuperseded()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var effort = Effort(externalId, 250);
        await StoreAsync(userId, effort, 1);
        Assert.Equal("pending", Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp")).Status);

        // L'atleta imposta l'FTP a 238 W (la stima): la proposta non serve piu'.
        await MetricsData.SetProfileAsync(db, userId, ProfileKinds.Ftp, new DateOnly(2026, 3, 10), 238);
        await UpdateAsync(userId, effort, 5);

        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        Assert.Equal("superseded", proposal.Status);
        Assert.NotNull(proposal.DecidedAt);
    }

    [Fact]
    public async Task AConfirmedProposal_IsNeverTouched_ByNewerData()
    {
        var userId = Guid.NewGuid();
        await StoreAsync(userId, Effort(NewExternalId(), 250), 1);
        var first = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        await MetricsData.SetProposalStatusAsync(db, first.Id, "confirmed");

        await StoreAsync(userId, Effort(NewExternalId(), 300, 2), 2);

        var all = await MetricsData.ProposalsAsync(db, userId, "ftp");
        Assert.Equal("confirmed", all.Single(p => p.Id == first.Id).Status);
        Assert.Equal("pending", all.Single(p => p.Id != first.Id).Status);
    }

    [Fact]
    public async Task MaxHeartRateProposal_NeedsThreeActivities_AndDisappearsWhenOneIsRemoved()
    {
        var userId = Guid.NewGuid();
        var ids = new[] { NewExternalId(), NewExternalId(), NewExternalId() };
        ActivitySnapshot WithMax(string id, double max, int day) =>
            Streams.Activity(id, Sport.Ride, Streams.Empty(), new DateTimeOffset(2026, 3, day, 8, 0, 0, TimeSpan.Zero), summary: new ActivitySummary(null, max, null, null));

        await StoreAsync(userId, WithMax(ids[0], 188, 1), 1);
        await StoreAsync(userId, WithMax(ids[1], 186, 2), 2);
        Assert.Empty(await MetricsData.ProposalsAsync(db, userId, "hr_max"));

        await StoreAsync(userId, WithMax(ids[2], 185, 3), 3);

        // Il massimo (188) e' confermato dal secondo (186, entro 3 bpm); tre attivita' vicine: confidenza alta.
        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "hr_max"));
        Assert.Equal("pending", proposal.Status);
        Assert.Equal(188, proposal.Value);
        Assert.Equal("high", proposal.Confidence);

        await RemoveAsync(userId, ids[2], 10);   // restano due attivita': la proposta non ha piu' una base

        Assert.Equal("superseded", Assert.Single(await MetricsData.ProposalsAsync(db, userId, "hr_max")).Status);
    }

    [Fact]
    public async Task MaxHeartRateProposal_UsesTheStreamWhenTheSummaryHasNoMaximum()
    {
        var userId = Guid.NewGuid();
        foreach (var (max, day) in new[] { (150.0, 1), (151.0, 2), (152.0, 3) })
        {
            await StoreAsync(
                userId,
                Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(100, heartRate: _ => max), new DateTimeOffset(2026, 3, day, 8, 0, 0, TimeSpan.Zero)),
                day);
        }

        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "hr_max"));
        Assert.Equal(152, proposal.Value);
    }

    [Fact]
    public async Task Proposals_AreOfTheUserOnly()
    {
        var userId = Guid.NewGuid();
        var other = Guid.NewGuid();
        await StoreAsync(userId, Effort(NewExternalId(), 250), 1);

        Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));
        Assert.Empty(await MetricsData.ProposalsAsync(db, other, "ftp"));
    }

    [Fact]
    public async Task TwoSourcesOfTheSameUser_InParallel_LeaveASinglePendingProposalPerKind_LikeASerialRun()
    {
        // Senza il blocco per utente sulle proposte, due transazioni di fonti diverse leggono lo stesso stato e inseriscono entrambe una
        // pending. Si ripete su piu' utenti: lo stato finale deve essere sempre quello di un calcolo seriale.
        var serialUser = Guid.NewGuid();
        await StoreAsync(serialUser, Effort(NewExternalId(), 230, 1), 1);
        await StoreAsync(serialUser, Streams.Activity(NewExternalId(), Sport.Ride, Streams.Build(1201, power: _ => 260.0), new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero), moving: 1200, source: "strava"), 2);
        var expected = Assert.Single(await MetricsData.ProposalsAsync(db, serialUser, "ftp"), p => p.Status == "pending");

        for (var round = 0; round < 6; round++)
        {
            var userId = Guid.NewGuid();
            var fromFile = Effort(NewExternalId(), 230, 1);
            var fromStrava = Streams.Activity(
                NewExternalId(), Sport.Ride, Streams.Build(1201, power: _ => 260.0), new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero), moving: 1200, source: "strava");

            await Task.WhenAll(StoreAsync(userId, fromFile, 1), StoreAsync(userId, fromStrava, 2));

            var all = await MetricsData.ProposalsAsync(db, userId, "ftp");
            var pending = Assert.Single(all, p => p.Status == "pending");
            Assert.Equal(expected.Value, pending.Value);
            Assert.Equal(expected.Confidence, pending.Confidence);
        }
    }

    [Fact]
    public async Task TwoPreexistingPendingProposals_ThenACandidateEqualToOne_SupersedesTheOther()
    {
        var userId = Guid.NewGuid();
        var externalId = NewExternalId();
        var effort = Effort(externalId, 250);
        await StoreAsync(userId, effort, 1);
        var genuine = Assert.Single(await MetricsData.ProposalsAsync(db, userId, "ftp"));

        // Stato gia' inconsistente: una seconda pending dello stesso tipo con un'altra base.
        await AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.threshold_proposals (id, user_id, kind, value_number, basis, basis_hash, confidence, status, created_at, decided_at)
            VALUES (@i, @u, 'ftp', 300, '{}'::jsonb, @h, 'low', 'pending', now(), NULL)
            """,
            ("i", Guid.NewGuid()), ("u", userId), ("h", new string('f', 64)));

        await UpdateAsync(userId, effort, 5);   // stessi dati: il candidato e' quello gia' presente (NoChange)

        var all = await MetricsData.ProposalsAsync(db, userId, "ftp");
        Assert.Equal("pending", all.Single(p => p.Id == genuine.Id).Status);
        var stale = all.Single(p => p.BasisHash == new string('f', 64));
        Assert.Equal("superseded", stale.Status);
        Assert.NotNull(stale.DecidedAt);
    }
}
