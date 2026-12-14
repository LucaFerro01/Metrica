using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

// Modelli delle API di lettura: metriche di un'attivita', carico, riepiloghi, confronto, record e stime. Nomi degli schemi OpenAPI stabili
// (quelli dei tipi). Ogni campo e' obbligatorio nello schema; quelli che possono mancare sono annullabili. Contengono SOLO risultati di
// calcolo con i loro codici (metodo, dati usati, limiti, motivi): mai testo libero, mai valori del profilo, mai valori dello stream.
// Unita': distanze e dislivelli in metri, tempi in secondi, potenza in watt, energia in kJ, VO2max in ml/kg/min, istanti UTC, giorni UTC.

// ------------------------------------------------------------------ Metriche di un'attivita'

/// <summary>Carico dell'attivita': TSS e metodo con cui e' stato calcolato.</summary>
/// <param name="Tss">Carico di allenamento (TSS).</param>
/// <param name="Method">Metodo della formula (<c>power-np-coggan</c>, <c>pace-run-rtss</c>, <c>pace-swim-stss</c>, <c>hr-banister-trimp</c> e varianti per sesso).</param>
public sealed record ActivityLoadEntry(double Tss, string Method);

/// <summary>Voce di <c>GET /activities/load</c>: il carico (TSS) svolto di un'attivita' dell'utente e il metodo con cui e' stato calcolato.</summary>
/// <param name="ActivityId">Identificativo dell'attivita' in <c>activities</c> (quello della richiesta, in forma canonica minuscola).</param>
/// <param name="Tss">Carico di allenamento (TSS), lo stesso valore di <c>load.tss</c> in <c>GET /activities/{activityId}/metrics</c>.</param>
/// <param name="Method">Metodo della formula, lo stesso di <c>load.method</c> (<c>power-np-coggan</c>, <c>pace-run-rtss</c>, <c>hr-banister-trimp-male</c>, ...).</param>
public sealed record ActivityLoadBatchEntry(Guid ActivityId, double Tss, string Method);

/// <summary>Tempo nelle zone di una metrica per l'attivita'.</summary>
/// <param name="Metric">Metrica: <c>hr|power|run_pace|swim_pace</c>.</param>
/// <param name="Unit">Unita' dei limiti: <c>bpm</c>, <c>W</c> oppure <c>m/s</c> per i ritmi (che si calcolano sulla velocita').</param>
/// <param name="Method">Metodo delle zone (<c>hr-karvonen-5</c>, <c>power-coggan-7</c>, <c>run-pace-friel-5</c>, <c>swim-pace-css-5</c>, <c>custom</c>).</param>
/// <param name="Limits">Limiti superiori delle zone usati nel calcolo, in ordine di intensita' crescente, tutte tranne l'ultima (che e' aperta).</param>
/// <param name="Seconds">Secondi trascorsi in ciascuna zona, nello stesso ordine (uno in piu' dei limiti).</param>
/// <param name="TotalSeconds">Tempo totale contato nelle zone (le pause e i dati non validi sono esclusi).</param>
public sealed record ActivityZoneEntry(string Metric, string Unit, string Method, IReadOnlyList<double> Limits, IReadOnlyList<double> Seconds, double TotalSeconds);

/// <summary>Record dell'attivita' su una finestra.</summary>
/// <param name="Kind">Tipo: <c>power</c> (potenza media migliore, W) o <c>time</c> (miglior tempo su una distanza, s).</param>
/// <param name="WindowKey">Finestra: <c>5s|1min|5min|20min|60min</c>, <c>1km|5km|10km|half|marathon</c>, <c>100m|400m|1500m</c>.</param>
/// <param name="Unit">Unita' del valore: <c>W</c> o <c>s</c>.</param>
/// <param name="Value">Valore del record dell'attivita'.</param>
public sealed record ActivityRecordEntry(string Kind, string WindowKey, string Unit, double Value);

/// <summary>Campione per le stime di un'attivita' (VO2max o energia netta), con l'unita' e il metodo.</summary>
/// <param name="Value">Valore del campione.</param>
/// <param name="Unit">Unita': <c>ml/kg/min</c> (VO2max) o <c>kJ</c> (energia netta).</param>
/// <param name="Method">Metodo della formula (<c>vo2max-acsm-run-hrr</c>, <c>energy-power-eff24</c>, ...).</param>
public sealed record ActivitySampleEntry(double Value, string Unit, string Method);

/// <summary>Metrica omessa con il motivo.</summary>
/// <param name="Key">Metrica: <c>tss</c>, <c>tss.primary</c>, <c>intensity_factor</c>, <c>normalized_power</c>, <c>pace_per_100m</c>, <c>vo2max</c>, <c>energy</c>, <c>zones.&lt;metrica&gt;</c>, <c>record.&lt;tipo&gt;.&lt;finestra&gt;</c>.</param>
/// <param name="Reason">Codice del motivo (<c>missing-stream</c>, <c>missing-threshold</c>, <c>invalid-threshold</c>, <c>unsupported-sport</c>, <c>missing-distance</c>, <c>insufficient-data</c>, <c>invalid-limits</c>, <c>invalid-input</c>).</param>
public sealed record OmissionEntry(string Key, string Reason);

/// <summary>Anomalia rilevata in uno stream: solo tipo, conteggio e intervallo, nessun valore misurato.</summary>
/// <param name="Stream">Stream in cui e' stata rilevata (<c>power</c>, <c>heart_rate</c>, <c>speed</c>, <c>position</c>, <c>altitude</c>).</param>
/// <param name="Kind">Tipo: <c>out-of-range</c>, <c>pause</c>, <c>altitude-jump</c>, <c>time-not-monotonic</c>, <c>heart-rate-above-max</c>, <c>position-jump</c>.</param>
/// <param name="Count">Quante volte.</param>
/// <param name="FirstOffsetSeconds">Primo istante, in secondi dall'inizio dell'attivita'.</param>
/// <param name="LastOffsetSeconds">Ultimo istante, in secondi dall'inizio dell'attivita'.</param>
/// <param name="AffectedSeconds">Tempo coinvolto.</param>
public sealed record AnomalyReportEntry(string Stream, string Kind, int Count, double FirstOffsetSeconds, double LastOffsetSeconds, double AffectedSeconds);

/// <summary>Risposta di <c>GET /activities/{activityId}/metrics</c>: i risultati salvati per l'attivita' (mai lo stream ne' valori del profilo).</summary>
/// <param name="ActivityId">Identificativo dell'attivita' in <c>activities</c> (quello della richiesta).</param>
/// <param name="Sport">Sport dell'attivita'.</param>
/// <param name="Day">Giorno UTC dell'inizio.</param>
/// <param name="Load">Carico (TSS e metodo); <c>null</c> se omesso (vedi <paramref name="Omitted"/>).</param>
/// <param name="NormalizedPower">Potenza normalizzata in W (bici con potenza); <c>null</c> se assente.</param>
/// <param name="IntensityFactor">Fattore di intensita' (rapporto con la soglia); <c>null</c> se assente.</param>
/// <param name="PacePer100m">Ritmo in secondi ogni 100 m (nuoto); <c>null</c> se assente.</param>
/// <param name="Zones">Tempo nelle zone per le metriche calcolate, in ordine di metrica.</param>
/// <param name="Records">Record dell'attivita' (solo quelli calcolati).</param>
/// <param name="Vo2maxSample">Campione di VO2max; <c>null</c> se omesso.</param>
/// <param name="EnergySample">Energia netta dell'attivita'; <c>null</c> se omessa.</param>
/// <param name="Omitted">Metriche omesse con il motivo, in ordine di chiave.</param>
/// <param name="Anomalies">Anomalie rilevate.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo con cui sono stati calcolati questi risultati.</param>
/// <param name="ComputedAt">Istante UTC del calcolo.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i risultati possono cambiare.</param>
public sealed record ActivityMetricsResponse(
    Guid ActivityId,
    FormulaSport Sport,
    DateOnly Day,
    ActivityLoadEntry? Load,
    double? NormalizedPower,
    double? IntensityFactor,
    double? PacePer100m,
    IReadOnlyList<ActivityZoneEntry> Zones,
    IReadOnlyList<ActivityRecordEntry> Records,
    ActivitySampleEntry? Vo2maxSample,
    ActivitySampleEntry? EnergySample,
    IReadOnlyList<OmissionEntry> Omitted,
    IReadOnlyList<AnomalyReportEntry> Anomalies,
    int AlgorithmVersion,
    DateTimeOffset ComputedAt,
    bool Recomputing);

// ------------------------------------------------------------------ Carico

/// <summary>Un giorno della curva di forma.</summary>
/// <param name="Day">Giorno UTC.</param>
/// <param name="Load">Carico del giorno: somma dei TSS delle attivita' del giorno (0 senza attivita').</param>
/// <param name="Ctl">Carico cronico (forma) a fine giornata.</param>
/// <param name="Atl">Carico acuto (fatica) a fine giornata.</param>
/// <param name="Tsb">Freschezza con cui si affronta il giorno: CTL meno ATL del giorno precedente (0 fino al primo giorno con carico).</param>
public sealed record LoadDayEntry(DateOnly Day, double Load, double Ctl, double Atl, double Tsb);

/// <summary>Risposta di <c>GET /load</c>: un elemento per ogni giorno di <c>[from, to]</c>, anche senza attivita'.</summary>
/// <param name="From">Primo giorno richiesto.</param>
/// <param name="To">Ultimo giorno richiesto.</param>
/// <param name="Sport">Sport del filtro; <c>null</c> = tutti gli sport.</param>
/// <param name="Method">Metodo della curva (<c>ctl-atl-ema-1-over-n</c>).</param>
/// <param name="CtlDays">Costante di CTL usata (giorni, da 1 a 365; predefinita 42).</param>
/// <param name="AtlDays">Costante di ATL usata (giorni, da 1 a 365; predefinita 7).</param>
/// <param name="SeriesStart">Primo giorno con carico dell'utente (dello sport filtrato): le medie partono da qui e i giorni precedenti valgono 0; <c>null</c> se non ce ne sono fino a <paramref name="To"/>.</param>
/// <param name="Days">I giorni, in ordine.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo corrente.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i valori possono cambiare.</param>
public sealed record LoadResponse(
    DateOnly From,
    DateOnly To,
    FormulaSport? Sport,
    string Method,
    int CtlDays,
    int AtlDays,
    DateOnly? SeriesStart,
    IReadOnlyList<LoadDayEntry> Days,
    int AlgorithmVersion,
    bool Recomputing);

// ------------------------------------------------------------------ Riepiloghi

/// <summary>Grandezze di un riepilogo.</summary>
/// <param name="DistanceMeters">Distanza totale in metri.</param>
/// <param name="MovingSeconds">Tempo in movimento in secondi.</param>
/// <param name="ElevationGainMeters">Dislivello positivo in metri (assente = 0).</param>
/// <param name="Tss">Carico (somma dei TSS; le attivita' senza TSS contano 0).</param>
/// <param name="ActivityCount">Numero di attivita'.</param>
public sealed record SummaryTotalsEntry(double DistanceMeters, double MovingSeconds, double ElevationGainMeters, double Tss, int ActivityCount);

/// <summary>Grandezze di un singolo sport.</summary>
/// <param name="Sport">Sport.</param>
/// <param name="Totals">Grandezze dello sport.</param>
public sealed record SportSummaryEntry(FormulaSport Sport, SummaryTotalsEntry Totals);

/// <summary>Un periodo (settimana lunedi'-domenica o mese di calendario, UTC).</summary>
/// <param name="Start">Primo giorno del periodo di calendario (puo' precedere <c>from</c>).</param>
/// <param name="End">Ultimo giorno del periodo di calendario (puo' superare <c>to</c>).</param>
/// <param name="Total">Totali del periodo, per le sole attivita' dell'intervallo richiesto.</param>
/// <param name="BySport">Totali per sport; solo gli sport con attivita'.</param>
public sealed record PeriodSummaryEntry(DateOnly Start, DateOnly End, SummaryTotalsEntry Total, IReadOnlyList<SportSummaryEntry> BySport);

/// <summary>Risposta di <c>GET /summaries</c>: tutti i periodi che intersecano l'intervallo, anche vuoti (con zeri).</summary>
/// <param name="Period">Tipo di periodo.</param>
/// <param name="From">Primo giorno richiesto.</param>
/// <param name="To">Ultimo giorno richiesto.</param>
/// <param name="Method">Metodo (<c>calendar-summaries-utc</c>).</param>
/// <param name="Periods">I periodi, in ordine.</param>
/// <param name="Total">Totali dell'intero intervallo.</param>
/// <param name="BySport">Totali per sport dell'intero intervallo.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo corrente.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i valori possono cambiare.</param>
public sealed record SummariesResponse(
    SummaryPeriod Period,
    DateOnly From,
    DateOnly To,
    string Method,
    IReadOnlyList<PeriodSummaryEntry> Periods,
    SummaryTotalsEntry Total,
    IReadOnlyList<SportSummaryEntry> BySport,
    int AlgorithmVersion,
    bool Recomputing);

// ------------------------------------------------------------------ Confronto

/// <summary>Intervallo di date.</summary>
/// <param name="From">Primo giorno (UTC).</param>
/// <param name="To">Ultimo giorno (UTC).</param>
public sealed record DateRangeEntry(DateOnly From, DateOnly To);

/// <summary>Confronto di una grandezza tra A (base) e B.</summary>
/// <param name="A">Valore del periodo A.</param>
/// <param name="B">Valore del periodo B.</param>
/// <param name="Difference">Differenza assoluta B - A.</param>
/// <param name="PercentChange">Differenza percentuale (B - A) / A * 100; <c>null</c> se A e' zero.</param>
public sealed record MetricComparisonEntry(double A, double B, double Difference, double? PercentChange);

/// <summary>Confronto delle quattro grandezze dei riepiloghi.</summary>
/// <param name="Distance">Distanza (m).</param>
/// <param name="MovingTime">Tempo in movimento (s).</param>
/// <param name="Elevation">Dislivello (m).</param>
/// <param name="Tss">Carico (TSS).</param>
public sealed record TotalsComparisonEntry(MetricComparisonEntry Distance, MetricComparisonEntry MovingTime, MetricComparisonEntry Elevation, MetricComparisonEntry Tss);

/// <summary>Confronto di uno sport.</summary>
/// <param name="Sport">Sport.</param>
/// <param name="Comparison">Confronto delle grandezze dello sport.</param>
public sealed record SportComparisonEntry(FormulaSport Sport, TotalsComparisonEntry Comparison);

/// <summary>Risposta di <c>GET /compare</c>.</summary>
/// <param name="A">Primo intervallo (la base del confronto).</param>
/// <param name="B">Secondo intervallo.</param>
/// <param name="Method">Metodo (<c>period-comparison</c>).</param>
/// <param name="Total">Confronto dei totali.</param>
/// <param name="BySport">Confronto per sport: l'unione degli sport dei due intervalli, con zeri dove uno sport manca.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo corrente.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i valori possono cambiare.</param>
public sealed record CompareResponse(
    DateRangeEntry A,
    DateRangeEntry B,
    string Method,
    TotalsComparisonEntry Total,
    IReadOnlyList<SportComparisonEntry> BySport,
    int AlgorithmVersion,
    bool Recomputing);

// ------------------------------------------------------------------ Record

/// <summary>Record personale su una finestra: il migliore tra le attivita' dell'utente, oppure il motivo dell'assenza.</summary>
/// <param name="Sport">Sport.</param>
/// <param name="Kind">Tipo: <c>power</c> (W) o <c>time</c> (s).</param>
/// <param name="WindowKey">Finestra (<c>5s|1min|5min|20min|60min</c>, <c>1km|5km|10km|half|marathon</c>, <c>100m|400m|1500m</c>).</param>
/// <param name="Unit">Unita' del valore: <c>W</c> o <c>s</c>.</param>
/// <param name="Value">Valore del record (potenza media piu' alta, tempo piu' basso); <c>null</c> se nessuna attivita' ha il dato.</param>
/// <param name="ActivityId">Identificativo (in <c>activities</c>) dell'attivita' da cui viene; <c>null</c> se assente.</param>
/// <param name="Day">Giorno UTC dell'attivita' da cui viene; <c>null</c> se assente.</param>
/// <param name="OmittedReason">Motivo dell'assenza (<c>insufficient-data</c>); <c>null</c> se il record c'e'.</param>
public sealed record RecordEntry(
    FormulaSport Sport,
    string Kind,
    string WindowKey,
    string Unit,
    double? Value,
    Guid? ActivityId,
    DateOnly? Day,
    string? OmittedReason);

/// <summary>Risposta di <c>GET /records</c>: una voce per ogni finestra di ogni sport (13), con il valore o il motivo.</summary>
/// <param name="Items">Le voci, in ordine di sport (run, ride, swim) e finestra.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo corrente.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i record possono cambiare.</param>
public sealed record RecordsResponse(IReadOnlyList<RecordEntry> Items, int AlgorithmVersion, bool Recomputing);

// ------------------------------------------------------------------ Stime

/// <summary>Punto dell'andamento del VO2max.</summary>
/// <param name="Day">Giorno UTC dell'attivita'.</param>
/// <param name="Value">Campione dell'attivita' (ml/kg/min).</param>
/// <param name="Method">Metodo che ha prodotto il campione.</param>
/// <param name="Smoothed">Valore della finestra di 28 giorni dei campioni dello stesso metodo: media in corsa, massimo in bici (il VO2max e' un massimo e un'uscita facile non lo abbassa).</param>
/// <param name="WindowCount">Quanti campioni compongono la finestra.</param>
public sealed record Vo2maxPointEntry(DateOnly Day, double Value, string Method, double Smoothed, int WindowCount);

/// <summary>Stima del VO2max (andamento nel tempo) o il motivo dell'assenza. Indicativa: non e' un test di laboratorio.</summary>
/// <param name="Method">Metodo dell'andamento (<c>vo2max-trend-sma-28d</c>).</param>
/// <param name="Unit"><c>ml/kg/min</c>.</param>
/// <param name="Indicative">Sempre <c>true</c>: la stima e' indicativa.</param>
/// <param name="OmittedReason">Motivo dell'assenza (<c>insufficient-data</c>, ...); <c>null</c> se la stima c'e'.</param>
/// <param name="Latest">Ultimo valore lisciato; <c>null</c> se assente.</param>
/// <param name="Confidence">Confidenza (<c>low|medium|high</c>); <c>null</c> se assente.</param>
/// <param name="Points">Punti dell'andamento nell'intervallo richiesto.</param>
/// <param name="DataUsed">Dati usati, come codici <c>chiave=valore</c>.</param>
/// <param name="Limits">Limiti della stima, come codici.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo.</param>
public sealed record Vo2maxEstimateEntry(
    string Method,
    string Unit,
    bool Indicative,
    string? OmittedReason,
    double? Latest,
    string? Confidence,
    IReadOnlyList<Vo2maxPointEntry> Points,
    IReadOnlyList<string> DataUsed,
    IReadOnlyList<string> Limits,
    int AlgorithmVersion);

/// <summary>Stima della FTP (95% del migliore sforzo di 20 minuti negli ultimi 90 giorni fino a <c>to</c>) o il motivo dell'assenza. Indicativa.</summary>
/// <param name="Method">Metodo (<c>ftp-95pct-20min</c>).</param>
/// <param name="Unit"><c>W</c>.</param>
/// <param name="Indicative">Sempre <c>true</c>.</param>
/// <param name="OmittedReason">Motivo dell'assenza (<c>insufficient-data</c>); <c>null</c> se la stima c'e'.</param>
/// <param name="Watts">FTP stimata; <c>null</c> se assente.</param>
/// <param name="Best20MinWatts">Migliore potenza media su 20 minuti da cui deriva; <c>null</c> se assente.</param>
/// <param name="SourceActivityId">Attivita' (in <c>activities</c>) del migliore sforzo; <c>null</c> se assente.</param>
/// <param name="SourceDay">Giorno UTC del migliore sforzo; <c>null</c> se assente.</param>
/// <param name="EffortCount">Sforzi di 20 minuti considerati; <c>null</c> se assente.</param>
/// <param name="NearBestCount">Sforzi entro il 90% del migliore; <c>null</c> se assente.</param>
/// <param name="Confidence">Confidenza (<c>low|medium|high</c>); <c>null</c> se assente.</param>
/// <param name="DataUsed">Dati usati, come codici <c>chiave=valore</c>.</param>
/// <param name="Limits">Limiti della stima, come codici.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo.</param>
public sealed record FtpEstimateEntry(
    string Method,
    string Unit,
    bool Indicative,
    string? OmittedReason,
    double? Watts,
    double? Best20MinWatts,
    Guid? SourceActivityId,
    DateOnly? SourceDay,
    int? EffortCount,
    int? NearBestCount,
    string? Confidence,
    IReadOnlyList<string> DataUsed,
    IReadOnlyList<string> Limits,
    int AlgorithmVersion);

/// <summary>TDEE di un giorno: metabolismo basale piu' energia netta delle attivita'. Nessun dato del profilo oltre al risultato.</summary>
/// <param name="Day">Giorno UTC.</param>
/// <param name="TotalKj">Dispendio totale in kJ.</param>
/// <param name="BasalKj">Metabolismo basale in kJ.</param>
/// <param name="ActivityKj">Energia netta delle attivita' del giorno in kJ.</param>
/// <param name="Confidence">Confidenza (<c>low|medium</c>).</param>
/// <param name="DataUsed">Dati usati, come codici <c>chiave=valore</c>.</param>
/// <param name="Limits">Limiti della stima, come codici.</param>
public sealed record TdeeDayEntry(DateOnly Day, double TotalKj, double BasalKj, double ActivityKj, string Confidence, IReadOnlyList<string> DataUsed, IReadOnlyList<string> Limits);

/// <summary>TDEE giornaliero per i giorni dell'intervallo con dati sufficienti, oppure il motivo per cui nessun giorno e' calcolabile. Indicativo.</summary>
/// <param name="Method">Metodo (<c>tdee-mifflin-plus-activities</c>).</param>
/// <param name="Unit"><c>kJ</c>.</param>
/// <param name="Indicative">Sempre <c>true</c>.</param>
/// <param name="OmittedReason">Motivo per cui nessun giorno e' calcolabile (<c>missing-threshold</c> se il profilo e' incompleto, ...); <c>null</c> se almeno un giorno c'e'.</param>
/// <param name="OmittedDays">Quanti giorni dell'intervallo non sono calcolabili.</param>
/// <param name="Days">I giorni calcolabili, in ordine.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo.</param>
public sealed record TdeeEstimateEntry(
    string Method,
    string Unit,
    bool Indicative,
    string? OmittedReason,
    int OmittedDays,
    IReadOnlyList<TdeeDayEntry> Days,
    int AlgorithmVersion);

/// <summary>Risposta di <c>GET /estimates</c>: le tre stime, ciascuna con valore, metodo, dati usati, confidenza e limiti oppure il motivo dell'assenza.</summary>
/// <param name="From">Primo giorno dell'intervallo (predefinito: 29 giorni prima di <c>to</c>).</param>
/// <param name="To">Ultimo giorno dell'intervallo e giorno di riferimento della FTP (predefinito: oggi UTC).</param>
/// <param name="Vo2max">Andamento del VO2max.</param>
/// <param name="Ftp">FTP stimata.</param>
/// <param name="Tdee">TDEE giornaliero.</param>
/// <param name="AlgorithmVersion">Versione dell'algoritmo corrente.</param>
/// <param name="Recomputing"><c>true</c> se l'utente ha un ricalcolo in coda o in corso: i valori possono cambiare.</param>
public sealed record EstimatesResponse(
    DateOnly From,
    DateOnly To,
    Vo2maxEstimateEntry Vo2max,
    FtpEstimateEntry Ftp,
    TdeeEstimateEntry Tdee,
    int AlgorithmVersion,
    bool Recomputing);
