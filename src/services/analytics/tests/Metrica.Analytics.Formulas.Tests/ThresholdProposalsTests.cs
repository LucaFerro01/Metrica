namespace Metrica.Analytics.Formulas.Tests;

/// <summary>Proposte di soglia: FTP e FC massima osservata, basis_hash e decisione sulle proposte salvate (REQ-008; AC-008; DEC-016).</summary>
[Trait("Category", "Estimates")]
public sealed class ThresholdProposalsTests
{
    private static readonly DateOnly Today = new(2025, 6, 30);

    private static MetricResult<FtpEstimateValue> FtpFrom(Guid id, double watts, int daysAgo = 10) =>
        Estimates.FtpEstimate([new PowerRecord(id, Today.AddDays(-daysAgo), watts)], Today);

    private static ThresholdProposal Ok(MetricResult<ThresholdProposal> r)
    {
        Assert.False(r.IsOmitted, r.OmissionReason);
        return r.Value!;
    }

    private static ObservedHeartRate Hr(double max, int daysAgo = 1, Guid? id = null) => new(id ?? Guid.NewGuid(), Today.AddDays(-daysAgo), max);

    // ---------------------------------------------------------------- FTP

    [Fact]
    public void Ftp_ProposalComesFromTheEstimate_WithStructuredExplanationAndHash()
    {
        var id = Guid.NewGuid();

        var r = ThresholdProposals.ProposeFtp(FtpFrom(id, 300), currentFtp: 250);

        var p = Ok(r);
        Assert.Equal(ProposalKinds.Ftp, p.Kind);
        Assert.Equal(285, p.Value);   // 0,95 * 300 W
        Assert.Equal(AlgorithmInfo.Version, p.AlgorithmVersion);
        Assert.Equal(AlgorithmInfo.Version, r.AlgorithmVersion);
        Assert.Equal(64, p.BasisHash.Length);
        Assert.Matches("^[0-9a-f]{64}$", p.BasisHash);
        Assert.Contains("value=285", p.Explanation);
        Assert.Contains("best20min=300", p.Explanation);
        Assert.Contains("confidence=low", p.Explanation);
        Assert.Equal(ConfidenceLevels.Low, p.Confidence);
    }

    [Fact]
    public void Ftp_BasisHash_IsStableForTheSameDataAndDiffersForDifferentData()
    {
        var id = Guid.NewGuid();
        var same1 = Ok(ThresholdProposals.ProposeFtp(FtpFrom(id, 300), null)).BasisHash;
        var same2 = Ok(ThresholdProposals.ProposeFtp(FtpFrom(id, 300), null)).BasisHash;
        var otherWatts = Ok(ThresholdProposals.ProposeFtp(FtpFrom(id, 310), null)).BasisHash;
        var otherActivity = Ok(ThresholdProposals.ProposeFtp(FtpFrom(Guid.NewGuid(), 300), null)).BasisHash;
        var otherDay = Ok(ThresholdProposals.ProposeFtp(FtpFrom(id, 300, daysAgo: 11), null)).BasisHash;

        Assert.Equal(same1, same2);
        Assert.NotEqual(same1, otherWatts);
        Assert.NotEqual(same1, otherActivity);
        Assert.NotEqual(same1, otherDay);
    }

    [Fact]
    public void Ftp_BasisHash_DoesNotChangeWhenAWeakerEffortIsAdded()
    {
        // Un nuovo sforzo piu' debole non cambia il migliore: stessi dati di base, quindi il rifiuto resta valido.
        var id = Guid.NewGuid();
        var alone = Ok(ThresholdProposals.ProposeFtp(FtpFrom(id, 300), null)).BasisHash;
        var withWeaker = Ok(ThresholdProposals.ProposeFtp(
            Estimates.FtpEstimate([new PowerRecord(id, Today.AddDays(-10), 300), new PowerRecord(Guid.NewGuid(), Today.AddDays(-2), 200)], Today),
            null)).BasisHash;

        Assert.Equal(alone, withWeaker);
    }

    [Fact]
    public void Ftp_NoProposalWhenItMatchesTheCurrentThreshold_WithinTheTolerance()
    {
        var id = Guid.NewGuid();

        Assert.Equal(OmissionReasons.UnchangedThreshold, ThresholdProposals.ProposeFtp(FtpFrom(id, 300), 285).OmissionReason);
        Assert.Equal(OmissionReasons.UnchangedThreshold, ThresholdProposals.ProposeFtp(FtpFrom(id, 300), 283).OmissionReason);   // 2 W: tolleranza
        Assert.Equal(OmissionReasons.UnchangedThreshold, ThresholdProposals.ProposeFtp(FtpFrom(id, 300), 287).OmissionReason);
        Assert.False(ThresholdProposals.ProposeFtp(FtpFrom(id, 300), 282).IsOmitted);   // 3 W: si propone
        Assert.False(ThresholdProposals.ProposeFtp(FtpFrom(id, 300), null).IsOmitted);
    }

    [Fact]
    public void Ftp_WithoutAnEstimate_NoProposalWithTheEstimateReason()
    {
        var none = Estimates.FtpEstimate([], Today);

        Assert.Equal(OmissionReasons.InsufficientData, ThresholdProposals.ProposeFtp(none, 250).OmissionReason);
    }

    // ---------------------------------------------------------------- FC massima

    [Fact]
    public void MaxHeartRate_IsTheHighestValueConfirmedByAnotherActivity()
    {
        // 190, 188, 185: il massimo (190) supera la seconda (188) di 2 bpm (<= 3): e' confermato -> 190.
        // Attivita' entro 3 bpm dal valore (>= 187): 190 e 188 = 2 -> confidenza media.
        var r = ThresholdProposals.ProposeMaxHeartRate([Hr(185), Hr(190), Hr(188)], currentMaxHr: 180);

        var p = Ok(r);
        Assert.Equal(ProposalKinds.HeartRateMax, p.Kind);
        Assert.Equal(190, p.Value);
        Assert.Contains("value=190", p.Explanation);
        Assert.Contains("activities=3", p.Explanation);
        Assert.Equal(ConfidenceLevels.Medium, p.Confidence);
    }

    [Fact]
    public void MaxHeartRate_Confidence_HighWithThreeActivitiesWithin3Bpm()
    {
        var p = Ok(ThresholdProposals.ProposeMaxHeartRate([Hr(190), Hr(189), Hr(188)], null));

        Assert.Equal(ConfidenceLevels.High, p.Confidence);
    }

    [Fact]
    public void MaxHeartRate_ASinglePeak_IsNotTheProposal()
    {
        // 205 isolato (15 bpm sopra la seconda): si propone la seconda, 190.
        var p = Ok(ThresholdProposals.ProposeMaxHeartRate([Hr(205), Hr(190), Hr(189), Hr(180)], null));

        Assert.Equal(190, p.Value);
    }

    [Fact]
    public void MaxHeartRate_OutOfScaleValuesAreDiscarded_AndAtLeastThreeActivitiesAreNeeded()
    {
        // 250 e 0 sono fuori scala (30-240): restano 2 attivita' valide, meno delle 3 richieste.
        Assert.Equal(
            OmissionReasons.InsufficientData,
            ThresholdProposals.ProposeMaxHeartRate([Hr(250), Hr(0), Hr(180), Hr(181)], null).OmissionReason);
        Assert.Equal(OmissionReasons.InsufficientData, ThresholdProposals.ProposeMaxHeartRate([Hr(180), Hr(181)], null).OmissionReason);
        Assert.Equal(OmissionReasons.InsufficientData, ThresholdProposals.ProposeMaxHeartRate(null, null).OmissionReason);

        // Con un valore fuori scala e tre validi la proposta si fa, senza il valore scartato.
        Assert.Equal(181, Ok(ThresholdProposals.ProposeMaxHeartRate([Hr(250), Hr(180), Hr(181), Hr(179)], null)).Value);
    }

    [Fact]
    public void MaxHeartRate_NoProposalWhenItMatchesTheCurrentThreshold()
    {
        var activities = new[] { Hr(190), Hr(189), Hr(188) };

        Assert.Equal(OmissionReasons.UnchangedThreshold, ThresholdProposals.ProposeMaxHeartRate(activities, 190).OmissionReason);
        Assert.Equal(OmissionReasons.UnchangedThreshold, ThresholdProposals.ProposeMaxHeartRate(activities, 189).OmissionReason);   // 1 bpm: tolleranza
        Assert.False(ThresholdProposals.ProposeMaxHeartRate(activities, 188).IsOmitted);
    }

    [Fact]
    public void MaxHeartRate_BasisHash_IsStableAndChangesWithTheData()
    {
        var a = Hr(190);
        var b = Hr(189);
        var c = Hr(188);
        var d = Hr(187);

        var h1 = Ok(ThresholdProposals.ProposeMaxHeartRate([a, b, c], null)).BasisHash;
        var h2 = Ok(ThresholdProposals.ProposeMaxHeartRate([c, a, b], null)).BasisHash;   // ordine dei dati irrilevante
        var weaker = Ok(ThresholdProposals.ProposeMaxHeartRate([a, b, c, d], null)).BasisHash;   // altra attivita' piu' debole: stesso valore e sorgente
        var higher = Ok(ThresholdProposals.ProposeMaxHeartRate([a with { MaxHeartRate = 191 }, b, c], null)).BasisHash;
        var other = Ok(ThresholdProposals.ProposeMaxHeartRate([Hr(190), b, c], null)).BasisHash;   // altra attivita' con lo stesso valore

        Assert.Equal(h1, h2);
        Assert.Equal(h1, weaker);
        Assert.NotEqual(h1, higher);
        Assert.NotEqual(h1, other);
        Assert.Matches("^[0-9a-f]{64}$", h1);
    }

    [Fact]
    public void ActivityMaxHeartRate_IgnoresOutOfScaleValuesAndPauses()
    {
        // 0 e 255 fuori scala (30-240); il massimo valido e' 182. Il 160 prima della pausa di 60 s e il 200 finale non contano:
        // l'intervallo di pausa e' escluso e l'ultimo campione non ha durata.
        double[] t = [0, 1, 2, 3, 4, 5, 6, 66];
        double?[] hr = [150, 0, 182, 255, 170, null, 160, 200];

        var r = ThresholdProposals.ActivityMaxHeartRate(t, hr);

        Assert.False(r.IsOmitted, r.OmissionReason);
        Assert.Equal(182, r.Value);
        Assert.Equal(OmissionReasons.MissingStream, ThresholdProposals.ActivityMaxHeartRate(null, null).OmissionReason);
    }

    // ---------------------------------------------------------------- Decisione sulle proposte salvate

    private static ThresholdProposal Candidate(string hash) =>
        new(ProposalKinds.Ftp, 285, "method=ftp-95pct-20min;value=285", ConfidenceLevels.Medium, hash, AlgorithmInfo.Version);

    [Fact]
    public void Decide_NothingStored_Inserts()
    {
        var d = ThresholdProposals.DecideProposal([], Candidate("h1"));

        Assert.Equal(ProposalAction.Insert, d.Action);
        Assert.Empty(d.SupersedeBasisHashes);
    }

    [Fact]
    public void Decide_RejectedWithTheSameHash_IsNotProposedAgain()
    {
        var d = ThresholdProposals.DecideProposal([new StoredProposal("h1", ProposalStatuses.Rejected)], Candidate("h1"));

        Assert.Equal(ProposalAction.SkipRejected, d.Action);
        Assert.Empty(d.SupersedeBasisHashes);
    }

    [Fact]
    public void Decide_RejectedWithTheSameHash_StaysRejectedEvenWithOtherPending()
    {
        var d = ThresholdProposals.DecideProposal(
            [new StoredProposal("h1", ProposalStatuses.Rejected), new StoredProposal("h0", ProposalStatuses.Pending)], Candidate("h1"));

        Assert.Equal(ProposalAction.SkipRejected, d.Action);
    }

    [Theory]
    [InlineData(ProposalStatuses.Pending)]
    [InlineData(ProposalStatuses.Confirmed)]
    public void Decide_SameHashPendingOrConfirmed_ChangesNothing(string status)
    {
        var d = ThresholdProposals.DecideProposal([new StoredProposal("h1", status)], Candidate("h1"));

        Assert.Equal(ProposalAction.NoChange, d.Action);
    }

    [Fact]
    public void Decide_NewData_InsertsAndSupersedesThePendingOnes()
    {
        var d = ThresholdProposals.DecideProposal(
        [
            new StoredProposal("h0", ProposalStatuses.Pending),
            new StoredProposal("hr", ProposalStatuses.Rejected),
            new StoredProposal("hc", ProposalStatuses.Confirmed),
            new StoredProposal("hs", ProposalStatuses.Superseded),
        ], Candidate("h1"));

        Assert.Equal(ProposalAction.SupersedeAndInsert, d.Action);
        Assert.Equal(["h0"], d.SupersedeBasisHashes);   // rifiutate, confermate e superseded non cambiano
    }

    [Fact]
    public void Decide_NewData_WithOnlyClosedProposals_JustInserts()
    {
        var d = ThresholdProposals.DecideProposal(
            [new StoredProposal("hr", ProposalStatuses.Rejected), new StoredProposal("hc", ProposalStatuses.Confirmed)], Candidate("h1"));

        Assert.Equal(ProposalAction.Insert, d.Action);
        Assert.Empty(d.SupersedeBasisHashes);
    }

    [Fact]
    public void Decide_SupersededWithTheSameHash_IsReopenedByTheUpsert()
    {
        // I dati tornano a quelli di una proposta superseded: l'upsert per (utente, tipo, hash) la riporta in attesa; le altre pending diventano superseded.
        var d = ThresholdProposals.DecideProposal(
            [new StoredProposal("h1", ProposalStatuses.Superseded), new StoredProposal("h2", ProposalStatuses.Pending)], Candidate("h1"));

        Assert.Equal(ProposalAction.SupersedeAndInsert, d.Action);
        Assert.Equal(["h2"], d.SupersedeBasisHashes);
    }
}
