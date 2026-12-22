using System.Globalization;
using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Corpi sintetici delle API del calendario.</summary>
internal static class CalendarSamples
{
    /// <summary>"Oggi" del rig dei test (UTC): 2026-09-15, un martedi'.</summary>
    public static readonly DateOnly Today = DateOnly.FromDateTime(TemplateRig.DefaultNow.UtcDateTime);

    public static string D(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Nuovo allenamento: giorno, titolo, sport e documento.</summary>
    public static string NewEntry(string day, string title, string sport, string document) =>
        $$"""{"day":"{{day}}","title":{{TemplateSamples.Name(title)}},"sport":"{{sport}}","document":{{document}}}""";

    public static string Run(string day, string title = "Corsa") => NewEntry(day, title, "run", TemplateSamples.MinimalDocument);

    public static string FromTemplate(string day, Guid templateId, string? title = null) =>
        $$"""{"day":"{{day}}","templateId":"{{templateId}}"{{(title is null ? "" : $",\"title\":{TemplateSamples.Name(title)}")}}}""";

    /// <summary>Corpo di <c>PUT</c>: titolo, sport e documento (il giorno non si cambia con la sostituzione).</summary>
    public static string Replace(string title, string sport, string document) =>
        $$"""{"title":{{TemplateSamples.Name(title)}},"sport":"{{sport}}","document":{{document}}}""";

    public static string DayBody(string day) => $$"""{"day":"{{day}}"}""";
}

/// <summary>Chiamate del calendario sul rig dei template (stesso host, token e orologio).</summary>
internal static class CalendarApi
{
    public static Task<ApiReply> PostEntryAsync(this TemplateRig rig, Guid? user, string body) =>
        rig.SendAsync(user, HttpMethod.Post, "/calendar/entries", body);

    public static async Task<ApiReply> CreateEntryAsync(this TemplateRig rig, Guid user, string body)
    {
        var reply = await rig.PostEntryAsync(user, body);
        Assert.True(reply.Code == 201, $"POST /calendar/entries: {reply.Code} {reply.Body}");
        return reply;
    }

    public static Task<ApiReply> GetEntryAsync(this TemplateRig rig, Guid? user, Guid id) => rig.GetAsync(user, $"/calendar/entries/{id}");

    public static Task<ApiReply> PutEntryAsync(this TemplateRig rig, Guid user, Guid id, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Put, $"/calendar/entries/{id}", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> DeleteEntryAsync(this TemplateRig rig, Guid user, Guid id, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Delete, $"/calendar/entries/{id}", headers: IfMatch(ifMatch));

    public static Task<ApiReply> MoveAsync(this TemplateRig rig, Guid user, Guid id, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Post, $"/calendar/entries/{id}/move", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> CopyAsync(this TemplateRig rig, Guid user, Guid id, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Post, $"/calendar/entries/{id}/copy", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> CalendarAsync(this TemplateRig rig, Guid? user, string from, string to) =>
        rig.GetAsync(user, $"/calendar?from={from}&to={to}");

    private static IReadOnlyList<(string Name, string Value)>? IfMatch(string? ifMatch) => ifMatch is null ? null : [("If-Match", ifMatch)];

    public static JsonElement Entry(this ApiReply calendar, Guid id) =>
        calendar.Json.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);

    public static List<Guid> EntryIds(this ApiReply calendar) =>
        [.. calendar.Json.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetGuid())];
}

/// <summary>Righe del calendario preparate direttamente in SQL (come superutente): giorni, piani, attivita' e abbinamenti sintetici.</summary>
internal static class CalendarSql
{
    public static Task SeedEntryAsync(
        TimescaleFixture db,
        Guid user,
        DateOnly day,
        string title = "Seed",
        string sport = "run",
        string? document = null,
        Guid? id = null,
        Guid? planId = null,
        string? phase = null,
        DateTimeOffset? createdAt = null,
        bool edited = false) =>
        TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.calendar_entries
              (id, user_id, day, sport, title, document, schema_version, plan_id, phase, edited_by_user, version, created_at, updated_at)
            VALUES (@id, @u, @d, @s, @t, @doc::jsonb, 1, @p, @ph, @e, 1, @c, @c)
            """,
            ("id", id ?? Guid.NewGuid()), ("u", user), ("d", day), ("s", sport), ("t", title),
            ("doc", document ?? TemplateSamples.MinimalDocument), ("p", (object?)planId ?? DBNull.Value), ("ph", (object?)phase ?? DBNull.Value),
            ("e", edited), ("c", createdAt ?? DateTimeOffset.UtcNow));

    /// <summary>Inserisce <paramref name="count"/> voci in un solo comando (giorni sparsi su 300, documento minimo).</summary>
    public static Task SeedManyAsync(TimescaleFixture db, Guid user, int count) =>
        TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.calendar_entries (id, user_id, day, sport, title, document, schema_version, version, created_at, updated_at)
            SELECT gen_random_uuid(), @u, date '2026-01-01' + (g % 300), 'run', 'Seed ' || g, @doc::jsonb, 1, 1, now(), now()
            FROM generate_series(1, @n) AS g
            """,
            ("u", user), ("n", count), ("doc", TemplateSamples.MinimalDocument));

    public static async Task<long> CountEntriesAsync(TimescaleFixture db, Guid user) =>
        (long)(await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.calendar_entries WHERE user_id = @u", ("u", user)))!;

    /// <summary>Un fatto di attivita' sintetico: restituisce il suo id (riga) e l'id dell'attivita' (<c>activity_id</c>).</summary>
    public static async Task<(Guid FactId, Guid ActivityId)> SeedFactAsync(TimescaleFixture db, Guid user, DateOnly day, string sport = "run")
    {
        var factId = Guid.NewGuid();
        var activityId = Guid.NewGuid();
        await TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.activity_facts (id, user_id, source, external_id, activity_id, sport, start_time, day, last_event_at)
            VALUES (@id, @u, 'src', @ext, @a, @s, now(), @d, now())
            """,
            ("id", factId), ("u", user), ("ext", factId.ToString("N")), ("a", activityId), ("s", sport), ("d", day));
        return (factId, activityId);
    }

    public static Task SeedMatchAsync(TimescaleFixture db, Guid user, Guid entryId, Guid factId, string state, double? score = null) =>
        TrainingPlanSql.ExecuteAsync(
            db,
            """
            INSERT INTO training_plan.matches (id, user_id, calendar_entry_id, activity_fact_id, state, score, dissolved_reason, created_at, updated_at)
            VALUES (gen_random_uuid(), @u, @e, @f, @st, @sc, CASE WHEN @st = 'dissolved' THEN 'athlete-dissolved' ELSE NULL END, now(), now())
            """,
            ("u", user), ("e", entryId), ("f", factId), ("st", state), ("sc", (object?)score ?? DBNull.Value));

    public static async Task<long> CountMatchesAsync(TimescaleFixture db, Guid entryId) =>
        (long)(await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.matches WHERE calendar_entry_id = @e", ("e", entryId)))!;
}
