namespace Metrica.TrainingPlan.Core;

/// <summary>Il JSON di un documento di allenamento non e' leggibile (sintassi, discriminatore o enum sconosciuti, tipi errati) o il documento non e' serializzabile.</summary>
public sealed class WorkoutDocumentFormatException : Exception
{
    public WorkoutDocumentFormatException(string message)
        : base(message)
    {
    }

    public WorkoutDocumentFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
