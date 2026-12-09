using System.Globalization;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Tipi dei valori del profilo (colonna <c>kind</c> di <c>profile_values</c>) e unita' in cui sono salvati.</summary>
public static class ProfileKinds
{
    /// <summary>FC massima in bpm (<c>value_number</c>).</summary>
    public const string HeartRateMax = "hr_max";

    /// <summary>FC a riposo in bpm (<c>value_number</c>).</summary>
    public const string HeartRateRest = "hr_rest";

    /// <summary>FTP in watt (<c>value_number</c>).</summary>
    public const string Ftp = "ftp";

    /// <summary>Soglia di ritmo in corsa come VELOCITA' in m/s (<c>value_number</c>).</summary>
    public const string RunThresholdPace = "run_threshold_pace";

    /// <summary>CSS in nuoto come VELOCITA' in m/s (<c>value_number</c>).</summary>
    public const string Css = "css";

    /// <summary>Peso in kg (<c>value_number</c>).</summary>
    public const string Weight = "weight";

    /// <summary>Altezza in cm (<c>value_number</c>).</summary>
    public const string Height = "height";

    /// <summary>Data di nascita ISO <c>yyyy-MM-dd</c> (<c>value_text</c>).</summary>
    public const string BirthDate = "birth_date";

    /// <summary><c>male</c> o <c>female</c> (<c>value_text</c>).</summary>
    public const string Sex = "sex";
}

/// <summary>Metriche delle zone (colonna <c>metric</c> di <c>zone_overrides</c> e chiavi di <c>zone_seconds</c>).</summary>
public static class ZoneMetrics
{
    public const string HeartRate = "hr";

    public const string Power = "power";

    public const string RunPace = "run_pace";

    public const string SwimPace = "swim_pace";
}

/// <summary>
/// I valori del profilo in vigore a una data (DEC-015). Per ogni tipo vale l'ultimo valore con <c>valid_from</c> non successivo alla
/// data; prima del primo valore di quel tipo vale il primo (anche all'indietro); un tipo senza valori e' assente. Contiene dati sulla
/// salute: mai nei log.
/// </summary>
public sealed class ProfileInForce
{
    private readonly Dictionary<string, ProfileValue> _byKind;

    private ProfileInForce(Dictionary<string, ProfileValue> byKind) => _byKind = byKind;

    /// <summary>Sceglie, per ogni tipo, il valore in vigore alla data (non legge il database: i valori arrivano gia' letti).</summary>
    public static ProfileInForce Resolve(IEnumerable<ProfileValue> values, DateOnly date)
    {
        var chosen = new Dictionary<string, ProfileValue>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            chosen[value.Kind] = chosen.TryGetValue(value.Kind, out var current) && Better(current, value, date) ? current : value;
        }

        return new ProfileInForce(chosen);
    }

    /// <summary>Valore numerico del tipo, o <c>null</c> se il tipo e' assente o senza numero.</summary>
    public double? Number(string kind) => _byKind.TryGetValue(kind, out var value) ? value.ValueNumber : null;

    /// <summary>Valore testuale del tipo, o <c>null</c>.</summary>
    public string? Text(string kind) => _byKind.TryGetValue(kind, out var value) ? value.ValueText : null;

    /// <summary>Sesso del profilo (<c>male</c>/<c>female</c>), o <c>null</c> se assente o non riconosciuto.</summary>
    public FormulaSex? Sex => Text(ProfileKinds.Sex) switch
    {
        "male" => FormulaSex.Male,
        "female" => FormulaSex.Female,
        _ => null,
    };

    /// <summary>Eta' in anni compiuti alla data, dalla data di nascita in vigore; <c>null</c> se manca o non e' una data ISO.</summary>
    public double? AgeYearsAt(DateOnly date)
    {
        if (Text(ProfileKinds.BirthDate) is not { } text
            || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth))
        {
            return null;
        }

        var years = date.Year - birth.Year;
        if (date < birth.AddYears(years))
        {
            years--;
        }

        return years;
    }

    /// <summary>
    /// <c>true</c> se <paramref name="current"/> e' preferibile a <paramref name="candidate"/>: tra i valori non successivi alla data
    /// vince il piu' recente; se nessuno dei due lo e', vince il piu' vecchio (il primo del tipo); un valore gia' in vigore batte uno futuro.
    /// </summary>
    private static bool Better(ProfileValue current, ProfileValue candidate, DateOnly date)
    {
        var currentValid = current.ValidFrom <= date;
        var candidateValid = candidate.ValidFrom <= date;
        if (currentValid != candidateValid)
        {
            return currentValid;
        }

        return currentValid ? current.ValidFrom >= candidate.ValidFrom : current.ValidFrom <= candidate.ValidFrom;
    }
}
