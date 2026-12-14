namespace Metrica.Analytics;

/// <summary>
/// Codici dei metodi salvati nelle colonne <c>varchar(16)</c> di <c>activity_metrics</c> (<c>tss_method</c>, <c>vo2max_method</c>,
/// <c>energy_method</c>). Le formule nominano i metodi con identificatori piu' lunghi (ad esempio <c>hr-banister-trimp-female</c>): qui
/// si traducono in codici brevi stabili e si puo' risalire al metodo della formula. Un metodo nuovo o rinominato senza codice non
/// deve far fallire il calcolo (rollback dell'attivita' e DLQ): se e' piu' lungo del limite usa un codice di ripiego deterministico
/// (vedi <see cref="Encode"/>); un test guidato da reflection sulle costanti <c>Method*</c> della libreria segnala la mappatura mancante.
/// </summary>
public static class MethodCodes
{
    /// <summary>Lunghezza massima delle colonne dei metodi.</summary>
    public const int MaxLength = 16;

    // Metodo della formula -> codice salvato. I codici sono unici tra le tre colonne.
    private static readonly Dictionary<string, string> ToCode = new(StringComparer.Ordinal)
    {
        // Carico (tss_method)
        ["power-np-coggan"] = "power-np-coggan",
        ["pace-run-rtss"] = "pace-run-rtss",
        ["pace-swim-stss"] = "pace-swim-stss",
        ["hr-banister-trimp"] = "hr-trimp",
        ["hr-banister-trimp-male"] = "hr-trimp-male",
        ["hr-banister-trimp-female"] = "hr-trimp-female",

        // VO2max (vo2max_method)
        ["vo2max-acsm-run-hrr"] = "acsm-run-hrr",
        ["vo2max-acsm-cycling-5min"] = "acsm-ride-5min",

        // Energia (energy_method)
        ["energy-power-eff24"] = "power-eff24",
        ["energy-pace-1kcal-kg-km"] = "pace-1kcal-kg-km",
        ["energy-hr-keytel-male"] = "hr-keytel-male",
        ["energy-hr-keytel-female"] = "hr-keytel-female",
    };

    private static readonly Dictionary<string, string> ToFormulaMethod =
        ToCode.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);

    /// <summary>
    /// Codice breve del metodo della formula: quello mappato; un metodo non mappato di al piu' <see cref="MaxLength"/> caratteri resta
    /// com'e'; uno piu' lungo ripiega, senza eccezioni, su un codice di esattamente 16 caratteri: i primi 9 del metodo, <c>~</c> e 6
    /// cifre esadecimali dello SHA-256 del metodo (unico entro il limite, deterministico; non reversibile con <see cref="Decode"/>).
    /// </summary>
    public static string Encode(string formulaMethod)
    {
        if (ToCode.TryGetValue(formulaMethod, out var code))
        {
            return code;
        }

        return formulaMethod.Length <= MaxLength ? formulaMethod : Fallback(formulaMethod);
    }

    /// <summary>Vero se il metodo ha un codice esplicito nella mappa (quindi risalibile con <see cref="Decode"/>).</summary>
    public static bool IsMapped(string formulaMethod) => ToCode.ContainsKey(formulaMethod);

    private static string Fallback(string formulaMethod)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(formulaMethod)));
        return string.Concat(formulaMethod.AsSpan(0, 9), "~", hash.AsSpan(0, 6).ToString().ToLowerInvariant());
    }

    /// <summary>Metodo della formula di un codice salvato (il codice stesso se non e' tradotto).</summary>
    public static string Decode(string code) => ToFormulaMethod.TryGetValue(code, out var method) ? method : code;
}
