namespace Metrica.TrainingPlan;

/// <summary>
/// Isolamento per utente (REQ-043): nessun filtro globale, ogni query dei dati di un utente passa esplicitamente da qui
/// (l'utente viene solo dal <c>sub</c> del token).
/// </summary>
public static class UserScope
{
    /// <summary>Restringe la query alle righe dell'utente indicato.</summary>
    public static IQueryable<T> ForUser<T>(this IQueryable<T> query, Guid userId) where T : class, IUserOwned
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Where(e => e.UserId == userId);
    }
}
