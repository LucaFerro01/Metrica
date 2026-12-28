using System.Globalization;
using System.Text.RegularExpressions;

namespace Metrica.IntegrationTests.Support;

/// <summary>
/// Cio che NON deve comparire nei log (REQ-034): coordinate GPS in varie rappresentazioni, valori distintivi di frequenza
/// cardiaca e potenza, frammenti del contenuto del file, nome del file, frammenti del corpo dell'evento. Le ricerche sono
/// espressioni regolari con limiti che evitano falsi positivi (cifre dentro identificatori, tempi in ms, porte).
/// </summary>
internal sealed class PrivacyProbes
{
    /// <summary>
    /// Corpo dell'evento <c>ActivityImported</c>: frammenti del suo JSON (nome del campo tra virgolette seguito da <c>:</c>,
    /// maiuscole rispettate). Il solo nome del campo non basta: appare nei log del modello di EF Core (<c>a.ElapsedSeconds</c>).
    /// </summary>
    public static readonly string[] EventBodyFragments =
    [
        "\"timeOffsetSeconds\":[", "\"latitude\":[", "\"longitude\":[", "\"altitudeMeters\":[", "\"heartRate\":[",
        "\"powerWatts\":[", "\"cadence\":[", "\"speedMetersPerSecond\":[", "\"avgHeartRate\":", "\"elapsedSeconds\":",
        "\"externalId\":", "\"distanceMeters\":",
    ];

    /// <summary>
    /// Corpo di un evento del webhook di Strava (strava-sync REQ-026): nomi dei campi JSON seguiti da <c>:</c> (il solo nome non basta,
    /// <c>owner_id</c> e' anche una colonna del modello di EF Core), maiuscole rispettate.
    /// </summary>
    public static readonly string[] WebhookBodyFragments =
    [
        "\"object_type\":", "\"object_id\":", "\"aspect_type\":", "\"owner_id\":", "\"subscription_id\":", "\"event_time\":", "\"updates\":",
    ];

    /// <summary>Lunghezza minima di un valore sensibile registrato con <see cref="AddSecret"/>: i valori piu' corti (<c>corta</c>) sono input banali dei test e darebbero falsi positivi.</summary>
    public const int MinSecretLength = 8;

    // Intestazione e inizio del payload base64url ("eyJ" e' "{\""): bastano due segmenti, un JWT troncato in un log e' comunque una perdita.
    private static readonly Regex JwtShape = new(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Indirizzo email: parte locale, @, dominio con almeno un punto e suffisso alfabetico (non "Pacchetto@1.2.3").
    private static readonly Regex EmailShape = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Un'intestazione di autorizzazione con un valore lungo (anche un token opaco, come quelli di Strava, che non e' un JWT).
    private static readonly Regex BearerShape = new(@"Bearer\s+[A-Za-z0-9._~+/=\-]{16,}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Il percorso del webhook di Strava seguito da QUALUNQUE segmento (il segreto sta li'): ammesso solo il segno mascherato "/webhooks/strava/*".
    private static readonly Regex WebhookPathShape = new(@"/webhooks/strava/(?![*{])[^\s/?""'|]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // La sfida di verifica: nome del parametro di query con un valore (il token di verifica e' li').
    private static readonly Regex WebhookQueryShape = new(@"hub\.(?:verify_token|challenge)(?:=|%3D)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly List<(string Name, Regex Pattern)> _patterns = [];
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    // Pattern i cui risultati non si stampano mai (ne' il valore ne' l'estratto del log che lo contiene): segreti, JWT, email.
    private readonly HashSet<Regex> _masked = [];

    // Prefisso delle categorie di log di trasporto della libreria NATS.
    private const string NatsCategoryPrefix = "NATS.Client.";

    // Pattern non applicati ai log di trasporto di NATS (DEC-009): interi distintivi e coordinate con meno di 4 decimali, che
    // coincidono per caso con contatori, durate e nomi casuali. Segreti, JWT, email, coordinate precise e frammenti restano attivi.
    private readonly HashSet<Regex> _skippedForNats = [];

    public int Count => _patterns.Count;

    /// <summary>
    /// Qualunque JWT (<c>eyJ...</c>): i token di identity (access token firmati) non devono comparire in nessun log, anche se il
    /// test non ne conosce il valore (li tiene il gateway sul server).
    /// </summary>
    public PrivacyProbes AddJwtPattern()
    {
        _patterns.Add(("un JWT (eyJ...)", JwtShape));
        _masked.Add(JwtShape);
        return this;
    }

    /// <summary>
    /// Strava (REQ-004, REQ-026): un valore dopo <c>Bearer</c> (token opaco o di servizio, di qualunque valore), il percorso del webhook con un
    /// segmento qualunque dopo <c>/webhooks/strava/</c> (il segreto) e i parametri <c>hub.verify_token</c>/<c>hub.challenge</c> con un valore.
    /// </summary>
    public PrivacyProbes AddStravaPatterns()
    {
        foreach (var (name, pattern) in new[]
        {
            ("un valore dopo Bearer", BearerShape),
            ("il percorso del webhook di Strava con un segmento", WebhookPathShape),
            ("un parametro della sfida del webhook di Strava", WebhookQueryShape),
        })
        {
            _patterns.Add((name, pattern));
            _masked.Add(pattern);
        }

        return this;
    }

    /// <summary>Frammenti del JSON di un evento del webhook di Strava (<see cref="WebhookBodyFragments"/>).</summary>
    public PrivacyProbes AddWebhookBody()
    {
        foreach (var fragment in WebhookBodyFragments)
        {
            AddText("corpo di un evento del webhook", fragment, ignoreCase: false);
        }

        return this;
    }

    /// <summary>Qualunque indirizzo email (REQ-026): nei log non ne compare nessuno, di qualunque utente.</summary>
    public PrivacyProbes AddEmailPattern()
    {
        _patterns.Add(("un indirizzo email", EmailShape));
        _masked.Add(EmailShape);
        return this;
    }

    /// <summary>
    /// Un valore generato dal test che non deve comparire nei log (password, anche dei tentativi falliti, token, codice, <c>state</c>,
    /// secret): confronto ESATTO (maiuscole comprese), anche nella forma con percentuale (<c>Uri.EscapeDataString</c>) se diversa.
    /// I valori piu' corti di <see cref="MinSecretLength"/> si ignorano e uno gia' registrato non si ripete. Restituisce vero se
    /// il valore e' stato aggiunto.
    /// </summary>
    public bool AddSecret(string name, string? value, bool ignoreCase = false)
    {
        if (value is null || value.Length < MinSecretLength || !_secrets.Add(value))
        {
            return false;
        }

        // Il valore non compare mai nei messaggi: solo il suo numero d'ordine di registrazione.
        var label = $"{name} <valore registrato #{_secrets.Count}>";
        var options = ignoreCase ? RegexOptions.CultureInvariant | RegexOptions.IgnoreCase : RegexOptions.CultureInvariant;
        var forms = new List<(string Suffix, string Text)> { (string.Empty, value) };
        // Anche nelle forme in cui un log o un corpo potrebbe riportarlo: con percentuale (query) e con escape JSON.
        forms.Add((" (con percentuale)", Uri.EscapeDataString(value)));
        forms.Add((" (con escape JSON)", System.Text.Json.JsonSerializer.Serialize(value)[1..^1]));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (suffix, text) in forms.Where(f => seen.Add(f.Text)))
        {
            var pattern = new Regex(Regex.Escape(text), options);
            _patterns.Add((label + suffix, pattern));
            _masked.Add(pattern);
        }

        return true;
    }

    /// <summary>Quanti valori sensibili esatti sono registrati (senza i pattern generici).</summary>
    public int SecretCount => _secrets.Count;

    /// <summary>Una coordinata (latitudine o longitudine) in tutte le forme in cui un log potrebbe stamparla.</summary>
    public PrivacyProbes AddCoordinate(string name, double value)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("it-IT"), CultureInfo.GetCultureInfo("de-DE") })
        {
            var texts = new List<string> { value.ToString("R", culture) };
            for (var decimals = 4; decimals <= 7; decimals++)
            {
                texts.Add(Rounded(value, decimals, culture));
                texts.Add(Truncated(value, decimals, culture));
            }

            foreach (var text in texts)
            {
                if (seen.Add(text))
                {
                    // Non preceduta da cifra o separatore: "145.1234" non e' la coordinata 45.1234. Una forma con meno di 4 decimali ("45.1", la
                    // coordinata esatta) non e' seguita da una cifra: "45.1358" (un tempo in ms) e' un altro numero; le forme piu' lunghe (troncate) si' possono esserlo.
                    var separator = text.LastIndexOfAny(['.', ',']);
                    var shortForm = separator >= 0 && text.Length - separator - 1 < 4;
                    var tail = shortForm ? @"(?!\d)" : string.Empty;
                    var pattern = new Regex($@"(?<!\d)(?<!\d\.){Regex.Escape(text)}{tail}", RegexOptions.CultureInvariant);
                    _patterns.Add(($"{name} come '{text}'", pattern));
                    // Anche la forma senza separatore (coordinata intera, zero decimali) e' una forma breve.
                    if (shortForm || separator < 0)
                    {
                        _skippedForNats.Add(pattern);
                    }
                }
            }
        }

        return this;
    }

    /// <summary>
    /// Un intero distintivo (frequenza cardiaca, potenza). Si vedono <c>173</c>, <c>173.0</c>, <c>173bpm</c>, <c>389W</c> e l'elemento di
    /// un array (<c>[170,173,175]</c>); non si vedono il numero dentro un altro (<c>1173</c>, <c>0.173</c>, <c>12,173</c>), dentro un
    /// identificativo (<c>0HN5173A</c>, <c>50173</c>) o con una frazione lunga come i tempi di Kestrel (<c>173,1861</c>) e del client NATS su Linux (<c>173.104ms</c>).
    /// Dopo il numero si ammette solo una unita' (<c>bpm</c>, <c>W</c>, <c>watts</c>, <c>rpm</c>) o un carattere non alfanumerico: <c>173ms</c> e un identificativo esadecimale che inizia con <c>173f0e...</c> non sono una FC.
    /// </summary>
    public PrivacyProbes AddNumber(string name, int value)
    {
        var pattern = new Regex($@"(?:(?<![\w.])(?<!\d[.,])|(?<=\[[\d,.\s]*,\s*)){value}(?:(?=(?:bpm|W|watts?|rpm)\b)|(?!\w))(?!\.\d{{3,}}|,\d{{4,}})", RegexOptions.CultureInvariant);
        _patterns.Add(($"{name} = {value}", pattern));
        _skippedForNats.Add(pattern);
        return this;
    }

    /// <summary>Un frammento di testo (contenuto del file, nome del file, corpo dell'evento), senza distinguere maiuscole.</summary>
    public PrivacyProbes AddText(string name, string text, bool ignoreCase = true)
    {
        var options = ignoreCase ? RegexOptions.CultureInvariant | RegexOptions.IgnoreCase : RegexOptions.CultureInvariant;
        _patterns.Add(($"{name} '{text}'", new Regex(Regex.Escape(text), options)));
        return this;
    }

    public PrivacyProbes AddEventBody()
    {
        foreach (var fragment in EventBodyFragments)
        {
            AddText("corpo dell'evento", fragment, ignoreCase: false);
        }

        return this;
    }

    public PrivacyProbes Merge(PrivacyProbes other)
    {
        _patterns.AddRange(other._patterns);
        _masked.UnionWith(other._masked);
        _skippedForNats.UnionWith(other._skippedForNats);
        _secrets.UnionWith(other._secrets);
        return this;
    }

    /// <summary>Descrizioni (che cosa e dove) di tutte le corrispondenze trovate nelle voci date; vuoto = nessuna perdita.</summary>
    public IReadOnlyList<string> Find(IEnumerable<LogEntry> entries)
    {
        var findings = new List<string>();
        foreach (var entry in entries)
        {
            var natsTransport = entry.Category.StartsWith(NatsCategoryPrefix, StringComparison.Ordinal);
            foreach (var (name, pattern) in _patterns)
            {
                if (natsTransport && _skippedForNats.Contains(pattern))
                {
                    continue;
                }

                var match = pattern.Match(entry.Text);
                if (match.Success)
                {
                    if (_masked.Contains(pattern))
                    {
                        findings.Add($"[{entry.Service}/{entry.Level}] {entry.Category}: {name} (estratto omesso)");
                        continue;
                    }

                    var from = Math.Max(0, match.Index - 40);
                    var excerpt = entry.Text.Substring(from, Math.Min(entry.Text.Length - from, 120));
                    findings.Add($"[{entry.Service}/{entry.Level}] {entry.Category}: {name} in «{excerpt}»");
                }
            }
        }

        return findings;
    }

    private static string Rounded(double value, int decimals, CultureInfo culture) =>
        Math.Round(value, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals, culture);

    private static string Truncated(double value, int decimals, CultureInfo culture)
    {
        var factor = Math.Pow(10, decimals);
        return (Math.Truncate(value * factor) / factor).ToString("F" + decimals, culture);
    }
}
