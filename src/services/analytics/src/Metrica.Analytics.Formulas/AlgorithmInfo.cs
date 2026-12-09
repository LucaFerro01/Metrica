namespace Metrica.Analytics.Formulas;

/// <summary>
/// Versione dell'algoritmo delle formule (REQ-019). E' un intero che parte da 1 e va incrementato a ogni modifica che puo'
/// cambiare un risultato (formula, soglia di un'anomalia, tabella di zone): il servizio la salva con ogni risultato e
/// un aumento permette di rieseguire il calcolo di tutte le attivita'.
/// </summary>
public static class AlgorithmInfo
{
    public const int Version = 1;
}
