using System.ComponentModel.DataAnnotations;

namespace Metrica.Identity;

// Richieste e risposte JSON degli endpoint /account/* (camelCase). I nomi dei tipi sono i nomi degli schemi del documento
// OpenAPI da cui il web genera il client: non cambiarli senza aggiornare il web (T12).
//
// I campi delle richieste sono dichiarati obbligatori ([Required]) e non nullabili: il documento OpenAPI li riporta in
// `required` e il web genera `string`. Il comportamento non cambia: un campo assente o nullo arriva al gestore come `null` (la
// validazione DataAnnotations non e' attiva negli endpoint minimali) e riceve l'errore specifico (`invalid-email`,
// `weak-password`...), non un 400 generico.

/// <summary>Corpo di <c>POST /account/register</c>.</summary>
public sealed record RegisterRequest(
    [property: Required] string Email,
    [property: Required] string Password,
    [property: Required] string DisplayName);

/// <summary>Corpo di <c>POST /account/login</c>.</summary>
public sealed record LoginRequest(
    [property: Required] string Email,
    [property: Required] string Password);

/// <summary>Corpo di <c>PUT /account/profile</c>.</summary>
public sealed record UpdateProfileRequest([property: Required] string DisplayName);

/// <summary>Corpo di <c>POST /account/password</c>.</summary>
public sealed record ChangePasswordRequest(
    [property: Required] string CurrentPassword,
    [property: Required] string NewPassword);

/// <summary>Corpo di <c>POST /account/credentials</c> (solo per gli account senza password).</summary>
public sealed record AddCredentialsRequest(
    [property: Required] string Email,
    [property: Required] string Password);

/// <summary>
/// L'account della sessione (REQ-007): mai l'hash, lo <c>security_stamp</c> o altri segreti. <c>Email</c> e' <c>null</c> per
/// gli account nati da Strava che non hanno ancora aggiunto le credenziali. <c>StravaStatus</c> e' <c>none</c> (nessun collegamento),
/// <c>active</c> o <c>reauth_required</c> (Strava non rinnova piu' i token: va ricollegato); <c>StravaLinked</c> e' vero se esiste un
/// collegamento, in qualunque stato. Nessun altro dato di Strava.
/// </summary>
public sealed record AccountResponse(Guid Id, string DisplayName, string? Email, bool HasPassword, bool StravaLinked, string StravaStatus);
