using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Metrica.Contracts;

/// <summary>
/// Identificatori di envelope deterministici (DEC-009, DEC-017): GUID derivati con SHA-256 dagli
/// argomenti, stabili per gli stessi argomenti e diversi al variare anche di uno solo.
/// </summary>
/// <remarks>
/// Formato: SHA-256 della stringa UTF-8 "tipo|utente|campo|campo|..." in cui l'utente e' il GUID in forma
/// "N" minuscola, ogni campo e' scritto "lunghezza:valore" (nessun valore puo' simulare un separatore) e
/// l'istante e' espresso in ticks UTC. Dei 32 byte dell'hash si usano i primi 16, con i bit di versione
/// (8, "definito dal fornitore") e di variante RFC 4122; il GUID e' letto in big endian, quindi la sua
/// forma testuale segue l'ordine dei byte dell'hash.
/// </remarks>
public static class EnvelopeIds
{
    /// <summary>Id dell'envelope di <see cref="ActivityImported"/> per la revisione recuperata a <paramref name="sourceUpdatedAt"/>.</summary>
    public static Guid ForActivity(Guid userId, string source, string externalId, DateTimeOffset sourceUpdatedAt) =>
        Derive("activity-imported", userId, source, externalId, Ticks(sourceUpdatedAt));

    /// <summary>Id dell'envelope di <see cref="ActivityDeleted"/>.</summary>
    public static Guid ForDeletion(Guid userId, string source, string externalId, DateTimeOffset occurredAt) =>
        Derive("activity-deleted", userId, source, externalId, Ticks(occurredAt));

    /// <summary>Id dell'envelope di <see cref="ActivitySourceRevoked"/>; <paramref name="triggerId"/> identifica l'evento che l'ha causata.</summary>
    public static Guid ForRevocation(Guid userId, string source, string triggerId) =>
        Derive("activity-source-revoked", userId, source, triggerId);

    /// <summary>Id dell'envelope di <c>ActivityStored</c> (activities); <c>kind</c> proprio, mai quello di ingestion (DEC-003).</summary>
    /// <remarks>
    /// <paramref name="occurredAt"/> entra nel calcolo troncato al microsecondo, la precisione di <c>timestamptz</c>:
    /// l'istante pubblicato e quello riletto dal database (e confrontato da analytics) danno lo stesso id.
    /// </remarks>
    public static Guid ForActivityStored(Guid userId, string source, string externalId, DateTimeOffset occurredAt) =>
        Derive("activities-activity-stored", userId, source, externalId, MicrosecondTicks(occurredAt));

    /// <summary>Id dell'envelope di <c>ActivityUpdated</c> (activities); istante troncato al microsecondo.</summary>
    public static Guid ForActivityUpdated(Guid userId, string source, string externalId, DateTimeOffset occurredAt) =>
        Derive("activities-activity-updated", userId, source, externalId, MicrosecondTicks(occurredAt));

    /// <summary>Id dell'envelope di <see cref="ActivityRemoved"/>; istante troncato al microsecondo.</summary>
    public static Guid ForActivityRemoved(Guid userId, string source, string externalId, DateTimeOffset occurredAt) =>
        Derive("activities-activity-removed", userId, source, externalId, MicrosecondTicks(occurredAt));

    /// <summary>Id dell'envelope di un <c>ActivityStored</c> ripubblicato nel giro <paramref name="round"/>; istante troncato al microsecondo.</summary>
    public static Guid ForActivityRepublished(Guid userId, string source, string externalId, DateTimeOffset occurredAt, int round) =>
        Derive(
            "activities-activity-republished",
            userId,
            source,
            externalId,
            MicrosecondTicks(occurredAt),
            round.ToString(CultureInfo.InvariantCulture));

    // 1 microsecondo = 10 ticks.
    private static string MicrosecondTicks(DateTimeOffset instant) =>
        (instant.UtcTicks - (instant.UtcTicks % 10)).ToString(CultureInfo.InvariantCulture);

    private static string Ticks(DateTimeOffset instant) =>
        instant.UtcTicks.ToString(CultureInfo.InvariantCulture);

    private static Guid Derive(string kind, Guid userId, params string[] fields)
    {
        var text = new StringBuilder(kind).Append('|').Append(userId.ToString("N"));
        foreach (var field in fields)
        {
            ArgumentNullException.ThrowIfNull(field);
            text.Append('|').Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field);
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()), hash);
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
