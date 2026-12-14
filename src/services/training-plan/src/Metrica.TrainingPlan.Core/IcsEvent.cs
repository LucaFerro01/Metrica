namespace Metrica.TrainingPlan.Core;

/// <summary>
/// Un allenamento da esportare come evento di giorno intero (REQ-032). I testi (<paramref name="Title"/>, <paramref name="Notes"/>)
/// sono input dell'utente e vengono sanificati da <see cref="IcsWriter"/>; <paramref name="Id"/> serve solo a derivare l'UID e non compare nel file.
/// </summary>
public sealed record IcsEvent(
    string Id,
    DateOnly Date,
    string Title,
    WorkoutSport? Sport = null,
    double? DurationSeconds = null,
    double? DistanceMeters = null,
    double? PlannedTss = null,
    string? Notes = null);
