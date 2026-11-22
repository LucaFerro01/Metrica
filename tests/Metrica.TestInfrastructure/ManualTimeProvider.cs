namespace Metrica.TestInfrastructure;

/// <summary>
/// Orologio di prova che avanza solo quando lo decide il test (per cache e intervalli minimi). Avanzano insieme l'ora UTC
/// e la marca temporale monotona (<see cref="GetTimestamp"/>, 1 tick = 100 ns): chi misura gli intervalli con
/// <see cref="TimeProvider.GetElapsedTime(long)"/> vede esattamente il tempo avanzato.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now;
    private long _timestamp;

    public ManualTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? DateTimeOffset.UtcNow;
        _timestamp = TimeSpan.TicksPerSecond; // lontano da zero: zero non e' mai una marca valida per i chiamanti
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _timestamp;
        }
    }

    public void Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
            _timestamp += by.Ticks;
        }
    }
}
