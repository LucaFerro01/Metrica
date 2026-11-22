using System.Diagnostics.CodeAnalysis;

namespace Metrica.Identity;

/// <summary>
/// Validazione e normalizzazione dell'input degli account. Nessun messaggio riporta il valore ricevuto.
/// </summary>
internal static class AccountInput
{
    public const int EmailMaxLength = 254;
    private const int EmailLocalMaxLength = 64;
    private const int EmailLabelMaxLength = 63;

    /// <summary>
    /// Email normalizzata: spazi tagliati e minuscole (REQ-002: unica senza distinguere le maiuscole, salvata normalizzata).
    /// Forma accettata: parte locale e dominio ASCII, un solo <c>@</c>, dominio con almeno due etichette; niente nomi
    /// visualizzati (<c>Nome &lt;a@b.c&gt;</c>), spazi o caratteri di controllo. L'ASCII evita email diverse che
    /// la normalizzazione Unicode renderebbe uguali (o l'inverso) e caratteri di aspetto identico.
    /// </summary>
    public static bool TryNormalizeEmail(string? input, [NotNullWhen(true)] out string? email)
    {
        email = null;
        if (input is null)
        {
            return false;
        }

        var value = input.Trim();
        if (value.Length is 0 or > EmailMaxLength)
        {
            return false;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        if (at < 1 || at != value.LastIndexOf('@'))
        {
            return false;
        }

        if (!IsValidLocalPart(value.AsSpan(0, at)) || !IsValidDomain(value.AsSpan(at + 1)))
        {
            return false;
        }

        email = value.ToLowerInvariant();
        return true;
    }

    /// <summary>Nome visualizzato: spazi tagliati, da 1 a 60 caratteri, senza caratteri di controllo (REQ-002).</summary>
    public static bool TryNormalizeDisplayName(string? input, [NotNullWhen(true)] out string? name)
    {
        name = null;
        var value = input?.Trim();
        if (value is null || value.Length is 0 or > AppUser.DisplayNameMaxLength || value.Any(char.IsControl))
        {
            return false;
        }

        name = value;
        return true;
    }

    private static bool IsValidLocalPart(ReadOnlySpan<char> local)
    {
        if (local.Length > EmailLocalMaxLength || local[0] == '.' || local[^1] == '.')
        {
            return false;
        }

        var previousDot = false;
        foreach (var c in local)
        {
            var dot = c == '.';
            if ((dot && previousDot) || !(dot || IsAtext(c)))
            {
                return false;
            }

            previousDot = dot;
        }

        return true;
    }

    private static bool IsValidDomain(ReadOnlySpan<char> domain)
    {
        var labels = 0;
        var lastLabel = default(ReadOnlySpan<char>);
        foreach (var range in domain.Split('.'))
        {
            var label = domain[range];
            if (label.Length is 0 or > EmailLabelMaxLength || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (var c in label)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    return false;
                }
            }

            labels++;
            lastLabel = label;
        }

        // Almeno due etichette; l'ultima (suffisso) di almeno due caratteri e non solo cifre (un indirizzo IP non e' una email valida).
        return labels >= 2 && lastLabel.Length >= 2 && lastLabel.ContainsAnyExceptInRange('0', '9');
    }

    private static bool IsAtext(char c) =>
        char.IsAsciiLetterOrDigit(c) || "!#$%&'*+/=?^_`{|}~-".Contains(c, StringComparison.Ordinal);
}
