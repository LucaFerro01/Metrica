using System.Globalization;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Che cosa indirizza il percorso di un'operazione: la risorsa di cui l'utente deve essere il proprietario.</summary>
internal enum Subject
{
    None,
    Template,
    Entry,
    Plan,
    Activity,
}

/// <summary>Famiglia di un'operazione ai fini delle verifiche trasversali.</summary>
internal enum OpKind
{
    /// <summary>Elenco o esportazione di un insieme: solo i dati dell'utente.</summary>
    List,

    /// <summary>Creazione di una risorsa nuova (nessun id nel percorso): soggetta ai limiti.</summary>
    Create,

    /// <summary>Operazione su una risorsa indicata nel percorso.</summary>
    Resource,

    /// <summary>Calcolo senza stato: nessun dato dell'utente letto o scritto (la bozza di un piano).</summary>
    Stateless,

    /// <summary>Lettura aggregata di piu' risorse (Dashboard).</summary>
    Aggregate,
}

/// <summary>
/// Un'operazione dell'API come la vedono i test trasversali: metodo, modello di percorso (come lo registra il router), risorsa indirizzata, famiglia, esito di successo,
/// obbligo di <c>If-Match</c> e corpo valido. L'elenco <see cref="ApiOps.All"/> e' CONFRONTATO con gli endpoint realmente mappati (<c>EndpointDataSource</c>) e con il
/// documento OpenAPI: un endpoint nuovo senza una riga qui fa fallire <see cref="EndpointRegistryTests"/>, e quindi non puo' restare fuori da isolamento, limiti,
/// concorrenza e privacy.
/// </summary>
internal sealed record ApiOp(
    string Operation,
    string Method,
    string Pattern,
    Subject Subject,
    OpKind Kind,
    int Success,
    bool IfMatch = false,
    bool OneWinner = false,
    Func<World, string?>? Body = null,
    string Query = "")
{
    public string Key => $"{Method} {Pattern}";

    /// <summary>Percorso concreto con gli id richiesti: <paramref name="subjectId"/> al posto della risorsa del mondo.</summary>
    public string PathFor(World world, Guid? subjectId = null)
    {
        var id = subjectId ?? (Subject == Subject.None ? Guid.Empty : world.IdOf(Subject));
        return Pattern.Replace("{id:guid}", id.ToString("D"), StringComparison.Ordinal).Replace("{activityId:guid}", id.ToString("D"), StringComparison.Ordinal) + Query;
    }

    public async Task<ApiReply> SendAsync(TemplateRig rig, Guid? caller, World world, string? ifMatch = null, Guid? subjectId = null, string? body = null)
    {
        var headers = IfMatch && ifMatch is not null ? new[] { ("If-Match", ifMatch) } : null;
        return await rig.SendAsync(caller, new HttpMethod(Method), PathFor(world, subjectId), body ?? Body?.Invoke(world), headers: headers);
    }
}

/// <summary>Il registro delle operazioni dell'API (28), unico punto da aggiornare quando si aggiunge un endpoint.</summary>
internal static class ApiOps
{
    public const string Range = "?from=2026-01-01&to=2026-12-31";

    private static string Day(string day) => CalendarSamples.DayBody(day);

    private static string TemplateBody(string name) => TemplateSamples.Ac001(name);

    private static string PlanBody(World w, string name) =>
        PlanSamples.Body(name, "run", PlanSamples.Small(w.TemplateId.ToString("D"), w.TemplateId.ToString("D")));

    public static readonly IReadOnlyList<ApiOp> All =
    [
        // Template.
        new("ListTemplates", "GET", "/templates", Subject.None, OpKind.List, 200),
        new("CreateTemplate", "POST", "/templates", Subject.None, OpKind.Create, 201, Body: _ => TemplateBody("Nuovo")),
        new("GetTemplate", "GET", "/templates/{id:guid}", Subject.Template, OpKind.Resource, 200),
        new("ReplaceTemplate", "PUT", "/templates/{id:guid}", Subject.Template, OpKind.Resource, 200, IfMatch: true, OneWinner: true, Body: _ => TemplateBody("Rinominato")),
        new("DeleteTemplate", "DELETE", "/templates/{id:guid}", Subject.Template, OpKind.Resource, 204, IfMatch: true, OneWinner: true),
        new("ExportTemplateFit", "GET", "/templates/{id:guid}/export.fit", Subject.Template, OpKind.Resource, 200),

        // Calendario.
        new("ListCalendar", "GET", "/calendar", Subject.None, OpKind.List, 200, Query: Range),
        new("CreateCalendarEntry", "POST", "/calendar/entries", Subject.None, OpKind.Create, 201, Body: _ => CalendarSamples.Run("2026-03-02", "Nuova")),
        new("GetCalendarEntry", "GET", "/calendar/entries/{id:guid}", Subject.Entry, OpKind.Resource, 200),
        new("ReplaceCalendarEntry", "PUT", "/calendar/entries/{id:guid}", Subject.Entry, OpKind.Resource, 200, IfMatch: true, OneWinner: true,
            Body: _ => CalendarSamples.Replace("Rinominata", "run", TemplateSamples.MinimalDocument)),
        new("DeleteCalendarEntry", "DELETE", "/calendar/entries/{id:guid}", Subject.Entry, OpKind.Resource, 204, IfMatch: true, OneWinner: true),
        new("MoveCalendarEntry", "POST", "/calendar/entries/{id:guid}/move", Subject.Entry, OpKind.Resource, 200, IfMatch: true, OneWinner: true, Body: _ => Day("2026-03-03")),
        new("CopyCalendarEntry", "POST", "/calendar/entries/{id:guid}/copy", Subject.Entry, OpKind.Resource, 201, IfMatch: true, Body: _ => Day("2026-03-03")),
        new("ExportCalendarEntryFit", "GET", "/calendar/entries/{id:guid}/export.fit", Subject.Entry, OpKind.Resource, 200),
        new("ExportCalendarIcs", "GET", "/calendar/export.ics", Subject.None, OpKind.List, 200, Query: Range),

        // Abbinamenti.
        new("GetEntryMatch", "GET", "/calendar/entries/{id:guid}/match", Subject.Entry, OpKind.Resource, 200),
        new("PutEntryMatch", "PUT", "/calendar/entries/{id:guid}/match", Subject.Entry, OpKind.Resource, 200, IfMatch: true, OneWinner: true, Body: w => MatchApi.Body(w.SecondActivityId)),
        new("DeleteEntryMatch", "DELETE", "/calendar/entries/{id:guid}/match", Subject.Entry, OpKind.Resource, 200, IfMatch: true, OneWinner: true),
        new("GetActivityMatch", "GET", "/activities/{activityId:guid}/match", Subject.Activity, OpKind.Resource, 200),

        // Piani.
        new("ListPlans", "GET", "/plans", Subject.None, OpKind.List, 200),
        new("CreatePlan", "POST", "/plans", Subject.None, OpKind.Create, 201, Body: w => PlanBody(w, "Altro piano")),
        new("DraftPlan", "POST", "/plans/draft", Subject.None, OpKind.Stateless, 200,
            Body: _ => """{"raceDate":"2027-05-02","sport":"run","weeklyHours":6,"availableDays":["monday","wednesday","saturday"]}"""),
        new("GetPlan", "GET", "/plans/{id:guid}", Subject.Plan, OpKind.Resource, 200),
        new("ReplacePlan", "PUT", "/plans/{id:guid}", Subject.Plan, OpKind.Resource, 200, IfMatch: true, OneWinner: true, Body: w => PlanBody(w, "Piano rinominato")),
        new("DeletePlan", "DELETE", "/plans/{id:guid}", Subject.Plan, OpKind.Resource, 204, IfMatch: true, OneWinner: true),
        new("ApplyPlan", "POST", "/plans/{id:guid}/apply", Subject.Plan, OpKind.Resource, 200, IfMatch: true, OneWinner: true, Body: _ => """{"startDate":"2026-10-05"}"""),
        new("GetPlanComparison", "GET", "/plans/{id:guid}/comparison", Subject.Plan, OpKind.Resource, 400),

        // Dashboard.
        new("GetDashboard", "GET", "/dashboard", Subject.None, OpKind.Aggregate, 200),
    ];

    public static ApiOp ByOperation(string operation) => All.Single(o => o.Operation == operation);
}

/// <summary>
/// Le risorse di UN utente per le verifiche trasversali: un template, due voci (una nel passato con un'attivita' abbinata, una nella settimana "di oggi" del rig per la
/// Dashboard), un piano non applicato e l'attivita' abbinata. Ogni titolo porta un marcatore unico, cosi' si cerca in qualunque risposta o log.
/// </summary>
internal sealed class World
{
    public required Guid User { get; init; }

    /// <summary>Marcatore unico nei titoli e nei nomi (ASCII, riconoscibile).</summary>
    public required string Marker { get; init; }

    public Guid TemplateId { get; private set; }

    public Guid EntryId { get; private set; }

    public Guid WeekEntryId { get; private set; }

    public Guid PlanId { get; private set; }

    /// <summary>Id dell'attivita' (<c>activity_id</c>) abbinata alla voce <see cref="EntryId"/>.</summary>
    public Guid ActivityId { get; private set; }

    /// <summary>Un'attivita' diversa dalla abbinata (fuori tolleranza): serve a un abbinamento manuale che cambia davvero lo stato.</summary>
    public Guid SecondActivityId { get; private set; }

    public string ExternalId => $"ext-{Marker}";

    public Guid IdOf(Subject subject) => subject switch
    {
        Subject.Template => TemplateId,
        Subject.Entry => EntryId,
        Subject.Plan => PlanId,
        Subject.Activity => ActivityId,
        _ => throw new ArgumentOutOfRangeException(nameof(subject)),
    };

    public static async Task<World> CreateAsync(TimescaleFixture db, TemplateRig rig, Guid user, string? marker = null)
    {
        var world = new World { User = user, Marker = marker ?? "Zqx" + Guid.NewGuid().ToString("N")[..12] };
        var marked = world.Marker;
        var template = await rig.CreateAsync(user, TemplateSamples.Body($"Tpl-{marked}", "run", TemplateSamples.Ac001Document));
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry("2026-03-01", $"Voce-{marked}", "run", TemplateSamples.MinimalDocument));
        var week = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry("2026-09-15", $"Settimana-{marked}", "run", TemplateSamples.MinimalDocument));
        var activity = await MatchApi.PerfectActivityAsync(db, user, world.ExternalId);   // stessa data e dimensioni della voce: abbinamento automatico
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body($"Piano-{marked}", "run", PlanSamples.Small(template.Id.ToString("D"), template.Id.ToString("D"))));
        world.TemplateId = template.Id;
        world.EntryId = entry.Id;
        world.WeekEntryId = week.Id;
        world.PlanId = plan.Id;
        world.ActivityId = activity;
        world.SecondActivityId = await MatchApi.FarActivityAsync(db, user, $"ext2-{marked}", dayOffset: 1);
        return world;
    }

    /// <summary>L'ETag attuale della risorsa (letto con il token del proprietario).</summary>
    public async Task<string> ETagAsync(TemplateRig rig, Subject subject)
    {
        var path = subject switch
        {
            Subject.Template => $"/templates/{TemplateId}",
            Subject.Entry => $"/calendar/entries/{EntryId}",
            Subject.Plan => $"/plans/{PlanId}",
            _ => throw new ArgumentOutOfRangeException(nameof(subject)),
        };
        var reply = await rig.GetAsync(User, path);
        Assert.Equal(200, reply.Code);
        return reply.ETag!;
    }

    /// <summary>Corpo della risposta di lettura (senza <c>traceId</c>) della risorsa: serve a provare che un'operazione rifiutata non l'ha cambiata.</summary>
    public async Task<string> SnapshotAsync(TemplateRig rig)
    {
        var parts = new List<string>
        {
            (await rig.GetAsync(User, $"/templates/{TemplateId}")).Stable,
            (await rig.GetAsync(User, $"/calendar/entries/{EntryId}")).Stable,
            (await rig.GetAsync(User, $"/calendar/entries/{EntryId}/match")).Stable,
            (await rig.GetAsync(User, $"/plans/{PlanId}")).Stable,
            (await rig.GetAsync(User, "/templates")).Stable,
            (await rig.GetAsync(User, "/plans")).Stable,
            (await rig.GetAsync(User, "/calendar" + ApiOps.Range)).Stable,
        };
        return string.Join('\n', parts);
    }

    public static string Etag(int version) => "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"";
}
