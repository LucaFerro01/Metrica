using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Metrica.Analytics.Formulas;

/// <summary>Tipo di soglia proposta (valori di <c>kind</c> delle proposte, uguali ai tipi del profilo).</summary>
public static class ProposalKinds
{
    public const string Ftp = "ftp";

    public const string HeartRateMax = "hr_max";
}

/// <summary>Stati di una proposta salvata.</summary>
public static class ProposalStatuses
{
    public const string Pending = "pending";

    public const string Confirmed = "confirmed";

    public const string Rejected = "rejected";

    public const string Superseded = "superseded";
}

/// <summary>
/// Proposta di soglia. <see cref="Explanation"/> e' una stringa di codici <c>chiave=valore</c> separati da <c>;</c> (mai testo
/// libero); <see cref="BasisHash"/> e' lo SHA-256 (64 caratteri esadecimali minuscoli) dei dati di base canonicalizzati.
/// </summary>
public sealed record ThresholdProposal(string Kind, double Value, string Explanation, string Confidence, string BasisHash, int AlgorithmVersion);

/// <summary>FC massima valida osservata in un'attivita' (da <see cref="ThresholdProposals.ActivityMaxHeartRate"/>), con attivita' e giorno UTC.</summary>
public sealed record ObservedHeartRate(Guid ActivityId, DateOnly Day, double MaxHeartRate);

/// <summary>Proposta gia' salvata per lo stesso utente e tipo: hash di base e stato.</summary>
public sealed record StoredProposal(string BasisHash, string Status);

/// <summary>Azione da compiere sul candidato.</summary>
public enum ProposalAction
{
    /// <summary>Inserire il candidato (upsert per utente, tipo e hash).</summary>
    Insert,

    /// <summary>Un rifiuto sugli stessi dati: non riproporre.</summary>
    SkipRejected,

    /// <summary>Inserire il candidato e portare a <c>superseded</c> le proposte <c>pending</c> elencate.</summary>
    SupersedeAndInsert,

    /// <summary>Stessi dati gia' proposti (in attesa o confermati): nulla da fare.</summary>
    NoChange,
}

/// <summary>Decisione: azione e hash di base delle proposte <c>pending</c> da portare a <c>superseded</c>.</summary>
public sealed record ProposalDecision(ProposalAction Action, IReadOnlyList<string> SupersedeBasisHashes);

/// <summary>
/// Proposte di soglia (REQ-008, DEC-016): FTP dalla stima e FC massima osservata, con <c>basis_hash</c> stabile e regola di
/// sostituzione. Funzioni pure: lo stato salvato entra come parametro.
/// </summary>
/// <remarks>
/// Regole. FTP: valore = stima arrotondata al watt; la base e' il valore e il migliore sforzo che l'ha prodotto (attivita',
/// giorno, watt a 20 minuti): un nuovo sforzo piu' debole non cambia la base, quindi un rifiuto resta valido. FC massima: dai
/// massimi per attivita' (<see cref="ActivityMaxHeartRate"/>) si scartano quelli fuori scala (30-240 bpm) e si richiedono almeno
/// <see cref="MinActivities"/> attivita'; contro i picchi isolati, il massimo si propone solo se la seconda attivita' e'
/// entro <see cref="HeartRateConfirmToleranceBpm"/> bpm, altrimenti si propone la seconda (valore confermato da almeno due
/// attivita'); la base e' il valore e l'attivita' sorgente. Confidenza FC: alta se almeno 3 attivita' stanno entro 3 bpm dal valore,
/// altrimenti media. Non si propone se il valore coincide con la soglia in vigore entro la tolleranza (FTP 2 W, FC 1 bpm):
/// <see cref="OmissionReasons.UnchangedThreshold"/>. Il caso di una proposta <c>pending</c> diventata superflua perche' la soglia
/// ora coincide e' del chiamante.
/// </remarks>
public static class ThresholdProposals
{
    public const string MethodHrMax = "hr-max-observed";
    public const string MethodActivityHrMax = "hr-max-activity";

    public const int MinActivities = 3;
    public const double HeartRateConfirmToleranceBpm = 3;
    public const double FtpToleranceWatts = 2;
    public const double HeartRateToleranceBpm = 1;

    /// <summary>Massimo valido di FC di un'attivita': valori fuori da 30-240 bpm, pause e istanti all'indietro esclusi.</summary>
    public static MetricResult<double> ActivityMaxHeartRate(IReadOnlyList<double>? times, IReadOnlyList<double?>? heartRate)
    {
        var anomalies = new AnomalyCollector();
        var (intervals, reason) = SeriesCleaner.Clean(times, heartRate, AnomalyRules.HeartRateMin, AnomalyRules.HeartRateMax, anomalies);
        return intervals is null
            ? Result.Omitted<double>(MethodActivityHrMax, reason!, anomalies.ToList())
            : Result.Ok(intervals.Max(i => i.Value), MethodActivityHrMax, anomalies.ToList());
    }

    /// <summary>Proposta di FTP dalla stima (omessa con il motivo della stima se manca, o se coincide con l'FTP in vigore).</summary>
    public static MetricResult<ThresholdProposal> ProposeFtp(MetricResult<FtpEstimateValue> estimate, double? currentFtp)
    {
        if (estimate.IsOmitted)
        {
            return Result.Omitted<ThresholdProposal>(estimate.Method, estimate.OmissionReason!, estimate.Anomalies);
        }

        var e = estimate.Value!;
        var value = Math.Round(e.Watts, MidpointRounding.AwayFromZero);
        if (currentFtp is > 0 && Math.Abs(value - currentFtp.Value) <= FtpToleranceWatts)
        {
            return Result.Omitted<ThresholdProposal>(estimate.Method, OmissionReasons.UnchangedThreshold);
        }

        var explanation = string.Join(
            ';',
            $"method={estimate.Method}",
            $"value={Num(value)}",
            $"best20min={Num(e.Best20MinWatts)}",
            $"best-date={D(e.Day)}",
            $"window-days={Estimates.FtpWindowDays}",
            $"efforts={e.EffortCount}",
            $"near-best={e.NearBestCount}",
            $"confidence={e.Confidence}");
        var hash = Hash($"v1|{ProposalKinds.Ftp}|{Num(value)}|{e.ActivityId:N}|{D(e.Day)}|{Num(e.Best20MinWatts)}");
        return Result.Ok(new ThresholdProposal(ProposalKinds.Ftp, value, explanation, e.Confidence, hash, AlgorithmInfo.Version), estimate.Method);
    }

    /// <summary>Proposta di FC massima dai massimi per attivita' (vedi le regole nella documentazione del tipo).</summary>
    public static MetricResult<ThresholdProposal> ProposeMaxHeartRate(IReadOnlyList<ObservedHeartRate>? activities, double? currentMaxHr)
    {
        var valid = (activities ?? [])
            .Where(a => !double.IsNaN(a.MaxHeartRate) && a.MaxHeartRate >= AnomalyRules.HeartRateMin && a.MaxHeartRate <= AnomalyRules.HeartRateMax)
            .OrderByDescending(a => a.MaxHeartRate).ThenBy(a => a.Day).ThenBy(a => a.ActivityId)
            .ToList();
        if (valid.Count < MinActivities)
        {
            return Result.Omitted<ThresholdProposal>(MethodHrMax, OmissionReasons.InsufficientData);
        }

        var source = valid[0].MaxHeartRate - valid[1].MaxHeartRate <= HeartRateConfirmToleranceBpm ? valid[0] : valid[1];
        var value = Math.Round(source.MaxHeartRate, MidpointRounding.AwayFromZero);
        if (currentMaxHr is > 0 && Math.Abs(value - currentMaxHr.Value) <= HeartRateToleranceBpm)
        {
            return Result.Omitted<ThresholdProposal>(MethodHrMax, OmissionReasons.UnchangedThreshold);
        }

        var near = valid.Count(a => a.MaxHeartRate >= source.MaxHeartRate - HeartRateConfirmToleranceBpm);
        var confidence = near >= 3 ? ConfidenceLevels.High : ConfidenceLevels.Medium;
        var explanation = string.Join(
            ';',
            $"method={MethodHrMax}",
            $"value={Num(value)}",
            $"activities={valid.Count}",
            $"confirming={near}",
            $"tolerance-bpm={Num(HeartRateConfirmToleranceBpm)}",
            $"source-date={D(source.Day)}",
            $"confidence={confidence}");
        var hash = Hash($"v1|{ProposalKinds.HeartRateMax}|{Num(value)}|{source.ActivityId:N}|{D(source.Day)}|{Num(source.MaxHeartRate)}");
        return Result.Ok(new ThresholdProposal(ProposalKinds.HeartRateMax, value, explanation, confidence, hash, AlgorithmInfo.Version), MethodHrMax);
    }

    /// <summary>
    /// Decide cosa fare del candidato rispetto alle proposte salvate dello stesso tipo: stesso hash rifiutato = <see cref="ProposalAction.SkipRejected"/>;
    /// stesso hash in attesa o confermato = <see cref="ProposalAction.NoChange"/>; altrimenti inserimento (upsert: uno stesso hash
    /// <c>superseded</c> torna in attesa), con le altre <c>pending</c> da portare a <c>superseded</c> se ce ne sono.
    /// </summary>
    public static ProposalDecision DecideProposal(IReadOnlyList<StoredProposal> stored, ThresholdProposal candidate)
    {
        var same = stored.Where(s => string.Equals(s.BasisHash, candidate.BasisHash, StringComparison.Ordinal)).ToList();
        if (same.Any(s => s.Status == ProposalStatuses.Rejected))
        {
            return new ProposalDecision(ProposalAction.SkipRejected, []);
        }

        if (same.Any(s => s.Status is ProposalStatuses.Pending or ProposalStatuses.Confirmed))
        {
            return new ProposalDecision(ProposalAction.NoChange, []);
        }

        var pending = stored
            .Where(s => s.Status == ProposalStatuses.Pending && !string.Equals(s.BasisHash, candidate.BasisHash, StringComparison.Ordinal))
            .Select(s => s.BasisHash)
            .ToList();
        return new ProposalDecision(pending.Count == 0 ? ProposalAction.Insert : ProposalAction.SupersedeAndInsert, pending);
    }

    private static string D(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Hash(string canonical) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
}
