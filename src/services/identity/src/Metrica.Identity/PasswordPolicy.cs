using Microsoft.AspNetCore.Identity;

namespace Metrica.Identity;

/// <summary>
/// Regola unica delle password (REQ-003): da 12 a 128 caratteri, nessuna regola di composizione (l'unica eccezione, di
/// Identity stesso, e' la password fatta di soli spazi, rifiutata come vuota). Il controllo di lunghezza
/// avviene PRIMA di qualunque hash: l'hash lento su input di lunghezza arbitraria sarebbe un vettore di esaurimento delle
/// risorse. La stessa regola e' applicata da <see cref="MaxLengthPasswordValidator"/> dentro <c>UserManager</c>.
/// </summary>
internal static class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 128;

    /// <summary>Codice dell'errore di Identity per una password oltre <see cref="MaxLength"/>.</summary>
    public const string TooLongErrorCode = "PasswordTooLong";

    public static bool IsValid(string? password) =>
        password is { Length: >= MinLength and <= MaxLength } && !string.IsNullOrWhiteSpace(password);

    /// <summary>Vero per gli errori di Identity che riguardano la forza della password (non la verifica di quella attuale).</summary>
    public static bool IsWeakPasswordError(IdentityError error) =>
        error.Code.StartsWith("Password", StringComparison.Ordinal)
        && !string.Equals(error.Code, nameof(IdentityErrorDescriber.PasswordMismatch), StringComparison.Ordinal);
}

/// <summary>
/// La lunghezza minima la controlla <c>PasswordValidator</c> di Identity (<c>RequiredLength</c>); questo validatore aggiunge
/// il massimo di <see cref="PasswordPolicy.MaxLength"/> caratteri, che Identity non conosce. Il messaggio non riporta la password.
/// </summary>
internal sealed class MaxLengthPasswordValidator : IPasswordValidator<AppUser>
{
    public Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password) =>
        Task.FromResult(password is { Length: > PasswordPolicy.MaxLength }
            ? IdentityResult.Failed(new IdentityError
            {
                Code = PasswordPolicy.TooLongErrorCode,
                Description = $"La password non puo' superare {PasswordPolicy.MaxLength} caratteri.",
            })
            : IdentityResult.Success);
}
