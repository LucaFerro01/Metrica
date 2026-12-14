using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Scrittura ICS (RFC 5545) del calendario di allenamento (REQ-032, AC-021). Funzione pura: nessun I/O, nessun orologio, nessuna cultura.
/// <para>
/// Sicurezza: i testi dell'utente passano per <see cref="SanitizeText"/> (rimozione dei caratteri di controllo, di formato e dei separatori
/// di riga Unicode, normalizzazione dei surrogati, limite di lunghezza) e poi per l'escape TEXT di 3.3.11; nomi di proprieta', parametri e
/// UID sono costanti o derivati con SHA-256, quindi nessun testo dell'utente puo' creare righe o proprieta' nuove. L'unico valore non
/// sottoposto a escape e' <c>PRODID</c>, che e' validato in modo restrittivo.
/// </para>
/// <para>
/// Determinismo: gli eventi sono ordinati per data, poi per id (ordinale), poi per il resto dei campi; <c>DTSTAMP</c> e' la data
/// dell'evento a mezzanotte UTC (non l'ora di generazione), cosi' le stesse entrate producono gli stessi byte.
/// </para>
/// </summary>
public static class IcsWriter
{
    public const int MaxTitleLength = WorkoutLimits.MaxNameLength;

    /// <summary>Limite delle note (UTF-16, su confine di elemento di testo). REQ-042 non lo fissa: assunzione di questo modulo.</summary>
    public const int MaxNotesLength = 2000;

    public const int MaxProductIdLength = 60;

    public const string DefaultTitle = "Allenamento";

    /// <summary>Lunghezza massima di una riga fisica in ottetti, CRLF escluso (RFC 5545 3.1).</summary>
    private const int MaxLineOctets = 75;

    // Argini di sanita' per i numeri della descrizione: valori fuori scala vengono omessi.
    private const double MaxTss = 100_000;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Scrive il calendario in UTF-8 senza BOM, righe terminate da CRLF. <paramref name="events"/> nullo = calendario senza eventi.</summary>
    /// <exception cref="ArgumentException"><paramref name="productId"/> non valido o un elemento di <paramref name="events"/> nullo.</exception>
    public static byte[] Write(IReadOnlyList<IcsEvent>? events, string productId)
    {
        ValidateProductId(productId);
        var ordered = Order(events);

        var sb = new StringBuilder();
        Line(sb, "BEGIN:VCALENDAR");
        Line(sb, "VERSION:2.0");
        Line(sb, "PRODID:" + productId);
        Line(sb, "CALSCALE:GREGORIAN");
        Line(sb, "METHOD:PUBLISH");

        // Occorrenze per id: il primo (in ordine) ha l'UID base, i successivi un suffisso con l'indice di occorrenza.
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in ordered)
        {
            var id = e.Id ?? string.Empty;
            seen.TryGetValue(id, out var occurrence);
            seen[id] = occurrence + 1;
            WriteEvent(sb, e, Uid(id, occurrence));
        }

        Line(sb, "END:VCALENDAR");
        return Utf8.GetBytes(sb.ToString());
    }

    /// <summary>
    /// Sanifica un testo dell'utente: ritorni a capo (CR, LF, CRLF) normalizzati a un solo <c>\n</c>; tabulazione resa spazio; rimossi i caratteri
    /// di controllo (Cc, incluso U+0085 e U+007F), di formato (Cf: bidi, larghezza zero, BOM...) e i separatori di riga/paragrafo (U+2028/U+2029);
    /// i surrogati isolati diventano U+FFFD; spazi iniziali e finali eliminati; troncamento a <paramref name="maxLength"/> unita' UTF-16 su
    /// confine di elemento di testo (mai a meta' di una coppia di surrogati o di un grafema).
    /// </summary>
    public static string SanitizeText(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var previousWasCr = false;
        foreach (var rune in text.EnumerateRunes()) // i surrogati isolati diventano U+FFFD
        {
            var isCr = rune.Value == '\r';
            if (rune.Value == '\n' && previousWasCr)
            {
                previousWasCr = false;
                continue; // la seconda meta' di CRLF
            }

            previousWasCr = isCr;
            if (isCr || rune.Value == '\n')
            {
                sb.Append('\n');
                continue;
            }

            if (rune.Value == '\t')
            {
                sb.Append(' ');
                continue;
            }

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.Format:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                    continue;
            }

            sb.Append(rune);
        }

        var clean = sb.ToString().Trim();
        return Truncate(clean, maxLength).TrimEnd();
    }

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var end = 0;
        while (end < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text.AsSpan(end));
            if (end + next > maxLength)
            {
                break;
            }

            end += next;
        }

        return text[..end];
    }

    private static void ValidateProductId(string? productId)
    {
        if (string.IsNullOrEmpty(productId) || productId.Length > MaxProductIdLength)
        {
            throw new ArgumentException($"PRODID obbligatorio, al massimo {MaxProductIdLength} caratteri.", nameof(productId));
        }

        foreach (var c in productId)
        {
            if (c < 0x20 || c > 0x7E || c is ';' or ',' or '\\')
            {
                throw new ArgumentException("PRODID: solo ASCII stampabile, senza ';', ',' e '\\'.", nameof(productId));
            }
        }
    }

    private static List<IcsEvent> Order(IReadOnlyList<IcsEvent>? events)
    {
        var list = new List<IcsEvent>(events?.Count ?? 0);
        if (events is not null)
        {
            foreach (var e in events)
            {
                list.Add(e ?? throw new ArgumentException("L'elenco degli eventi contiene un elemento nullo.", nameof(events)));
            }
        }

        // Confronto totale su tutti i campi: due eventi uguali per tutto producono comunque byte identici, quindi l'ordinamento
        // (non stabile) e' deterministico a prescindere dall'ordine di ingresso.
        list.Sort(static (a, b) =>
        {
            var c = a.Date.CompareTo(b.Date);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Id ?? string.Empty, b.Id ?? string.Empty);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Title, b.Title);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Notes, b.Notes);
            if (c != 0) return c;
            c = Comparer<WorkoutSport?>.Default.Compare(a.Sport, b.Sport);
            if (c != 0) return c;
            c = Comparer<double?>.Default.Compare(a.DurationSeconds, b.DurationSeconds);
            if (c != 0) return c;
            c = Comparer<double?>.Default.Compare(a.DistanceMeters, b.DistanceMeters);
            return c != 0 ? c : Comparer<double?>.Default.Compare(a.PlannedTss, b.PlannedTss);
        });
        return list;
    }

    /// <summary>UID = esadecimale dei primi 16 ottetti di SHA-256(UTF-8 dell'id) + "@metrica"; dal secondo duplicato "-n" prima di "@".</summary>
    private static string Uid(string id, int occurrence)
    {
        var hash = SHA256.HashData(Utf8.GetBytes(id));
        var hex = Convert.ToHexStringLower(hash.AsSpan(0, 16));
        return occurrence == 0
            ? hex + "@metrica"
            : hex + "-" + occurrence.ToString(CultureInfo.InvariantCulture) + "@metrica";
    }

    private static void WriteEvent(StringBuilder sb, IcsEvent e, string uid)
    {
        var title = SanitizeText(e.Title, MaxTitleLength);
        if (title.Length == 0)
        {
            title = DefaultTitle;
        }

        Line(sb, "BEGIN:VEVENT");
        Line(sb, "UID:" + uid);
        Line(sb, "DTSTAMP:" + DateText(e.Date) + "T000000Z");
        Line(sb, "DTSTART;VALUE=DATE:" + DateText(e.Date));
        if (e.Date < DateOnly.MaxValue) // 9999-12-31 non ha un giorno successivo: DTEND omesso (evento di un giorno)
        {
            Line(sb, "DTEND;VALUE=DATE:" + DateText(e.Date.AddDays(1)));
        }

        Line(sb, "SUMMARY:" + Escape(title));
        Line(sb, "DESCRIPTION:" + Escape(Description(e)));
        Line(sb, "TRANSP:TRANSPARENT");
        Line(sb, "END:VEVENT");
    }

    private static string DateText(DateOnly d) => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Description(IcsEvent e)
    {
        var parts = new List<string>(5);
        if (e.Sport is { } sport)
        {
            parts.Add("Sport: " + SportName(sport));
        }

        if (e.DurationSeconds is { } s && double.IsFinite(s) && s > 0 && s <= WorkoutLimits.MaxTimeSeconds)
        {
            var minutes = (int)Math.Round(s / 60, MidpointRounding.AwayFromZero);
            parts.Add("Durata: " + (minutes / 60).ToString(CultureInfo.InvariantCulture) + ":" + (minutes % 60).ToString("00", CultureInfo.InvariantCulture));
        }

        if (e.DistanceMeters is { } m && double.IsFinite(m) && m > 0 && m <= WorkoutLimits.MaxDistanceMeters)
        {
            parts.Add("Distanza: " + (m / 1000).ToString("0.##", CultureInfo.InvariantCulture) + " km");
        }

        if (e.PlannedTss is { } t && double.IsFinite(t) && !double.IsNegative(t) && t <= MaxTss)
        {
            parts.Add("Carico pianificato: " + t.ToString("0", CultureInfo.InvariantCulture) + " TSS");
        }

        var notes = SanitizeText(e.Notes, MaxNotesLength);
        if (notes.Length > 0)
        {
            parts.Add("Note: " + notes);
        }

        return string.Join('\n', parts);
    }

    private static string SportName(WorkoutSport sport) => sport switch
    {
        WorkoutSport.Run => "Corsa",
        WorkoutSport.Ride => "Bici",
        WorkoutSport.Swim => "Nuoto",
        WorkoutSport.Multisport => "Multisport",
        _ => "Altro",
    };

    /// <summary>Escape TEXT (RFC 5545 3.3.11) su un testo gia' sanificato: l'unico terminatore di riga rimasto e' <c>\n</c>.</summary>
    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case ';': sb.Append('\\').Append(';'); break;
                case ',': sb.Append("\\,"); break;
                case '\n': sb.Append("\\n"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    /// <summary>Aggiunge la riga logica ripiegata a 75 ottetti UTF-8 (continuazioni: CRLF + spazio, lo spazio conta), terminata da CRLF.</summary>
    private static void Line(StringBuilder sb, string line)
    {
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            var n = rune.Utf8SequenceLength;
            if (octets + n > MaxLineOctets)
            {
                sb.Append("\r\n ");
                octets = 1;
            }

            sb.Append(rune.ToString());
            octets += n;
        }

        sb.Append("\r\n");
    }
}
