using Metrica.TrainingPlan.Core;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan;

/// <summary>Esito di <c>apply</c>.</summary>
internal enum PlanApplyStatus
{
    Done,
    NotFound,
    Conflict,
    ValidationFailed,
    LimitExceeded,
    StoredDocumentInvalid,
}

/// <summary>Esito di <c>apply</c>: con <see cref="PlanApplyStatus.Done"/> il conteggio e il piano aggiornato, con <see cref="PlanApplyStatus.ValidationFailed"/> gli errori per campo.</summary>
internal sealed record PlanApplyOutcome(
    PlanApplyStatus Status,
    IReadOnlyList<FieldError>? Errors = null,
    ReapplyResult? Reapply = null,
    int Added = 0,
    DateOnly StartDate = default,
    int Version = 0)
{
    public static PlanApplyOutcome Of(PlanApplyStatus status) => new(status);
}

/// <summary>
/// Accesso ai piani periodizzati (REQ-012..REQ-021, REQ-039, REQ-042, REQ-043). Ogni query passa da <see cref="UserScope.ForUser"/>: un piano di un altro
/// utente e' indistinguibile da uno inesistente. Come per template e voci, la versione attesa (<c>If-Match</c>) diventa il valore ORIGINALE del token di
/// concorrenza e il <see cref="TrainingPlanDbContext"/> la incrementa. Nessun dato del piano nei log.
/// </summary>
/// <remarks>
/// <para><b>Colonne derivate.</b> <c>goal_name</c>, <c>goal_date</c> e <c>start_date</c> si ricavano dal documento a OGNI scrittura (creazione, sostituzione,
/// <c>apply</c>): il documento e le colonne non possono divergere.</para>
/// <para><b>apply.</b> Una transazione: blocco per utente (quello del calendario), lettura del piano, controllo della versione, validazione, risoluzione dei
/// template, calcolo con <see cref="PlanExpansion"/>, scrittura di voci e piano (con la versione del piano incrementata) e punto di estensione del
/// <see cref="CalendarService"/>. Tutto o niente.</para>
/// </remarks>
internal sealed class PlanService(TrainingPlanDbContext db, CalendarService calendar, TimeProvider clock)
{
    /// <summary>Piani per utente (REQ-042).</summary>
    public const int MaxPlansPerUser = 50;

    /// <summary>Ora corrente al microsecondo (la precisione di <c>timestamptz</c>): la risposta di scrittura coincide con la lettura successiva.</summary>
    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % 10));
    }

    public DateOnly Today() => calendar.Today();

    public async Task<IReadOnlyList<Plan>> ListAsync(Guid userId, CancellationToken ct) =>
        await db.Plans.AsNoTracking().ForUser(userId).OrderByDescending(p => p.UpdatedAt).ThenBy(p => p.Id).ToListAsync(ct);

    public Task<Plan?> FindAsync(Guid userId, Guid id, CancellationToken ct) =>
        db.Plans.AsNoTracking().ForUser(userId).SingleOrDefaultAsync(p => p.Id == id, ct);

    /// <summary>Crea il piano; <c>null</c> se l'utente ne ha gia' il massimo. Conteggio e inserimento sotto un blocco per utente: due creazioni insieme non superano il tetto.</summary>
    public async Task<Plan?> CreateAsync(Guid userId, ParsedPlan parsed, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var lockKey = "training_plan:plans:" + userId.ToString("N");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

        if (await db.Plans.ForUser(userId).CountAsync(ct) >= MaxPlansPerUser)
        {
            return null;
        }

        var now = Now();
        var plan = new Plan
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        Fill(plan, parsed);
        db.Plans.Add(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return plan;
    }

    /// <summary>Sostituzione completa se la versione corrente e' quella attesa; altrimenti <see cref="WriteStatus.Conflict"/> (anche per una modifica concorrente persa nella corsa).</summary>
    public async Task<(WriteStatus Status, Plan? Plan)> ReplaceAsync(Guid userId, Guid id, int expectedVersion, ParsedPlan parsed, CancellationToken ct)
    {
        var plan = await db.Plans.ForUser(userId).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (plan is null)
        {
            return (WriteStatus.NotFound, null);
        }

        if (plan.Version != expectedVersion)
        {
            return (WriteStatus.Conflict, null);
        }

        Fill(plan, parsed);
        MarkModified(plan, expectedVersion);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return (WriteStatus.Conflict, null);
        }

        return (WriteStatus.Done, plan);
    }

    /// <summary>Cancella il piano se la versione e' quella attesa; le voci generate restano, senza piano (FK <c>SET NULL</c>).</summary>
    public async Task<WriteStatus> DeleteAsync(Guid userId, Guid id, int expectedVersion, CancellationToken ct)
    {
        // Cancellare il piano mette a NULL plan_id delle sue voci (FK SET NULL): tocca righe di voci, quindi prende prima il blocco del calendario dell'utente come
        // ogni altra scrittura di voci (ordine: calendario, poi riga del piano; vedi TrainingPlanLocks), senza intrecciarsi con il matching del consumatore.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TrainingPlanLocks.CalendarAsync(db, userId, ct);
        var plan = await db.Plans.ForUser(userId).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (plan is null)
        {
            return WriteStatus.NotFound;
        }

        if (plan.Version != expectedVersion)
        {
            return WriteStatus.Conflict;
        }

        db.Entry(plan).Property(p => p.Version).OriginalValue = expectedVersion;
        db.Plans.Remove(plan);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Modificato o cancellato da un'altra richiesta nel frattempo: se la riga non c'e' piu' e' come un piano inesistente.
            db.ChangeTracker.Clear();
            return await db.Plans.AsNoTracking().ForUser(userId).AnyAsync(p => p.Id == id, ct)
                ? WriteStatus.Conflict
                : WriteStatus.NotFound;
        }

        await transaction.CommitAsync(ct);
        return WriteStatus.Done;
    }

    /// <summary>Copia nel piano i valori della richiesta e DERIVA dal documento le colonne <c>goal_name</c>, <c>goal_date</c> e <c>start_date</c>.</summary>
    private static void Fill(Plan plan, ParsedPlan parsed)
    {
        plan.Name = parsed.Name;
        plan.Sport = parsed.Sport;
        plan.Document = parsed.DocumentJson;
        plan.SchemaVersion = parsed.Document.SchemaVersion;
        plan.GoalName = parsed.GoalName;
        plan.GoalDate = parsed.GoalDate;
        plan.StartDate = parsed.StartDate;
    }

    /// <summary>Imposta <c>updated_at</c> e la versione attesa come valore originale (l'UPDATE la confronta); anche con contenuto identico la versione sale.</summary>
    private void MarkModified(Plan plan, int expectedVersion)
    {
        plan.UpdatedAt = Now();
        var entry = db.Entry(plan);
        entry.Property(p => p.Version).OriginalValue = expectedVersion;
        entry.Property(p => p.UpdatedAt).IsModified = true;
    }

    /// <summary>
    /// Legge il documento salvato con il lettore STRETTO del Core. <c>null</c> se non e' leggibile o non coincide con le colonne (sport, versione dello schema):
    /// il chiamante risponde 500 senza dati.
    /// </summary>
    public static PlanDocument? ReadDocument(Plan plan)
    {
        try
        {
            var document = PlanDocumentJson.Deserialize(plan.Document);
            return document.SchemaVersion == plan.SchemaVersion && TemplateRequestParser.Name(document.Sport) == plan.Sport ? document : null;
        }
        catch (Exception ex) when (ex is PlanFormatException or FormatException or InvalidOperationException or OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static int WeeksOf(PlanDocument document) => document.Mesocycles.Sum(m => m.Microcycles.Count);

    // ---------- apply ----------

    /// <summary>
    /// Applica il piano a <paramref name="startDate"/>: imposta <c>start_date</c> E <c>startDate</c> del documento (la colonna e' autorevole per la finestra del piano, il
    /// documento la segue: mai in disaccordo), incrementa la versione del piano e genera o riapplica le voci con <see cref="PlanExpansion"/> tramite il
    /// <see cref="CalendarService"/>, in UNA transazione.
    /// </summary>
    public Task<PlanApplyOutcome> ApplyAsync(Guid userId, Guid id, int expectedVersion, DateOnly startDate, CancellationToken ct) =>
        calendar.InUserTransactionAsync(
            userId,
            async () =>
            {
                // Blocco della riga del piano: una cancellazione concorrente aspetta la fine dell'apply (e non lascia voci con un piano che non c'e' piu').
                await db.Database.ExecuteSqlAsync($"SELECT 1 FROM training_plan.plans WHERE id = {id} AND user_id = {userId} FOR UPDATE", ct);
                var plan = await db.Plans.ForUser(userId).SingleOrDefaultAsync(p => p.Id == id, ct);
                if (plan is null)
                {
                    return (PlanApplyOutcome.Of(PlanApplyStatus.NotFound), false);
                }

                if (plan.Version != expectedVersion)
                {
                    return (PlanApplyOutcome.Of(PlanApplyStatus.Conflict), false);
                }

                if (ReadDocument(plan) is not { } stored)
                {
                    return (PlanApplyOutcome.Of(PlanApplyStatus.StoredDocumentInvalid), false);
                }

                // Il documento con la nuova data di inizio deve restare valido (coerenza del taper con la gara, ultimo giorno entro il 2100).
                var applied = stored with { StartDate = startDate };
                if (PlanRequestParser.Check(applied) is { Count: > 0 } invalid)
                {
                    return (new PlanApplyOutcome(PlanApplyStatus.ValidationFailed, invalid), false);
                }

                var existing = await calendar.PlanEntriesAsync(userId, id, ct);
                var byId = existing.ToDictionary(e => e.Entry.Id.ToString("D"), e => e.Entry, StringComparer.Ordinal);
                var today = calendar.Today();

                // Una voce e' "del piano" se ha plan_id = questo piano. Senza voci e' la prima applicazione: genera anche i giorni passati (DateOnly.MinValue);
                // con voci e' una riapplicazione: il passato non si tocca mai (le regole sono del Core).
                var firstApply = existing.Count == 0;
                var effectiveToday = firstApply ? DateOnly.MinValue : today;

                // Template delle voci che il Core potra' aggiungere o confrontare (da oggi in poi; tutte alla prima applicazione): tutto o niente, prima di scrivere.
                var needed = PlanExpansion.Expand(applied, startDate, id.ToString("D")).Where(e => e.Date >= effectiveToday).ToList();
                var resolution = await ResolveTemplatesAsync(userId, plan.Sport, applied, needed, ct);
                if (resolution.StoredInvalid)
                {
                    return (PlanApplyOutcome.Of(PlanApplyStatus.StoredDocumentInvalid), false);
                }

                if (resolution.Errors is { Count: > 0 } errors)
                {
                    return (new PlanApplyOutcome(PlanApplyStatus.ValidationFailed, errors), false);
                }

                // Le voci non hanno l'id del template (sono copie): "uguale al piano" = stessa fase e stesso contenuto dello snapshot. Il Core confronta (giorno, "template"):
                // gli si passano un piano e voci esistenti con la chiave di contenuto al posto dell'id del template.
                var byKey = new Dictionary<string, ResolvedTemplate>(StringComparer.Ordinal);
                var keyed = KeyedDocument(applied, resolution.Templates, byKey);
                var reapply = PlanExpansion.Reapply(
                    keyed,
                    startDate,
                    ExistingKeyed(existing, keyed, startDate, effectiveToday, id),
                    effectiveToday,
                    id.ToString("D"));

                var toAdd = reapply.ToAdd
                    .Select(e =>
                    {
                        var template = byKey[e.TemplateId];
                        return calendar.NewPlanEntry(
                            userId, id, PhaseName(e.Phase), e.Date, template.Template.Name, template.Template.Sport,
                            WorkoutDocumentJson.Serialize(template.Document), template.Document.SchemaVersion);
                    })
                    .ToList();
                var toRemove = reapply.ToRemove.Select(e => byId[e.EntryId]).ToList();

                // Il piano: data di inizio (colonna e documento insieme), colonne derivate e versione (+1 dal contesto).
                var parsed = new ParsedPlan(plan.Name, plan.Sport, applied, PlanDocumentJson.Serialize(applied));
                Fill(plan, parsed);
                MarkModified(plan, expectedVersion);

                switch (await calendar.WritePlanEntriesAsync(userId, toRemove, toAdd, ct))
                {
                    case CalendarWriteStatus.Done:
                        return (new PlanApplyOutcome(PlanApplyStatus.Done, null, reapply, toAdd.Count, startDate, plan.Version), true);
                    case CalendarWriteStatus.LimitExceeded:
                        return (PlanApplyOutcome.Of(PlanApplyStatus.LimitExceeded), false);
                    default:
                        return (PlanApplyOutcome.Of(PlanApplyStatus.Conflict), false);
                }
            },
            ct);

    /// <summary>
    /// Le voci esistenti del piano con la chiave di contenuto. Una voce preservata perche' abbinata o modificata a mano (da oggi in poi) OCCUPA lo slot del piano del suo giorno
    /// anche se il suo contenuto non coincide piu' (cambiato a mano, o template rinominato): prende la chiave di uno slot del giorno non ancora occupato (prima quello uguale,
    /// poi il primo libero), cosi' la riapplicazione non le aggiunge accanto un duplicato (come il Core, che identifica lo slot da giorno e template e non dal contenuto).
    /// </summary>
    private static List<ExistingEntry> ExistingKeyed(
        IReadOnlyList<(CalendarEntry Entry, bool Matched)> existing, PlanDocument keyed, DateOnly startDate, DateOnly effectiveToday, Guid planId)
    {
        var slots = PlanExpansion.Expand(keyed, startDate, planId.ToString("D"))
            .Where(e => e.Date >= effectiveToday)
            .GroupBy(e => e.Date)
            .ToDictionary(g => g.Key, g => g.Select(e => e.TemplateId).ToList());
        var keys = existing.ToDictionary(
            e => e.Entry.Id, e => ContentKey(e.Entry.Phase, e.Entry.Title, CalendarService.ReadDocument(e.Entry), e.Entry.Id));

        var occupying = existing.Where(e => (e.Matched || e.Entry.EditedByUser) && e.Entry.Day >= effectiveToday && slots.ContainsKey(e.Entry.Day)).ToList();
        var exact = new HashSet<Guid>();
        foreach (var entry in occupying)
        {
            if (slots[entry.Entry.Day].Remove(keys[entry.Entry.Id]))
            {
                exact.Add(entry.Entry.Id);
            }
        }

        foreach (var entry in occupying.Where(e => !exact.Contains(e.Entry.Id)))
        {
            var free = slots[entry.Entry.Day];
            if (free.Count > 0)
            {
                keys[entry.Entry.Id] = free[0];
                free.RemoveAt(0);
            }
        }

        return [.. existing.Select(e => new ExistingEntry(e.Entry.Id.ToString("D"), e.Entry.Day, keys[e.Entry.Id], EntryOrigin.FromPlan, e.Matched, e.Entry.EditedByUser))];
    }

    /// <summary>Un template dell'utente con il documento letto dal Core.</summary>
    private sealed record ResolvedTemplate(WorkoutTemplate Template, WorkoutDocument Document);

    private sealed record TemplateResolutionResult(
        IReadOnlyDictionary<string, ResolvedTemplate> Templates, IReadOnlyList<FieldError>? Errors, bool StoredInvalid);

    /// <summary>
    /// Risolve i template delle voci <paramref name="needed"/> (solo dell'utente: uno di un altro utente o inesistente non si distingue). Tutto o niente: se uno manca
    /// (o il suo sport non e' ammesso dal piano) l'apply e' rifiutato con un errore per allenamento del piano, PRIMA di scrivere qualsiasi cosa.
    /// </summary>
    private async Task<TemplateResolutionResult> ResolveTemplatesAsync(
        Guid userId, string planSport, PlanDocument document, IReadOnlyList<ExpandedEntry> needed, CancellationToken ct)
    {
        var parsedIds = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var entry in needed)
        {
            parsedIds.TryAdd(entry.TemplateId, Guid.TryParseExact(entry.TemplateId, "D", out var guid) ? guid : null);
        }

        var wanted = parsedIds.Values.Where(g => g is not null).Select(g => g!.Value).Distinct().ToList();
        var templates = wanted.Count == 0
            ? []
            : await db.WorkoutTemplates.AsNoTracking().ForUser(userId).Where(t => wanted.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);

        var resolved = new Dictionary<string, ResolvedTemplate>(StringComparer.Ordinal);
        var bad = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (templateId, guid) in parsedIds)
        {
            if (guid is null || !templates.TryGetValue(guid.Value, out var template))
            {
                bad[templateId] = ApiErrorCodes.TemplateNotFound;
            }
            else if (planSport != "multisport" && !string.Equals(template.Sport, planSport, StringComparison.Ordinal))
            {
                bad[templateId] = ApiErrorCodes.SportMismatch;
            }
            else if (TemplateService.ReadDocument(template) is { } read)
            {
                resolved[templateId] = new ResolvedTemplate(template, read);
            }
            else
            {
                return new TemplateResolutionResult(resolved, null, StoredInvalid: true);
            }
        }

        var errors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in needed)
        {
            if (bad.TryGetValue(entry.TemplateId, out var code))
            {
                foreach (var path in WorkoutPaths(document, entry))
                {
                    errors.TryAdd(path, code);
                }
            }
        }

        var list = errors.Take(TemplateRequestParser.MaxReportedErrors).Select(e => ApiProblems.Field(e.Key, e.Value)).ToList();
        return new TemplateResolutionResult(resolved, list, StoredInvalid: false);
    }

    /// <summary>
    /// Il piano con, al posto dell'id del template di ogni allenamento, la chiave di contenuto (fase e snapshot canonico del template); registra in <paramref name="byKey"/> il
    /// template di ogni chiave. Gli allenamenti senza template risolto (giorni passati di una riapplicazione, che il Core non genera) hanno una chiave che non coincide con nulla.
    /// </summary>
    private static PlanDocument KeyedDocument(PlanDocument document, IReadOnlyDictionary<string, ResolvedTemplate> templates, Dictionary<string, ResolvedTemplate> byKey) =>
        document with
        {
            Mesocycles =
            [
                .. document.Mesocycles.Select(meso => meso with
                {
                    Microcycles =
                    [
                        .. meso.Microcycles.Select(micro => micro with
                        {
                            Workouts =
                            [
                                .. micro.Workouts.Select(workout =>
                                {
                                    if (!templates.TryGetValue(workout.TemplateId, out var template))
                                    {
                                        return workout with { TemplateId = "unresolved:" + workout.TemplateId };
                                    }

                                    var key = ContentKey(PhaseName(meso.Phase), template.Template.Name, template.Document, null);
                                    byKey[key] = template;
                                    return workout with { TemplateId = key };
                                }),
                            ],
                        }),
                    ],
                }),
            ],
        };

    /// <summary>
    /// Chiave di contenuto di una voce: fase e hash di TITOLO e snapshot (forma canonica del Core). Il titolo e' parte della chiave: due template con gli stessi step ma
    /// nomi diversi hanno chiavi diverse (ogni voce prende il titolo del SUO template) e un cambio di solo nome sostituisce le voci future non modificate. Una voce con un
    /// documento illeggibile ha una chiave sua (mai uguale al piano).
    /// </summary>
    private static string ContentKey(string? phase, string? title, WorkoutDocument? document, Guid? entryId)
    {
        if (document is null)
        {
            return "invalid:" + entryId;
        }

        var text = title is null ? string.Empty : title;
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + text + "\n" + WorkoutDocumentJson.Serialize(document)));
        return (phase ?? string.Empty) + ":" + Convert.ToHexString(hash);
    }

    /// <summary>Percorsi nel documento degli allenamenti da cui nasce la voce generata (stesso giorno e stesso template nel microciclo).</summary>
    private static IEnumerable<string> WorkoutPaths(PlanDocument document, ExpandedEntry entry)
    {
        var workouts = document.Mesocycles[entry.MesocycleIndex].Microcycles[entry.MicrocycleIndex].Workouts;
        for (var w = 0; w < workouts.Count; w++)
        {
            if (workouts[w].DayIndex == entry.DayIndex && string.Equals(workouts[w].TemplateId, entry.TemplateId, StringComparison.Ordinal))
            {
                yield return $"document.mesocycles[{entry.MesocycleIndex}].microcycles[{entry.MicrocycleIndex}].workouts[{w}].templateId";
            }
        }
    }

    /// <summary>Nome della fase nel contratto (<c>base</c>, <c>build</c>, <c>peak</c>, <c>taper</c>, <c>race</c>, <c>recovery</c>): lo stesso del documento.</summary>
    public static string PhaseName(PhaseKind phase) => phase switch
    {
        PhaseKind.Base => "base",
        PhaseKind.Build => "build",
        PhaseKind.Peak => "peak",
        PhaseKind.Taper => "taper",
        PhaseKind.Race => "race",
        PhaseKind.Recovery => "recovery",
        _ => throw new ArgumentOutOfRangeException(nameof(phase)),
    };
}
