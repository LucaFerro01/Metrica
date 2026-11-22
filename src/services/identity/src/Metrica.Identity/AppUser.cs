using Microsoft.AspNetCore.Identity;

namespace Metrica.Identity;

/// <summary>
/// Utente del servizio (tabella <c>users</c>). <c>UserName</c> e' sempre l'identificativo dell'utente in formato "D"
/// (mai l'email: DEC-013); l'email e la password sono facoltative perche' un account nato da Strava non le ha.
/// </summary>
public sealed class AppUser : IdentityUser<Guid>
{
    /// <summary>Lunghezza massima del nome visualizzato; il minimo e' 1 (validato dall'applicazione, colonna <c>text</c>).</summary>
    public const int DisplayNameMaxLength = 60;

    /// <summary>Nome mostrato nell'interfaccia e nel claim <c>name</c> dei token (1-60 caratteri).</summary>
    public string DisplayName { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
