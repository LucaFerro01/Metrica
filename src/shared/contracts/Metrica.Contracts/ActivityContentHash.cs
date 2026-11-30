using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Metrica.Contracts;

/// <summary>
/// Hash del contenuto di un'attivita' (DEC-017): SHA-256, esadecimale minuscolo, dei campi normalizzati
/// (sport, inizio, durate, distanza, dislivello, riepilogo, giri, stream, segmenti) scritti in ordine
/// fisso in un buffer binario. Esclude <c>Source</c>, <c>ExternalId</c> e <c>SourceUpdatedAt</c>.
/// </summary>
/// <remarks>
/// Normalizzazione: i numeri sono i 64 bit IEEE 754 (con -0 scritto come +0 e ogni NaN scritto come il
/// NaN canonico <c>double.NaN</c>), lo sport e' scritto per nome dell'enum (riordinare <c>Sport</c> non
/// cambia gli hash), gli interi sono a 64 bit
/// little endian, le stringhe UTF-8 con prefisso di lunghezza, gli istanti i ticks UTC; ogni valore
/// facoltativo e ogni colonna dello stream hanno un byte di presenza (una colonna assente e' diversa da
/// una colonna di soli <c>null</c>); i segmenti assenti equivalgono a una lista vuota. Il risultato non
/// dipende dalla cultura ne' dall'ordine delle proprieta' del JSON.
/// </remarks>
public static class ActivityContentHash
{
    /// <summary>Calcola l'hash del contenuto di <paramref name="activity"/>.</summary>
    public static string Compute(ActivityImported activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new Writer(hash);

        w.Text("metrica-activity-content-v1");
        w.Text(activity.Sport.ToString());
        w.Instant(activity.StartTime);
        w.Number(activity.ElapsedSeconds);
        w.Number(activity.MovingSeconds);
        w.Number(activity.DistanceMeters);
        w.OptNumber(activity.ElevationGainMeters);

        var s = activity.Summary;
        w.OptNumber(s.AvgHeartRate);
        w.OptNumber(s.MaxHeartRate);
        w.OptNumber(s.AvgPowerWatts);
        w.OptNumber(s.AvgCadence);

        w.Int(activity.Laps.Count);
        foreach (var lap in activity.Laps)
        {
            w.Instant(lap.StartTime);
            w.Number(lap.ElapsedSeconds);
            w.Number(lap.DistanceMeters);
        }

        var st = activity.Stream;
        w.Int(st.TimeOffsetSeconds.Count);
        foreach (var t in st.TimeOffsetSeconds)
        {
            w.Number(t);
        }

        w.Column(st.Latitude);
        w.Column(st.Longitude);
        w.Column(st.AltitudeMeters);
        w.Column(st.HeartRate);
        w.Column(st.PowerWatts);
        w.Column(st.Cadence);
        w.Column(st.SpeedMetersPerSecond);

        var segments = activity.Segments;
        w.Int(segments?.Count ?? 0);
        if (segments is not null)
        {
            foreach (var seg in segments)
            {
                w.Text(seg.ExternalSegmentId);
                w.Text(seg.Name);
                w.Number(seg.DistanceMeters);
                w.Number(seg.ElapsedSeconds);
                w.Number(seg.StartOffsetSeconds);
                w.Number(seg.EndOffsetSeconds);
                w.OptInt(seg.PrRank);
                w.OptInt(seg.KomRank);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private readonly struct Writer(IncrementalHash hash)
    {
        public void Int(long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(b, value);
            hash.AppendData(b);
        }

        public void Number(double value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(b, BitConverter.DoubleToInt64Bits(value == 0 ? 0.0 : double.IsNaN(value) ? double.NaN : value));
            hash.AppendData(b);
        }

        public void Instant(DateTimeOffset value) => Int(value.UtcTicks);

        public void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Int(bytes.Length);
            hash.AppendData(bytes);
        }

        public void OptNumber(double? value)
        {
            Presence(value.HasValue);
            if (value.HasValue)
            {
                Number(value.Value);
            }
        }

        public void OptInt(int? value)
        {
            Presence(value.HasValue);
            if (value.HasValue)
            {
                Int(value.Value);
            }
        }

        public void Column(IReadOnlyList<double?>? column)
        {
            Presence(column is not null);
            if (column is null)
            {
                return;
            }

            Int(column.Count);
            foreach (var v in column)
            {
                OptNumber(v);
            }
        }

        private void Presence(bool present) => hash.AppendData([present ? (byte)1 : (byte)0]);
    }
}
