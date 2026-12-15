using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>Esito di una scrittura su un template esistente.</summary>
internal enum WriteStatus
{
    Done,
    NotFound,
    Conflict,
}

/// <summary>
/// Accesso ai template (REQ-001, REQ-039, REQ-042, REQ-043). Ogni query passa da <see cref="UserScope.ForUser"/>: un template di un altro utente
/// e' indistinguibile da uno inesistente. La concorrenza e' ottimistica: la versione attesa (<c>If-Match</c>) diventa il valore ORIGINALE del
/// token di concorrenza, e il <see cref="TrainingPlanDbContext"/> la incrementa (mai a mano qui). Nessun dato del template nei log.
/// </summary>
internal sealed class TemplateService(TrainingPlanDbContext db, TimeProvider clock)
{
    /// <summary>Template per utente (REQ-042).</summary>
    public const int MaxTemplatesPerUser = 500;

    /// <summary>Ora corrente al microsecondo (la precisione di <c>timestamptz</c>): la risposta di scrittura coincide con la lettura successiva.</summary>
    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % 10));
    }

    public async Task<IReadOnlyList<WorkoutTemplate>> ListAsync(Guid userId, string? sport, CancellationToken ct)
    {
        var query = db.WorkoutTemplates.AsNoTracking().ForUser(userId);
        if (sport is not null)
        {
            query = query.Where(t => t.Sport == sport);
        }

        return await query.OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.Id).ToListAsync(ct);
    }

    public Task<WorkoutTemplate?> FindAsync(Guid userId, Guid id, CancellationToken ct) =>
        db.WorkoutTemplates.AsNoTracking().ForUser(userId).SingleOrDefaultAsync(t => t.Id == id, ct);

    /// <summary>Crea il template; <c>null</c> se l'utente ha gia' il massimo. Conteggio e inserimento sotto un blocco per utente: due creazioni insieme non superano il tetto.</summary>
    public async Task<WorkoutTemplate?> CreateAsync(Guid userId, ParsedTemplate parsed, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var lockKey = "training_plan:templates:" + userId.ToString("N");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

        if (await db.WorkoutTemplates.ForUser(userId).CountAsync(ct) >= MaxTemplatesPerUser)
        {
            return null;
        }

        var now = Now();
        var template = new WorkoutTemplate
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = parsed.Name,
            Sport = parsed.Sport,
            Description = parsed.Description,
            Document = parsed.DocumentJson,
            SchemaVersion = parsed.Document.SchemaVersion,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.WorkoutTemplates.Add(template);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return template;
    }

    /// <summary>Sostituzione completa se la versione corrente e' quella attesa; altrimenti <see cref="WriteStatus.Conflict"/> (anche per una modifica concorrente persa nella corsa).</summary>
    public async Task<(WriteStatus Status, WorkoutTemplate? Template)> ReplaceAsync(Guid userId, Guid id, int expectedVersion, ParsedTemplate parsed, CancellationToken ct)
    {
        var template = await db.WorkoutTemplates.ForUser(userId).SingleOrDefaultAsync(t => t.Id == id, ct);
        if (template is null)
        {
            return (WriteStatus.NotFound, null);
        }

        if (template.Version != expectedVersion)
        {
            return (WriteStatus.Conflict, null);
        }

        template.Name = parsed.Name;
        template.Sport = parsed.Sport;
        template.Description = parsed.Description;
        template.Document = parsed.DocumentJson;
        template.SchemaVersion = parsed.Document.SchemaVersion;
        template.UpdatedAt = Now();
        var entry = db.Entry(template);
        entry.Property(t => t.Version).OriginalValue = expectedVersion;   // l'UPDATE confronta la versione attesa dal client
        entry.Property(t => t.UpdatedAt).IsModified = true;               // anche con contenuto identico la versione sale

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (WriteStatus.Conflict, null);
        }

        return (WriteStatus.Done, template);
    }

    public async Task<WriteStatus> DeleteAsync(Guid userId, Guid id, int expectedVersion, CancellationToken ct)
    {
        var template = await db.WorkoutTemplates.ForUser(userId).SingleOrDefaultAsync(t => t.Id == id, ct);
        if (template is null)
        {
            return WriteStatus.NotFound;
        }

        if (template.Version != expectedVersion)
        {
            return WriteStatus.Conflict;
        }

        db.Entry(template).Property(t => t.Version).OriginalValue = expectedVersion;
        db.WorkoutTemplates.Remove(template);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Modificato o cancellato da un'altra richiesta nel frattempo: se la riga non c'e' piu' e' come un template inesistente.
            db.ChangeTracker.Clear();
            return await db.WorkoutTemplates.AsNoTracking().ForUser(userId).AnyAsync(t => t.Id == id, ct)
                ? WriteStatus.Conflict
                : WriteStatus.NotFound;
        }

        return WriteStatus.Done;
    }

    /// <summary>
    /// Legge il documento salvato con il lettore STRETTO del Core. <c>null</c> se non e' leggibile o se non coincide con le colonne
    /// (sport, versione dello schema): il chiamante risponde 500 senza dati.
    /// </summary>
    public static WorkoutDocument? ReadDocument(WorkoutTemplate template) => ReadDocument(template.Document, template.SchemaVersion, template.Sport);

    /// <summary>Come <see cref="ReadDocument(WorkoutTemplate)"/> per un documento con le sue colonne (anche le voci del calendario, che sono copie).</summary>
    public static WorkoutDocument? ReadDocument(string json, int schemaVersion, string sport)
    {
        try
        {
            var document = WorkoutDocumentJson.Deserialize(json);
            return document.SchemaVersion == schemaVersion && TemplateRequestParser.Name(document.Sport) == sport ? document : null;
        }
        catch (Exception ex) when (ex is WorkoutDocumentFormatException or FormatException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }
}
