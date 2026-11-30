using System.Diagnostics.CodeAnalysis;

namespace Metrica.Identity;

/// <summary>
/// Validazione del <c>returnUrl</c> degli accessi esterni (T07): solo un percorso locale, mai un indirizzo che il browser
/// possa interpretare come un altro sito (nessun redirect aperto).
/// </summary>
internal static class ReturnUrls
{
    /// <summary>Destinazione quando il <c>returnUrl</c> manca.</summary>
    public const string Root = "/";

    /// <summary>Lunghezza massima accettata.</summary>
    public const int MaxLength = 2048;

    /// <summary>
    /// Valido solo se inizia con <c>/</c>, non con <c>//</c> ne' con <c>/\</c> (il browser li tratta come un indirizzo
    /// relativo al protocollo, cioe' un altro sito), non ha caratteri di controllo (CR, LF, tabulazione, DEL e C1: i browser
    /// scartano alcuni di questi dagli indirizzi e permetterebbero di nascondere un host) e non e' piu' lungo di
    /// <see cref="MaxLength"/>.
    /// </summary>
    public static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || value[0] != '/')
        {
            return false;
        }

        if (value.Length > 1 && (value[1] == '/' || value[1] == '\\'))
        {
            return false;
        }

        return !value.Any(char.IsControl);
    }

    /// <summary>Un <c>returnUrl</c> assente o vuoto vale <see cref="Root"/>; altrimenti deve essere valido.</summary>
    public static bool TryNormalize(string? value, [NotNullWhen(true)] out string? returnUrl)
    {
        returnUrl = string.IsNullOrEmpty(value) ? Root : value;
        if (IsValid(returnUrl))
        {
            return true;
        }

        returnUrl = null;
        return false;
    }
}
