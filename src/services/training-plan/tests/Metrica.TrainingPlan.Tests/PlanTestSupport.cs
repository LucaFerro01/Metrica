using System.Globalization;
using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Documenti e corpi sintetici dei piani (JSON come lo legge <c>PlanDocumentJson</c>).</summary>
internal static class PlanSamples
{
    public static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string Work(int day, string template) => $$"""{"dayIndex":{{day}},"templateId":"{{template}}"}""";

    /// <summary>Microciclo con carico obiettivo (TSS e/o ore), flag di scarico e allenamenti (<see cref="Work"/>).</summary>
    public static string Micro(double? tss = 300, double? hours = null, bool recovery = false, params string[] workouts) =>
        $$"""{{{(tss is null ? "" : $"\"targetTss\":{Num(tss.Value)},")}}{{(hours is null ? "" : $"\"targetHours\":{Num(hours.Value)},")}}"isRecovery":{{(recovery ? "true" : "false")}},"workouts":[{{string.Join(",", workouts)}}]}""";

    public static string Meso(string phase, IEnumerable<string> micros, int? startWeek = null, int? taperDays = null, string? name = null) =>
        $$"""{"phase":"{{phase}}"{{(name is null ? "" : $",\"name\":{TemplateSamples.Name(name)}")}}{{(startWeek is null ? "" : $",\"startWeek\":{startWeek}")}}{{(taperDays is null ? "" : $",\"taperDays\":{taperDays}")}},"microcycles":[{{string.Join(",", micros)}}]}""";

    public static string Document(
        string sport, IEnumerable<string> mesocycles, string? goalDate = null, string? goalName = null, string? raceType = null, string? startDate = null)
    {
        var goal = goalDate is null && goalName is null && raceType is null
            ? ""
            : "\"goal\":{" + string.Join(",", new[]
            {
                goalName is null ? null : $"\"name\":{TemplateSamples.Name(goalName)}",
                goalDate is null ? null : $"\"date\":\"{goalDate}\"",
                raceType is null ? null : $"\"raceType\":{TemplateSamples.Name(raceType)}",
            }.Where(p => p is not null)) + "},";
        return $$"""{"schemaVersion":1,"sport":"{{sport}}",{{goal}}{{(startDate is null ? "" : $"\"startDate\":\"{startDate}\",")}}"mesocycles":[{{string.Join(",", mesocycles)}}]}""";
    }

    public static string Body(string name, string sport, string document) =>
        $$"""{"name":{{TemplateSamples.Name(name)}},"sport":"{{sport}}","document":{{document}}}""";

    /// <summary>
    /// AC-008: 16 settimane (base 5, sviluppo 4 + 3, picco 2, taper di 14 giorni) che finiscono il giorno della gara, con scarico alle settimane 4, 8 e 12.
    /// Nessun avviso. Senza <paramref name="startDate"/> la data di inizio si ricava dalla gara.
    /// </summary>
    public static string Valid16(string? startDate = null, string? goalDate = null, string? goalName = "Mezza maratona sintetica", string sport = "run")
    {
        static string M(double tss, bool recovery = false) => Micro(tss, null, recovery);
        return Document(
            sport,
            [
                Meso("base", [M(300), M(320), M(340), M(240, true), M(350)]),
                Meso("build", [M(370), M(390), M(280, true), M(400)]),
                Meso("build", [M(420), M(440), M(310, true)]),
                Meso("peak", [M(440), M(450)]),
                Meso("taper", [M(225), M(225)], taperDays: 14),
            ],
            goalDate ?? (startDate is null ? "2027-02-14" : DateOnly.Parse(startDate).AddDays(111).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            goalName,
            "mezza maratona",
            startDate);
    }

    /// <summary>
    /// AC-010: aumento del 25% alla seconda settimana, 6 settimane di fila senza scarico e taper di 5 giorni; con il 2026-01-05 di inizio la gara (2026-02-22) e' passata.
    /// </summary>
    public static string WithWarnings(string startDate = "2026-01-05", string goalDate = "2026-02-22") =>
        Document(
            "run",
            [
                Meso("base", [Micro(200), Micro(250), Micro(255), Micro(260), Micro(265), Micro(270)]),
                Meso("taper", [Micro(135)], taperDays: 5),
            ],
            goalDate,
            "Gara sintetica",
            null,
            startDate);

    /// <summary>
    /// Piano piccolo per l'applicazione: base di 2 settimane e sviluppo di 2, ogni settimana con <paramref name="t1"/> al giorno 0 e <paramref name="t2"/> al giorno 3.
    /// Senza obiettivo: nessun vincolo di coerenza con la data di inizio.
    /// </summary>
    public static string Small(string t1, string t2, string? startDate = null, string sport = "run", double? tss = 300, double? hours = 5, string? goalDate = null, string? goalName = null)
    {
        string W() => Micro(tss, hours, false, Work(0, t1), Work(3, t2));
        return Document(sport, [Meso("base", [W(), W()]), Meso("build", [W(), W()])], goalDate, goalName, null, startDate);
    }
}

/// <summary>Chiamate dei piani sul rig dei template (stesso host, token e orologio).</summary>
internal static class PlanApi
{
    private static IReadOnlyList<(string Name, string Value)>? IfMatch(string? ifMatch) => ifMatch is null ? null : [("If-Match", ifMatch)];

    public static Task<ApiReply> PostPlanAsync(this TemplateRig rig, Guid? user, string body) => rig.SendAsync(user, HttpMethod.Post, "/plans", body);

    public static async Task<ApiReply> CreatePlanAsync(this TemplateRig rig, Guid user, string body)
    {
        var reply = await rig.PostPlanAsync(user, body);
        Assert.True(reply.Code == 201, $"POST /plans: {reply.Code} {reply.Body}");
        return reply;
    }

    public static Task<ApiReply> GetPlanAsync(this TemplateRig rig, Guid? user, Guid id) => rig.GetAsync(user, $"/plans/{id}");

    public static Task<ApiReply> ListPlansAsync(this TemplateRig rig, Guid? user) => rig.GetAsync(user, "/plans");

    public static Task<ApiReply> PutPlanAsync(this TemplateRig rig, Guid user, Guid id, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Put, $"/plans/{id}", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> DeletePlanAsync(this TemplateRig rig, Guid user, Guid id, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Delete, $"/plans/{id}", headers: IfMatch(ifMatch));

    public static Task<ApiReply> DraftAsync(this TemplateRig rig, Guid? user, string body) => rig.SendAsync(user, HttpMethod.Post, "/plans/draft", body);

    public static Task<ApiReply> ApplyAsync(this TemplateRig rig, Guid user, Guid id, string startDate, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Post, $"/plans/{id}/apply", $$"""{"startDate":"{{startDate}}"}""", headers: IfMatch(ifMatch));

    public static Task<ApiReply> ApplyRawAsync(this TemplateRig rig, Guid user, Guid id, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Post, $"/plans/{id}/apply", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> ComparisonAsync(this TemplateRig rig, Guid? user, Guid id) => rig.GetAsync(user, $"/plans/{id}/comparison");

    /// <summary>Un template di corsa per i piani (documento minimo) con il nome dato; restituisce l'id.</summary>
    public static async Task<Guid> RunTemplateAsync(this TemplateRig rig, Guid user, string name) =>
        (await rig.CreateAsync(user, TemplateSamples.Body(name, "run", TemplateSamples.MinimalDocument))).Id;

    /// <summary>Applica un piano appena creato (versione 1) e verifica 200.</summary>
    public static async Task<ApiReply> ApplyOkAsync(this TemplateRig rig, Guid user, Guid id, string startDate, string ifMatch)
    {
        var reply = await rig.ApplyAsync(user, id, startDate, ifMatch);
        Assert.True(reply.Code == 200, $"apply: {reply.Code} {reply.Body}");
        return reply;
    }
}

/// <summary>Righe dei piani lette e preparate direttamente in SQL (come superutente).</summary>
internal static class PlanSql
{
    public static async Task<string?> TextAsync(TimescaleFixture db, Guid planId, string expression) =>
        (string?)await TrainingPlanSql.ScalarAsync(db, $"SELECT ({expression})::text FROM training_plan.plans WHERE id = @p", ("p", planId));

    public static async Task<long> CountPlansAsync(TimescaleFixture db, Guid user) =>
        (long)(await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.plans WHERE user_id = @u", ("u", user)))!;

    /// <summary>Inserisce <paramref name="count"/> piani sintetici in un solo comando (documento vuoto: non si leggono).</summary>
    public static Task SeedManyAsync(TimescaleFixture db, Guid user, int count) =>
        TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.plans (id, user_id, name, sport, document, schema_version, version, created_at, updated_at)
            SELECT gen_random_uuid(), @u, 'Seed ' || g, 'run', '{}'::jsonb, 1, 1, now(), now()
            FROM generate_series(1, @n) AS g
            """,
            ("u", user), ("n", count));

    /// <summary>Le voci di un utente come (giorno, titolo, piano, fase, versione, modificata a mano), per giorno e id.</summary>
    public static async Task<List<(string Day, string Title, Guid? PlanId, string? Phase, int Version, bool Edited)>> EntriesAsync(TimescaleFixture db, Guid user)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT day::text, title, plan_id, phase, version, edited_by_user FROM training_plan.calendar_entries WHERE user_id = @u ORDER BY day, id", connection);
        command.Parameters.AddWithValue("u", user);
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<(string, string, Guid?, string?, int, bool)>();
        while (await reader.ReadAsync())
        {
            list.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetBoolean(5)));
        }

        return list;
    }

    /// <summary>Gli id delle voci di un utente per giorno (nei test i giorni sono tutti diversi).</summary>
    public static async Task<Guid> EntryIdAsync(TimescaleFixture db, Guid user, string day) =>
        (await EntryIdsByDayAsync(db, user))[day];

    public static async Task<Dictionary<string, Guid>> EntryIdsByDayAsync(TimescaleFixture db, Guid user)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var connection = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT day::text, id FROM training_plan.calendar_entries WHERE user_id = @u", connection);
        command.Parameters.AddWithValue("u", user);
        await using var reader = await command.ExecuteReaderAsync();
        var map = new Dictionary<string, Guid>();
        while (await reader.ReadAsync())
        {
            map.Add(reader.GetString(0), reader.GetGuid(1));
        }

        return map;
    }

    public static JsonElement Doc(this ApiReply reply) => reply.Json.GetProperty("document");
}
