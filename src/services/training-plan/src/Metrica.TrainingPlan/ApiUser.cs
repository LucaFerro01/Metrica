using System.Security.Claims;
using Metrica.ServiceDefaults;

namespace Metrica.TrainingPlan;

/// <summary>Identita' delle API: l'utente viene SOLO dal token (<c>sub</c>), mai da percorso, query, intestazioni o corpo.</summary>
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
}
