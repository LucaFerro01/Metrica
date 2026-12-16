using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Metrica.TrainingPlan;

/// <summary>
/// Intestazione <c>Content-Disposition</c> dei file scaricati (RFC 6266). Il testo dell'utente non entra mai grezzo: si tengono lettere, cifre, <c>-</c>, <c>_</c>
/// e <c>.</c> tra due caratteri alfanumerici (mai due punti di fila: nessun <c>..</c>), tutto il resto diventa <c>-</c>; il nome e' limitato e mai vuoto.
/// <c>filename</c> e' ASCII (le lettere accentate perdono l'accento, le altre cadono); <c>filename*</c> porta il nome Unicode ripulito con la codifica percentuale.
/// </summary>
internal static partial class FitDownload
{
    /// <summary>Caratteri (punti di codice) del nome dell'utente nel nome del file.</summary>
    public const int MaxNameRunes = 40;

    private const string Fallback = "workout";
    private const string Extension = ".fit";

    [GeneratedRegex("^(con|prn|aux|nul|com[1-9]|lpt[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedDeviceName();

    /// <param name="name">Titolo dell'allenamento (qualsiasi testo, anche <c>null</c>).</param>
    /// <param name="suffix">Suffisso generato dal servizio (solo ASCII sicuro, ad esempio <c>-2-ride</c>), sempre in coda al nome.</param>
    public static string ContentDisposition(string? name, string? suffix)
    {
        var unicode = Truncate(Clean(name ?? string.Empty), MaxNameRunes);
        var ascii = Clean(ToAscii(unicode));
        var tail = suffix ?? string.Empty;
        return $"attachment; filename=\"{Final(ascii, tail)}{Extension}\"; filename*=UTF-8''{PercentEncode(Final(unicode, tail) + Extension)}";
    }

    private static string Final(string name, string tail)
    {
        if (name.Length == 0)
        {
            name = Fallback;
        }

        var combined = name + tail;
        var firstDot = combined.IndexOf('.', StringComparison.Ordinal);
        var stem = firstDot < 0 ? combined : combined[..firstDot];
        return ReservedDeviceName().IsMatch(stem) ? Fallback + "-" + combined : combined;
    }

    /// <summary>Solo lettere, cifre, <c>-</c>, <c>_</c> e <c>.</c> isolato; il resto diventa <c>-</c>; trattini consecutivi fusi; bordi tagliati.</summary>
    private static string Clean(string text)
    {
        var runes = text.EnumerateRunes().ToList();
        var builder = new StringBuilder();
        for (var i = 0; i < runes.Count; i++)
        {
            var rune = runes[i];
            var keep = Rune.IsLetterOrDigit(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                || rune.Value is '_' or '-'
                || (rune.Value == '.' && i > 0 && i + 1 < runes.Count && Rune.IsLetterOrDigit(runes[i - 1]) && Rune.IsLetterOrDigit(runes[i + 1]));
            var output = keep ? rune.ToString() : "-";
            if (output == "-" && builder.Length > 0 && builder[^1] == '-')
            {
                continue;
            }

            builder.Append(output);
        }

        return builder.ToString().Trim('-', '_', '.');
    }

    private static string Truncate(string text, int maxRunes)
    {
        var runes = text.EnumerateRunes().Take(maxRunes);
        return string.Concat(runes.Select(r => r.ToString())).Trim('-', '_', '.');
    }

    private static string ToAscii(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.')
            {
                builder.Append(c);
            }
            else if (c < 128 || char.IsLetterOrDigit(c))
            {
                builder.Append(c < 128 ? '-' : '\0');   // ASCII non ammesso: trattino; lettere non ASCII: da scartare
            }
        }

        return builder.ToString().Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    private static string PercentEncode(string text)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.')
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}
