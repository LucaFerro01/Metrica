namespace Metrica.TrainingPlan.Core;

/// <summary>Durate consentite e default di una fase.</summary>
/// <param name="MinWeeks">Durata minima consentita, in settimane.</param>
/// <param name="MaxWeeks">Durata massima consentita, in settimane (mai oltre 6: limite del mesociclo).</param>
/// <param name="DefaultWeeks">Durata di default, in settimane.</param>
/// <param name="LoadFraction">Carico di default come frazione di quello della fase precedente (1,0 = invariato); per la prima fase del piano e' la frazione del carico di riferimento.</param>
public sealed record PhaseDefault(int MinWeeks, int MaxWeeks, int DefaultWeeks, double LoadFraction);

/// <summary>
/// Catalogo dei default delle fasi (REQ-014). FONTE: convenzione di questo progetto (REQ-014, REQ-016, DEC-014), non soglia di sicurezza ne' regola
/// validata: nessun valore deriva da una fonte numerica verificata nei documenti del repository. Solo il taper (14 giorni, riduzione 50%) richiama le
/// meta-analisi sul tapering citate in REQ-016 (vedi <see cref="TaperDefaults"/>). L'atleta puo' modificare durate e carichi entro le durate consentite.
/// </summary>
public static class PhaseDefaults
{
    /// <summary>Default e durate consentite della fase. Valori di convenzione: base 2-6 (4), sviluppo 2-6 (4), picco 1-3 (2), taper 1-3 (2 = 14 giorni), gara 1 (1), recupero 1-2 (1).</summary>
    public static PhaseDefault For(PhaseKind phase) => phase switch
    {
        PhaseKind.Base => new PhaseDefault(2, 6, 4, 1.00),
        PhaseKind.Build => new PhaseDefault(2, 6, 4, 1.10),
        PhaseKind.Peak => new PhaseDefault(1, 3, 2, 0.95),
        PhaseKind.Taper => new PhaseDefault(1, 3, 2, 1 - TaperDefaults.ReductionPercent / 100),
        PhaseKind.Race => new PhaseDefault(1, 1, 1, 0.50),
        PhaseKind.Recovery => new PhaseDefault(1, 2, 1, 0.50),
        _ => new PhaseDefault(1, 1, 1, 1.00),
    };
}
