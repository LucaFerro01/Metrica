using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Guardia della versione dell'algoritmo (REQ-019; AC-019): i risultati delle formule e del calcolo per attivita' su dati di riferimento
/// FISSI producono un hash; se una formula, una soglia di anomalia o una tabella di zone cambia, l'hash cambia e il test fallisce finche'
/// non si incrementa <see cref="AlgorithmInfo.Version"/> e si aggiornano <see cref="GoldenVersion"/> e <see cref="GoldenHash"/> qui sotto.
/// </summary>
/// <remarks>
/// I numeri si scrivono con 9 cifre significative (<c>G9</c>) per non dipendere dall'ultimo bit di <c>Math.Pow</c> e <c>Math.Exp</c> tra
/// piattaforme. I dati sono interi o decimali semplici generati da formule intere, senza numeri casuali. Nessun accesso al database.
/// </remarks>
[Trait("Category", "Metrics")]
public sealed class AlgorithmGoldenTests
{
    /// <summary>Versione dell'algoritmo a cui si riferisce <see cref="GoldenHash"/>.</summary>
    private const int GoldenVersion = 1;

    /// <summary>
    /// Hash dei risultati sui dati di riferimento alla versione <see cref="GoldenVersion"/>. Aggiornato (versione invariata) quando il trend
    /// VO2max in bici e' passato da media a massimo: i risultati per attivita' salvati non cambiano, il trend si calcola in lettura (ADR 0011).
    /// </summary>
    private const string GoldenHash = "833838b660d4a0ba21324b12ab1b3512f442277d78c0928e1d0e38116d6e070d";

    [Fact]
    public void ResultsOnTheReferenceData_MatchTheGoldenHash_ForTheCurrentAlgorithmVersion()
    {
        var actual = ReferenceHash();

        Assert.True(
            AlgorithmInfo.Version == GoldenVersion && actual == GoldenHash,
            $"I risultati delle formule sui dati di riferimento non coincidono con quelli attesi dalla versione {GoldenVersion} "
            + $"(versione corrente {AlgorithmInfo.Version}, hash ottenuto {actual}, atteso {GoldenHash}). "
            + "Se la modifica a una formula, a una soglia di anomalia o a una tabella di zone e' voluta, incrementare AlgorithmInfo.Version "
            + "(i risultati gia' salvati vanno ricalcolati) e aggiornare GoldenVersion e GoldenHash in questo test; altrimenti ripristinare la formula. "
            + "Se si e' incrementata solo la versione senza modificare formule, aggiornare comunque GoldenVersion.");
    }

    [Fact]
    public void TheHash_ChangesWhenAnInputOfTheCalculationChanges()
    {
        // Guardia della guardia: l'hash dipende davvero dai risultati (una soglia diversa cambia TSS e zone).
        Assert.NotEqual(ReferenceHash(), ReferenceHash(ftp: 236));
        Assert.Equal(ReferenceHash(), ReferenceHash());   // ed e' deterministico
    }

    // ------------------------------------------------------------------ dati di riferimento

    private static string ReferenceHash(double ftp = 235)
    {
        var results = new List<object?>();
        var profile = Profile(ftp);
        var computedAt = new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
        var noOverrides = new Dictionary<string, double[]>();
        var customHr = new Dictionary<string, double[]> { [ZoneMetrics.HeartRate] = [120, 140, 160, 180], [ZoneMetrics.RunPace] = [330, 300, 270, 250] };

        foreach (var activity in new[] { Ride(), Run(), Swim(), Other() })
        {
            var computed = ActivityMetricsComputation.Compute(activity, profile, noOverrides, AlgorithmInfo.Version, computedAt);
            results.Add(computed.Metric);
            results.Add(computed.BestEfforts.OrderBy(b => b.Kind, StringComparer.Ordinal).ThenBy(b => b.WindowKey, StringComparer.Ordinal).ToList());
        }

        results.Add(ActivityMetricsComputation.Compute(Run(), profile, customHr, AlgorithmInfo.Version, computedAt).Metric);
        results.Add(ActivityMetricsComputation.Compute(Ride(), ProfileInForce.Resolve([], new DateOnly(2026, 3, 1)), noOverrides, AlgorithmInfo.Version, computedAt).Metric);

        results.Add(Zones.HeartRate(188, 52));
        results.Add(Zones.Power(ftp));
        results.Add(Zones.RunPace(263));
        results.Add(Zones.SwimPace(91));
        results.Add(Distance.HaversineMeters(45, 9, 45.01, 9.02));

        var loads = Enumerable.Range(0, 60).Where(d => d % 5 != 0)
            .Select(d => new ActivityLoad(new DateOnly(2026, 1, 1).AddDays(d), (d * 37 % 11 + 1) * 12.5))
            .ToList();
        results.Add(Fitness.Compute(loads, new DateOnly(2026, 1, 10), new DateOnly(2026, 2, 28)));
        results.Add(Fitness.Compute(loads, new DateOnly(2026, 1, 10), new DateOnly(2026, 2, 28), 28, 5));

        var summaries = Enumerable.Range(0, 40)
            .Select(d => new SummaryActivity(
                new DateOnly(2026, 1, 1).AddDays(d), (FormulaSport)(d % 4), 5000 + d * 311.5, 1800 + d * 17, d % 3 == 0 ? null : d * 4.5, 40 + d % 7 * 9))
            .ToList();
        results.Add(Summaries.Compute(summaries, SummaryPeriod.Week, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 9)));
        results.Add(Summaries.Compute(summaries, SummaryPeriod.Month, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 9)));
        results.Add(Comparison.Compare(summaries, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 14), new DateOnly(2026, 1, 15), new DateOnly(2026, 1, 28)));

        var powerRecords = Enumerable.Range(0, 6)
            .Select(k => new PowerRecord(Guid.Parse($"00000000-0000-0000-0000-00000000000{k}"), new DateOnly(2026, 1, 1).AddDays(k * 9), 230 + k * 7 % 5 * 6))
            .ToList();
        var ftpEstimate = Estimates.FtpEstimate(powerRecords, new DateOnly(2026, 2, 20));
        results.Add(ftpEstimate);
        results.Add(ThresholdProposals.ProposeFtp(ftpEstimate, 200));
        results.Add(ThresholdProposals.ProposeFtp(ftpEstimate, 219));
        results.Add(Estimates.Vo2maxTrend(
            Enumerable.Range(0, 12).Select(k => new Vo2maxPoint(new DateOnly(2026, 1, 1).AddDays(k * 4), 50 + k % 4 * 1.5, k % 3 == 0 ? Estimates.MethodVo2Run : Estimates.MethodVo2Ride)).ToList()));
        results.Add(Estimates.BasalMetabolicRateKcal(172, 68.5, 40.7, FormulaSex.Female));
        results.Add(Estimates.DailyEnergyExpenditure(new DailyEnergyInput(172, 68.5, 40.7, FormulaSex.Female, [new ActivityEnergySample(1500, Estimates.MethodEnergyPower), new ActivityEnergySample(600, Estimates.MethodEnergyKeytelFemale)])));
        results.Add(ThresholdProposals.ProposeMaxHeartRate(
            Enumerable.Range(0, 5).Select(k => new ObservedHeartRate(Guid.Parse($"00000000-0000-0000-0000-00000000010{k}"), new DateOnly(2026, 1, 1).AddDays(k), 180 + k % 3 * 2)).ToList(),
            175));
        results.Add(ThresholdProposals.ActivityMaxHeartRate([.. Enumerable.Range(0, 20).Select(i => (double)i)], Series(20, i => 140.0 + i)));

        var text = new StringBuilder();
        Canonical.Write(text, results);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    private static List<double?> Series(int count, Func<int, double?> value) => [.. Enumerable.Range(0, count).Select(value)];

    private static ProfileInForce Profile(double ftp)
    {
        var from = new DateOnly(2020, 1, 1);
        ProfileValue Number(string kind, double value) =>
            new() { Id = Guid.Empty, UserId = Guid.Empty, Kind = kind, ValidFrom = from, ValueNumber = value };
        ProfileValue Text(string kind, string value) =>
            new() { Id = Guid.Empty, UserId = Guid.Empty, Kind = kind, ValidFrom = from, ValueText = value };
        return ProfileInForce.Resolve(
            [
                Number(ProfileKinds.Ftp, ftp), Number(ProfileKinds.HeartRateMax, 188), Number(ProfileKinds.HeartRateRest, 52),
                Number(ProfileKinds.Weight, 68.5), Number(ProfileKinds.Height, 172), Text(ProfileKinds.BirthDate, "1985-06-15"),
                Text(ProfileKinds.Sex, "female"), Number(ProfileKinds.RunThresholdPace, 3.8), Number(ProfileKinds.Css, 1.1),
            ],
            new DateOnly(2026, 3, 1));
    }

    private static StoredActivity Activity(string sport, int points, DateTimeOffset start, Func<int, double> time) =>
        new()
        {
            Id = new Guid("00000000-0000-0000-0000-0000000000aa"),
            UserId = new Guid("00000000-0000-0000-0000-0000000000bb"),
            Source = "file",
            ExternalId = "golden",
            Sport = sport,
            StartTime = start,
            MovingSeconds = points,
            ElapsedSeconds = points,
            DistanceMeters = points * 3.4,
            Laps = "[]",
            TimeOffsetSeconds = [.. Enumerable.Range(0, points).Select(time)],
        };

    private static double?[] Column(int points, Func<int, double?> value) => [.. Enumerable.Range(0, points).Select(value)];

    /// <summary>Bici: potenza a blocchi con valori mancanti, un picco, una pausa; FC con un valore oltre la FC massima; quota con un salto.</summary>
    private static StoredActivity Ride()
    {
        const int n = 2400;
        var a = Activity("ride", n, new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), i => i + (i > 1500 ? 60 : 0));
        a.PowerWatts = Column(n, i => i % 97 == 5 ? null : i is >= 1000 and <= 1002 ? 2800 : i % 600 < 300 ? 150 + i * 7 % 90 : 260 + i * 11 % 70);
        a.HeartRate = Column(n, i => i % 211 == 7 ? null : i == 2000 ? 200 : 110 + i * 13 % 70);
        a.AltitudeMeters = Column(n, i => 200 + i % 100 * 0.5 + (i >= 1200 ? 400 : 0));
        return a;
    }

    /// <summary>Corsa: velocita' e posizione con un salto di posizione; FC.</summary>
    private static StoredActivity Run()
    {
        const int n = 3000;
        var a = Activity("run", n, new DateTimeOffset(2026, 3, 2, 7, 30, 0, TimeSpan.Zero), i => i);
        a.SpeedMps = Column(n, i => 3.0 + i * 17 % 40 * 0.025);
        a.Latitude = Column(n, i => 45 + i * 3.2e-5 + (i >= 1500 ? 0.01 : 0));
        a.Longitude = Column(n, _ => 9.0);
        a.HeartRate = Column(n, i => 140 + i % 30);
        a.AltitudeMeters = Column(n, i => 150 + i % 50 * 0.2);
        return a;
    }

    /// <summary>Nuoto: velocita' con pause di riposo (velocita' nulla), senza posizione.</summary>
    private static StoredActivity Swim()
    {
        const int n = 2400;
        var a = Activity("swim", n, new DateTimeOffset(2026, 3, 3, 18, 0, 0, TimeSpan.Zero), i => i);
        a.SpeedMps = Column(n, i => i % 120 < 100 ? 1.05 + i % 7 * 0.01 : 0.0);
        a.DistanceMeters = 2100;
        a.MovingSeconds = 2000;
        return a;
    }

    /// <summary>Sport non coperto dal carico primario: solo FC.</summary>
    private static StoredActivity Other()
    {
        const int n = 1800;
        var a = Activity("other", n, new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero), i => i);
        a.HeartRate = Column(n, i => 120 + i % 25);
        return a;
    }

    // ------------------------------------------------------------------ scrittura canonica

    /// <summary>
    /// Testo canonico di un oggetto: proprieta' pubbliche in ordine alfabetico, collezioni in ordine, numeri a 9 cifre significative, testo JSON
    /// normalizzato allo stesso modo. Cosi' l'hash non dipende da dettagli di formato.
    /// </summary>
    private static class Canonical
    {
        public static void Write(StringBuilder sb, object? value)
        {
            switch (value)
            {
                case null:
                    sb.Append("null");
                    break;
                case double d:
                    sb.Append(Number(d));
                    break;
                case float f:
                    sb.Append(Number(f));
                    break;
                case string s:
                    WriteString(sb, s);
                    break;
                case bool or int or long or short or byte or uint or ulong:
                    sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
                case Enum e:
                    sb.Append(e.ToString());
                    break;
                case Guid g:
                    sb.Append(g.ToString("D"));
                    break;
                case DateOnly day:
                    sb.Append(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    break;
                case DateTimeOffset at:
                    sb.Append(at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                    break;
                case IEnumerable items:
                    sb.Append('[');
                    foreach (var item in items)
                    {
                        Write(sb, item);
                        sb.Append(',');
                    }

                    sb.Append(']');
                    break;
                default:
                    sb.Append(value.GetType().Name).Append('{');
                    foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                 .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        sb.Append(property.Name).Append('=');
                        Write(sb, property.GetValue(value));
                        sb.Append(';');
                    }

                    sb.Append('}');
                    break;
            }
        }

        private static void WriteString(StringBuilder sb, string text)
        {
            if (text.Length > 0 && text[0] is '{' or '[')
            {
                try
                {
                    using var document = JsonDocument.Parse(text);
                    WriteJson(sb, document.RootElement);
                    return;
                }
                catch (JsonException)
                {
                    // Non e' JSON: testo normale.
                }
            }

            sb.Append('"').Append(text).Append('"');
        }

        private static void WriteJson(StringBuilder sb, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    foreach (var property in element.EnumerateObject())
                    {
                        sb.Append(property.Name).Append(':');
                        WriteJson(sb, property.Value);
                        sb.Append(',');
                    }

                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    foreach (var item in element.EnumerateArray())
                    {
                        WriteJson(sb, item);
                        sb.Append(',');
                    }

                    sb.Append(']');
                    break;
                case JsonValueKind.Number:
                    sb.Append(Number(element.GetDouble()));
                    break;
                default:
                    sb.Append(element.GetRawText());
                    break;
            }
        }

        private static string Number(double value) =>
            double.IsNaN(value) || double.IsInfinity(value) ? value.ToString(CultureInfo.InvariantCulture)
            : value == 0 ? "0"
            : value.ToString("G9", CultureInfo.InvariantCulture);
    }
}
