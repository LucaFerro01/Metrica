using System.Globalization;
using System.Text.Json;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// Limiti fisiologici e di formato accettati per i valori del profilo (REQ-007). Sono intervalli PLAUSIBILI e documentati, non valori
/// clinici: servono a respingere gli errori di battitura e di unita' (una FTP negativa, un peso in grammi), non a giudicare l'atleta.
/// Gli estremi sono inclusi. I tipi numerici sono salvati nell'unita' indicata (vedi <see cref="ProfileKinds"/>).
/// </summary>
public static class ProfileLimits
{
    /// <summary>FC massima, bpm: sotto 100 non e' una FC massima di un adulto che si allena; sopra 250 e' oltre ogni misura registrata.</summary>
    public const double HeartRateMaxMin = 100, HeartRateMaxMax = 250;

    /// <summary>FC a riposo, bpm: da 25 (atleti di resistenza molto allenati) a 120 (oltre e' tachicardia a riposo, non un valore di base).</summary>
    public const double HeartRateRestMin = 25, HeartRateRestMax = 120;

    /// <summary>FTP, watt: da 20 (utente in riabilitazione) a 2500, lo stesso massimo di potenza che le formule accettano come valida.</summary>
    public const double FtpMin = 20, FtpMax = 2500;

    /// <summary>Velocita' di soglia in corsa, m/s: da 1,0 (16:40 al km) a 8,0 (2:05 al km, oltre ogni soglia sostenibile).</summary>
    public const double RunThresholdSpeedMin = 1.0, RunThresholdSpeedMax = 8.0;

    /// <summary>CSS in nuoto, m/s: da 0,3 (5:33 ogni 100 m) a 2,5 (0:40 ogni 100 m, oltre ogni nuotatore).</summary>
    public const double CssMin = 0.3, CssMax = 2.5;

    /// <summary>Peso, kg.</summary>
    public const double WeightMin = 20, WeightMax = 400;

    /// <summary>Altezza, cm.</summary>
    public const double HeightMin = 80, HeightMax = 260;

    /// <summary>Eta' massima plausibile in anni: una data di nascita piu' vecchia di cosi' si considera un errore.</summary>
    public const int MaxAgeYears = 120;

    /// <summary>Prima data accettata per <c>validFrom</c> (prima dell'inizio dei dati digitali non esistono attivita').</summary>
    public static readonly DateOnly MinValidFrom = new(1970, 1, 1);

    /// <summary>Giorni nel futuro oltre i quali <c>validFrom</c> e' rifiutato: un anno (e un giorno) per pianificare un nuovo test, non oltre.</summary>
    public const int MaxValidFromFutureDays = 366;

    /// <summary>Limiti delle zone di FC, bpm (i limiti sostitutivi stanno nello stesso intervallo, con 240 come massimo delle formule + margine).</summary>
    public const double ZoneHeartRateMin = 30, ZoneHeartRateMax = 250;

    /// <summary>Limiti delle zone di potenza, watt.</summary>
    public const double ZonePowerMin = 1, ZonePowerMax = 2500;

    /// <summary>Limiti delle zone di ritmo in corsa, secondi al km: dalla velocita' massima che le formule accettano (12,5 m/s) a 30 minuti al km.</summary>
    public static readonly double ZoneRunPaceMin = 1000 / AnomalyRules.RunSpeedMax;

    /// <summary>Limite massimo dei ritmi di corsa, secondi al km.</summary>
    public const double ZoneRunPaceMax = 1800;

    /// <summary>Limiti delle zone di ritmo in nuoto, secondi ogni 100 m: dalla velocita' massima che le formule accettano (3 m/s) a 10 minuti.</summary>
    public static readonly double ZoneSwimPaceMin = 100 / AnomalyRules.SwimSpeedMax;

    /// <summary>Limite massimo dei ritmi di nuoto, secondi ogni 100 m.</summary>
    public const double ZoneSwimPaceMax = 600;

    /// <summary>
    /// Numero massimo di valori per (utente, tipo): lo storico serve a datare le soglie, non a registrare ogni giorno; un tetto di mille e'
    /// oltre ogni uso reale (quasi tre anni di un valore al giorno) e tiene limitato il costo di ogni verifica, calcolo e lettura del profilo.
    /// Raggiunto il tetto un valore con una data nuova e' rifiutato (409); uno con una data gia' presente si puo' sempre correggere.
    /// </summary>
    public const int MaxValuesPerKind = 1000;

    /// <summary>Tipi del profilo nell'ordine con cui si elencano.</summary>
    public static readonly IReadOnlyList<string> KindOrder =
    [
        ProfileKinds.HeartRateMax,
        ProfileKinds.HeartRateRest,
        ProfileKinds.Ftp,
        ProfileKinds.RunThresholdPace,
        ProfileKinds.Css,
        ProfileKinds.Weight,
        ProfileKinds.Height,
        ProfileKinds.BirthDate,
        ProfileKinds.Sex,
    ];

    /// <summary>Unita' del valore numerico di un tipo, o <c>null</c> per i tipi di testo.</summary>
    public static string? UnitOf(string kind) => kind switch
    {
        ProfileKinds.HeartRateMax or ProfileKinds.HeartRateRest => "bpm",
        ProfileKinds.Ftp => "W",
        ProfileKinds.RunThresholdPace or ProfileKinds.Css => "m/s",
        ProfileKinds.Weight => "kg",
        ProfileKinds.Height => "cm",
        _ => null,
    };

    /// <summary><c>true</c> per i tipi con valore numerico (colonna <c>value_number</c>).</summary>
    public static bool IsNumeric(string kind) => UnitOf(kind) is not null;

    /// <summary>Intervallo ammesso per un tipo numerico (estremi inclusi); <c>null</c> se il tipo non e' numerico.</summary>
    public static (double Min, double Max)? RangeOf(string kind) => kind switch
    {
        ProfileKinds.HeartRateMax => (HeartRateMaxMin, HeartRateMaxMax),
        ProfileKinds.HeartRateRest => (HeartRateRestMin, HeartRateRestMax),
        ProfileKinds.Ftp => (FtpMin, FtpMax),
        ProfileKinds.RunThresholdPace => (RunThresholdSpeedMin, RunThresholdSpeedMax),
        ProfileKinds.Css => (CssMin, CssMax),
        ProfileKinds.Weight => (WeightMin, WeightMax),
        ProfileKinds.Height => (HeightMin, HeightMax),
        _ => null,
    };

    /// <summary><c>true</c> se il valore numerico e' finito e nell'intervallo del tipo.</summary>
    public static bool IsPlausible(string kind, double value) =>
        RangeOf(kind) is { } range && double.IsFinite(value) && value >= range.Min && value <= range.Max;

    /// <summary>
    /// Convalida un valore ricevuto e ne estrae la colonna giusta; gli errori vanno in <paramref name="errors"/> sul campo <c>value</c> con un
    /// codice (mai il valore). <paramref name="kind"/> deve gia' essere un tipo noto.
    /// </summary>
    internal static bool TryParseValue(string kind, JsonElement? value, DateOnly today, FieldErrors errors, out double? number, out string? text)
    {
        (number, text) = (null, null);
        if (value is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add("value", ApiErrorCodes.Required);
            return false;
        }

        if (IsNumeric(kind))
        {
            if (element.ValueKind != JsonValueKind.Number)
            {
                errors.Add("value", ApiErrorCodes.InvalidType);
                return false;
            }

            if (!element.TryGetDouble(out var parsed) || !double.IsFinite(parsed))
            {
                errors.Add("value", ApiErrorCodes.NotFinite);
                return false;
            }

            if (!IsPlausible(kind, parsed))
            {
                errors.Add("value", ApiErrorCodes.OutOfRange);
                return false;
            }

            number = parsed;
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add("value", ApiErrorCodes.InvalidType);
            return false;
        }

        var raw = element.GetString()!;
        if (kind == ProfileKinds.Sex)
        {
            if (raw is not ("male" or "female"))
            {
                errors.Add("value", ApiErrorCodes.UnknownValue);
                return false;
            }

            text = raw;
            return true;
        }

        // birth_date: solo yyyy-MM-dd, non futura e non piu' vecchia di MaxAgeYears.
        if (!TryParseDate(raw, out var birth))
        {
            errors.Add("value", ApiErrorCodes.InvalidFormat);
            return false;
        }

        if (birth > today || birth < today.AddYears(-MaxAgeYears))
        {
            errors.Add("value", ApiErrorCodes.OutOfRange);
            return false;
        }

        text = birth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Convalida <c>validFrom</c>: stringa <c>yyyy-MM-dd</c> tra <see cref="MinValidFrom"/> e oggi piu' <see cref="MaxValidFromFutureDays"/> giorni.</summary>
    internal static bool TryParseValidFrom(JsonElement? value, DateOnly today, FieldErrors errors, out DateOnly validFrom)
    {
        validFrom = default;
        if (value is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add("validFrom", ApiErrorCodes.Required);
            return false;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors.Add("validFrom", ApiErrorCodes.InvalidType);
            return false;
        }

        if (!TryParseDate(element.GetString()!, out validFrom))
        {
            errors.Add("validFrom", ApiErrorCodes.InvalidFormat);
            return false;
        }

        if (validFrom < MinValidFrom || validFrom > today.AddDays(MaxValidFromFutureDays))
        {
            errors.Add("validFrom", ApiErrorCodes.OutOfRange);
            return false;
        }

        return true;
    }

    /// <summary>Data ISO <c>yyyy-MM-dd</c> con cifre fisse e giorno esistente (niente ora, niente fuso, niente forme brevi).</summary>
    internal static bool TryParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>
    /// Coerenza tra FC a riposo e FC massima: a ogni data in cui cambia uno dei due (e quindi in tutta la storia, perche' tra due date il
    /// valore in vigore non cambia) il riposo deve essere inferiore al massimo. In vigore = l'ultimo con <c>validFrom</c> non successivo,
    /// prima del primo il primo (DEC-015). Se manca uno dei due tipi non c'e' nulla da confrontare.
    /// </summary>
    internal static bool IsHeartRateConsistent(IReadOnlyCollection<(DateOnly ValidFrom, double Value)> max, IReadOnlyCollection<(DateOnly ValidFrom, double Value)> rest)
    {
        if (max.Count == 0 || rest.Count == 0)
        {
            return true;
        }

        // Un solo passaggio sulle due serie ordinate (costo lineare dopo l'ordinamento, anche al tetto di valori per tipo): a ogni data in cui
        // cambia uno dei due si avanza nelle serie e si confronta il valore in vigore. Prima del primo valore vale il primo (DEC-015).
        var maxSorted = max.OrderBy(v => v.ValidFrom).ToArray();
        var restSorted = rest.OrderBy(v => v.ValidFrom).ToArray();
        int i = 0, j = 0;
        var maxInForce = maxSorted[0].Value;
        var restInForce = restSorted[0].Value;
        while (i < maxSorted.Length || j < restSorted.Length)
        {
            var date = i < maxSorted.Length && (j >= restSorted.Length || maxSorted[i].ValidFrom <= restSorted[j].ValidFrom)
                ? maxSorted[i].ValidFrom
                : restSorted[j].ValidFrom;
            while (i < maxSorted.Length && maxSorted[i].ValidFrom <= date)
            {
                maxInForce = maxSorted[i++].Value;
            }

            while (j < restSorted.Length && restSorted[j].ValidFrom <= date)
            {
                restInForce = restSorted[j++].Value;
            }

            if (restInForce >= maxInForce)
            {
                return false;
            }
        }

        return true;
    }
}
