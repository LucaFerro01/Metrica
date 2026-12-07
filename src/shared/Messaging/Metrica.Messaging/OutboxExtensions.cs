using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;

namespace Metrica.Messaging;

/// <summary>Estensioni di <see cref="IOutbox"/> condivise dai servizi.</summary>
public static class OutboxExtensions
{
    /// <summary>
    /// Aggiunge la busta all'outbox SOLO se non c'e' gia' una riga con lo stesso <c>Id</c> (nel database o nel change tracker del contesto):
    /// <c>IOutbox.Add</c> lancerebbe per una chiave duplicata e un rinvio dello stesso lavoro, dopo un commit andato a buon fine, non
    /// deve fallire ne' creare una seconda riga (DEC-017). Non chiama <c>SaveChanges</c>. Restituisce <c>true</c> se la riga e' stata aggiunta.
    /// </summary>
    /// <remarks>
    /// Il controllo e la scrittura non sono atomici: chi chiama serializza gli stessi id (i lavori di Strava lo fanno con il lock di riga
    /// su <c>strava_sync_state</c> dell'utente); in una corsa residua vince la chiave primaria dell'outbox (errore alla <c>SaveChanges</c>,
    /// nessuna riga doppia).
    /// </remarks>
    public static async Task<bool> AddIfAbsentAsync<TContext, T>(
        this IOutbox outbox, TContext db, string subject, EventEnvelope<T> envelope, CancellationToken cancellationToken = default)
        where TContext : DbContext, IOutboxDbContext
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(envelope);

        if (db.Outbox.Local.Any(m => m.Id == envelope.Id)
            || await db.Outbox.AsNoTracking().AnyAsync(m => m.Id == envelope.Id, cancellationToken))
        {
            return false;
        }

        outbox.Add(subject, envelope);
        return true;
    }
}
