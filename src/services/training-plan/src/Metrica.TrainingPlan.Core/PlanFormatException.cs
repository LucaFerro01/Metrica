namespace Metrica.TrainingPlan.Core;

/// <summary>Il JSON di un piano periodizzato non e' leggibile (sintassi, enum sconosciuti, tipi errati, date non valide) o il piano non e' serializzabile.</summary>
public sealed class PlanFormatException : Exception
{
    public PlanFormatException(string message)
        : base(message)
    {
    }

    public PlanFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
