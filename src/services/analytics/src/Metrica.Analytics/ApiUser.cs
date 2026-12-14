using System.Security.Claims;
using Metrica.ServiceDefaults;

namespace Metrica.Analytics;

/// <summary>Identita' e parametri comuni delle API: l'utente viene SOLO dal token (<c>sub</c>), mai da percorso, query, intestazioni o corpo.</summary>
internal static class ApiUser
{
    public static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        try
        {
            userId = principal.GetUserId();
            return true;
        }
        catch (InvalidOperationException)
        {
            userId = Guid.Empty;
            return false;
        }
    }

    /// <summary>
    /// Parametro <c>on</c>: assente = <paramref name="today"/>; presente deve essere <c>yyyy-MM-dd</c>, indicato una sola volta (vuoto, ripetuto o
    /// in un altro formato = <c>false</c>).
    /// </summary>
    public static bool TryParseOn(HttpRequest request, DateOnly today, out DateOnly on)
    {
        on = today;
        if (!request.Query.TryGetValue("on", out var values))
        {
            return true;
        }

        return values.Count == 1 && ProfileLimits.TryParseDate(values[0] ?? string.Empty, out on);
    }
}
