namespace Metrica.Gateway;

/// <summary>Cartella dei file della mappa (sezione <c>Gateway:Maps</c>, DEC-007). Il bind rifiuta le chiavi sconosciute.</summary>
public sealed class MapsOptions
{
    public const string SectionName = "Maps";

    /// <summary>
    /// Percorso assoluto della cartella (chiave <c>Gateway:Maps:Directory</c>). Se manca, in Development vale
    /// <c>&lt;LocalApplicationData&gt;/Metrica/maps</c> e negli altri ambienti la rotta risponde 404. Una cartella che non esiste non
    /// ferma l'avvio: la rotta risponde 404 finche' non compare.
    /// </summary>
    public string? Directory { get; set; }

    public bool IsValid() => string.IsNullOrEmpty(Directory) || Path.IsPathFullyQualified(Directory);

    /// <summary>La cartella da cui servire i file, oppure <c>null</c> se non ce n'e' una.</summary>
    public string? EffectiveDirectory(bool development)
    {
        if (!string.IsNullOrEmpty(Directory))
        {
            return Directory;
        }

        if (!development)
        {
            return null;
        }

        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);

        // Senza profilo utente il percorso sarebbe vuoto, cioe' relativo alla cartella di lavoro: in quel caso nessuna cartella.
        return Path.IsPathFullyQualified(data) ? Path.Combine(data, "Metrica", "maps") : null;
    }

    public static string ValidationMessage =>
        $"'{GatewayOptions.SectionName}:{SectionName}:{nameof(Directory)}' deve essere un percorso assoluto.";
}
