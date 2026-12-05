namespace Metrica.Ingestion.Strava;

/// <summary>Istanti confrontati con le colonne <c>timestamptz</c> (DEC-018).</summary>
internal static class StoredInstants
{
    /// <summary>
    /// Istante UTC alla risoluzione di <c>timestamptz</c> (il microsecondo, per troncamento). Un <c>OccurredAt</c> a 100 ns confrontato con un
    /// valore gia' salvato darebbe un «piu' recente» spurio per lo stesso evento riconsegnato: si usa PRIMA di confrontare e di scrivere.
    /// </summary>
    public static DateTimeOffset Truncate(DateTimeOffset instant)
    {
        var ticks = instant.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }
}
