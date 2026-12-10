namespace Metrica.Analytics;

// Modelli delle API del profilo, delle proposte, delle zone e delle costanti di carico (nomi degli schemi OpenAPI stabili: quelli del tipo).
// Contengono dati sulla salute: mai nei log. Ogni campo e' obbligatorio nello schema; quelli che possono mancare sono annullabili.

/// <summary>Un valore del profilo con la data da cui vale. Un tipo numerico usa <see cref="ValueNumber"/>, <c>birth_date</c> e <c>sex</c> usano <see cref="ValueText"/>.</summary>
/// <param name="Id">Identificativo del valore (serve per cancellarlo).</param>
/// <param name="Kind">Tipo: <c>hr_max|hr_rest|ftp|run_threshold_pace|css|weight|height|birth_date|sex</c>.</param>
/// <param name="ValidFrom">Primo giorno (UTC) da cui il valore vale.</param>
/// <param name="ValueNumber">Valore numerico nell'unita' del tipo; <c>null</c> per i tipi di testo.</param>
/// <param name="ValueText">Valore testuale (<c>birth_date</c> come <c>yyyy-MM-dd</c>, <c>sex</c> come <c>male|female</c>); <c>null</c> per i tipi numerici.</param>
public sealed record ProfileValueEntry(Guid Id, string Kind, DateOnly ValidFrom, double? ValueNumber, string? ValueText);

/// <summary>Stato di un tipo del profilo: valore in vigore alla data richiesta e storico completo in ordine di data.</summary>
/// <param name="Kind">Tipo del valore.</param>
/// <param name="Unit">Unita' del valore numerico (<c>bpm</c>, <c>W</c>, <c>m/s</c>, <c>kg</c>, <c>cm</c>); <c>null</c> per i tipi di testo.</param>
/// <param name="InForce">Valore in vigore alla data richiesta (l'ultimo con <c>validFrom</c> non successivo; prima del primo vale il primo); <c>null</c> se il tipo non ha valori.</param>
/// <param name="History">Tutti i valori del tipo, dal piu' vecchio.</param>
public sealed record ProfileKindState(string Kind, string? Unit, ProfileValueEntry? InForce, IReadOnlyList<ProfileValueEntry> History);

/// <summary>Proposta di soglia con la spiegazione: solo codici e numeri, nessun testo libero.</summary>
/// <param name="Id">Identificativo della proposta.</param>
/// <param name="Kind">Tipo di soglia proposta (<c>ftp</c> o <c>hr_max</c>).</param>
/// <param name="Value">Valore proposto nell'unita' del tipo.</param>
/// <param name="Confidence">Confidenza della stima: <c>low|medium|high</c>.</param>
/// <param name="Status">Stato: <c>pending|confirmed|rejected|superseded</c>.</param>
/// <param name="Explanation">Dati su cui si basa la stima (metodo, valori usati, confidenza), come chiavi e valori.</param>
/// <param name="CreatedAt">Istante UTC di creazione.</param>
/// <param name="DecidedAt">Istante UTC della decisione; <c>null</c> se ancora in attesa.</param>
public sealed record ProposalEntry(
    Guid Id,
    string Kind,
    double Value,
    string Confidence,
    string Status,
    IReadOnlyDictionary<string, object> Explanation,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt);

/// <summary>Risposta di <c>GET /profile</c>: valori in vigore e storico per tipo, piu' le proposte di soglia in attesa.</summary>
/// <param name="AsOf">Data per cui sono calcolati i valori in vigore (<c>on</c>, oppure oggi UTC).</param>
/// <param name="Kinds">Un elemento per ogni tipo del profilo, in ordine fisso.</param>
/// <param name="PendingProposals">Proposte in attesa dell'utente, dalla piu' recente.</param>
public sealed record ProfileResponse(DateOnly AsOf, IReadOnlyList<ProfileKindState> Kinds, IReadOnlyList<ProposalEntry> PendingProposals);

/// <summary>Risposta di <c>GET /profile/proposals</c>: le proposte dell'utente di ogni stato, dalla piu' recente (al massimo 100).</summary>
/// <param name="Items">Proposte.</param>
public sealed record ProposalList(IReadOnlyList<ProposalEntry> Items);

/// <summary>Esito della conferma: la proposta confermata e il valore di profilo creato (o sostituito) da oggi.</summary>
/// <param name="Proposal">Proposta confermata.</param>
/// <param name="Value">Valore di profilo con <c>validFrom</c> = oggi UTC.</param>
public sealed record ProposalConfirmation(ProposalEntry Proposal, ProfileValueEntry Value);

/// <summary>Zona: limite inferiore e superiore di intensita'. Per FC e potenza sono bpm e W; per il ritmo sono secondi per km (corsa) o per 100 m (nuoto): il limite inferiore (piu' lento) ha il numero piu' alto. <c>null</c> = aperto.</summary>
/// <param name="Number">Numero della zona (da 1).</param>
/// <param name="Name">Nome della zona.</param>
/// <param name="LowerBound">Limite inferiore di intensita' (incluso); <c>null</c> se aperto (ritmo, zona piu' lenta).</param>
/// <param name="UpperBound">Limite superiore di intensita' (escluso); <c>null</c> per la zona piu' intensa.</param>
public sealed record ZoneBandEntry(int Number, string Name, double? LowerBound, double? UpperBound);

/// <summary>Zone di una metrica alla data richiesta.</summary>
/// <param name="Metric">Metrica: <c>hr|power|run_pace|swim_pace</c>.</param>
/// <param name="Unit">Unita' dei limiti: <c>bpm</c>, <c>W</c>, <c>s/km</c>, <c>s/100m</c>.</param>
/// <param name="Sports">Sport in cui la metrica si applica (<c>hr</c>: tutti).</param>
/// <param name="Source"><c>default</c> (dalle soglie in vigore) o <c>custom</c> (limiti sostituiti dall'atleta).</param>
/// <param name="Method">Codice del metodo (<c>hr-karvonen-5</c>, <c>custom</c>, ...); <c>null</c> se le zone mancano.</param>
/// <param name="OmittedReason">Motivo per cui le zone mancano (<c>missing-threshold</c>, <c>invalid-threshold</c>, <c>invalid-limits</c>); <c>null</c> se ci sono.</param>
/// <param name="Zones">Zone in ordine di intensita' crescente; <c>null</c> se mancano.</param>
public sealed record ZoneSet(
    string Metric,
    string Unit,
    IReadOnlyList<string> Sports,
    string Source,
    string? Method,
    string? OmittedReason,
    IReadOnlyList<ZoneBandEntry>? Zones);

/// <summary>Risposta di <c>GET /zones</c>.</summary>
/// <param name="On">Data per cui si calcolano le zone predefinite (<c>on</c>, oppure oggi UTC).</param>
/// <param name="Metrics">Le quattro metriche, in ordine fisso.</param>
public sealed record ZonesResponse(DateOnly On, IReadOnlyList<ZoneSet> Metrics);

/// <summary>Costanti di carico dell'atleta (giorni di CTL e di ATL).</summary>
/// <param name="CtlDays">Costante del carico cronico, intero da 1 a 365 (predefinita 42).</param>
/// <param name="AtlDays">Costante del carico acuto, intero da 1 a 365 (predefinita 7).</param>
public sealed record LoadSettingsResponse(int CtlDays, int AtlDays);

// Corpi delle richieste. Gli handler leggono il JSON a mano (errori per campo con codici stabili, nessun valore nei messaggi): questi tipi
// descrivono la forma nel documento OpenAPI e non si deserializzano.

/// <summary>Corpo di <c>PUT /profile/values</c>.</summary>
/// <param name="Kind">Tipo del valore.</param>
/// <param name="ValidFrom">Data da cui vale (<c>yyyy-MM-dd</c>).</param>
/// <param name="Value">Numero per i tipi numerici; stringa per <c>birth_date</c> (<c>yyyy-MM-dd</c>) e <c>sex</c> (<c>male|female</c>).</param>
public sealed record ProfileValueRequest(string Kind, DateOnly ValidFrom, object Value);

/// <summary>Corpo di <c>PUT /zones/{metric}</c>.</summary>
/// <param name="Limits">Limiti sostitutivi: uno in meno del numero di zone; strettamente crescenti per FC e potenza, strettamente decrescenti per il ritmo (secondi per distanza).</param>
public sealed record ZoneLimitsRequest(IReadOnlyList<double> Limits);

/// <summary>Corpo di <c>PUT /load/settings</c>.</summary>
/// <param name="CtlDays">Costante del carico cronico (1-365).</param>
/// <param name="AtlDays">Costante del carico acuto (1-365).</param>
public sealed record LoadSettingsRequest(int CtlDays, int AtlDays);
