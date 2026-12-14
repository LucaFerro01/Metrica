using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Metrica.Messaging;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Coerenza del modello EF con l'elenco di <c>Schema changes</c> del piano (T10), SENZA database: si ispeziona solo il modello di
/// progettazione, con una connessione mai aperta. Completa <see cref="SchemaTests"/>, che richiede la migrazione.
/// </summary>
[Trait("Area", "Schema")]
public sealed class ModelTests
{
    private static IModel Model()
    {
        using var context = MigratedDatabase.NewModelOnlyContext();
        return ((IInfrastructure<IServiceProvider>)context).Instance.GetService(typeof(IDesignTimeModel)) is IDesignTimeModel design
            ? design.Model
            : throw new InvalidOperationException("Modello di progettazione non disponibile.");
    }

    private static IEntityType Entity(IModel model, string table) =>
        model.GetEntityTypes().Single(e => e.GetTableName() == table);

    private static readonly string[] OwnedTables = ["workout_templates", "plans", "calendar_entries", "activity_facts", "matches"];

    /// <summary>Colonne attese: <c>nome tipo-EF [null] [default X]</c>.</summary>
    private static readonly Dictionary<string, string[]> Columns = new()
    {
        ["workout_templates"] =
        [
            "id uuid", "user_id uuid", "name character varying(120)", "sport text", "description text null", "document jsonb", "schema_version integer",
            "version integer", "created_at timestamp with time zone", "updated_at timestamp with time zone",
        ],
        ["plans"] =
        [
            "id uuid", "user_id uuid", "name character varying(120)", "sport text", "goal_name character varying(120) null", "goal_date date null",
            "start_date date null", "document jsonb", "schema_version integer", "version integer", "created_at timestamp with time zone",
            "updated_at timestamp with time zone",
        ],
        ["calendar_entries"] =
        [
            "id uuid", "user_id uuid", "day date", "sport text", "title character varying(120)", "document jsonb", "schema_version integer",
            "plan_id uuid null", "phase text null", "edited_by_user boolean default False", "version integer", "created_at timestamp with time zone",
            "updated_at timestamp with time zone",
        ],
        ["activity_facts"] =
        [
            "id uuid", "user_id uuid", "source text", "external_id text", "activity_id uuid", "sport text", "start_time timestamp with time zone", "day date",
            "moving_seconds double precision null", "elapsed_seconds double precision null", "distance_meters double precision null",
            "last_event_at timestamp with time zone", "deleted_at timestamp with time zone null",
        ],
        ["matches"] =
        [
            "id uuid", "user_id uuid", "calendar_entry_id uuid", "activity_fact_id uuid", "state text", "dissolved_reason text null",
            "score double precision null", "created_at timestamp with time zone", "updated_at timestamp with time zone",
        ],
        ["inbox"] = ["message_id uuid", "consumer text", "processed_at timestamp with time zone"],
    };

    [Fact]
    public void TheModel_HasExactlyTheApprovedEntities_InTheServiceSchema()
    {
        var model = Model();

        Assert.Equal("training_plan", TrainingPlanDbContext.SchemaName);
        Assert.Equal(TrainingPlanDbContext.SchemaName, model.GetDefaultSchema());
        Assert.Equal(
            Columns.Keys.Order(StringComparer.Ordinal),
            model.GetEntityTypes().Select(e => e.GetTableName()!).Order(StringComparer.Ordinal));
        Assert.All(model.GetEntityTypes(), e => Assert.Equal("training_plan", e.GetSchema()));
        Assert.Equal(typeof(InboxMessage), Entity(model, "inbox").ClrType);
    }

    [Fact]
    public void TheContext_ImplementsTheInbox()
    {
        using var context = MigratedDatabase.NewModelOnlyContext();

        Assert.IsAssignableFrom<IInboxDbContext>(context);
    }

    [Theory]
    [InlineData("workout_templates")]
    [InlineData("plans")]
    [InlineData("calendar_entries")]
    [InlineData("activity_facts")]
    [InlineData("matches")]
    [InlineData("inbox")]
    public void Columns_HaveTheApprovedNamesTypesNullabilityAndDefaults(string table)
    {
        var entity = Entity(Model(), table);
        var store = StoreObjectIdentifier.Table(table, "training_plan");

        var actual = entity.GetProperties()
            .Select(p => $"{p.GetColumnName(store)} {p.GetColumnType()}{(p.IsNullable ? " null" : "")}{(p.FindAnnotation("Relational:DefaultValue")?.Value is { } d ? $" default {d}" : "")}")
            .Order(StringComparer.Ordinal);

        Assert.Equal(Columns[table].Order(StringComparer.Ordinal), actual);
    }

    [Fact]
    public void PrimaryKeys_AreTheApprovedOnes()
    {
        var model = Model();

        foreach (var table in OwnedTables)
        {
            Assert.Equal(["id"], Entity(model, table).FindPrimaryKey()!.Properties.Select(p => p.GetColumnName()));
        }

        Assert.Equal(["consumer", "message_id"], Entity(model, "inbox").FindPrimaryKey()!.Properties.Select(p => p.GetColumnName()));
    }

    [Fact]
    public void Indexes_AreTheApprovedOnes_AndNoOtherIndexExists()
    {
        var actual = Model().GetEntityTypes()
            .SelectMany(e => e.GetIndexes().Select(i =>
                $"{e.GetTableName()}|{i.GetDatabaseName()}|{i.IsUnique.ToString().ToLowerInvariant()}|{string.Join(',', i.Properties.Select(p => p.GetColumnName()))}|{i.GetFilter()}"))
            .Order(StringComparer.Ordinal);

        const string active = "state IN ('automatic', 'manual')";
        Assert.Equal(
            new[]
            {
                "workout_templates|ix_workout_templates_user_sport|false|user_id,sport|",
                "workout_templates|ix_workout_templates_user_updated|false|user_id,updated_at|",
                "plans|ix_plans_user|false|user_id|",
                "calendar_entries|ix_calendar_entries_user_day|false|user_id,day|",
                "calendar_entries|ix_calendar_entries_plan|false|plan_id|",
                "activity_facts|ux_activity_facts_user_source_external|true|user_id,source,external_id|",
                "activity_facts|ix_activity_facts_user_day_sport|false|user_id,day,sport|",
                "activity_facts|ix_activity_facts_activity|false|activity_id|",
                $"matches|ux_matches_entry_active|true|calendar_entry_id|{active}",
                $"matches|ux_matches_activity_active|true|activity_fact_id|{active}",
                "matches|ux_matches_entry_activity|true|calendar_entry_id,activity_fact_id|",
            }.Order(StringComparer.Ordinal),
            actual);
    }

    [Fact]
    public void ForeignKeys_AreTheThreeApprovedOnes_WithTheApprovedDeleteBehaviours()
    {
        var actual = Model().GetEntityTypes()
            .SelectMany(e => e.GetForeignKeys().Select(f =>
                $"{e.GetTableName()}|{f.PrincipalEntityType.GetTableName()}|{string.Join(',', f.Properties.Select(p => p.GetColumnName()))}|{f.DeleteBehavior}|{f.IsRequired}"))
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            new[]
            {
                "calendar_entries|plans|plan_id|SetNull|False",
                "matches|activity_facts|activity_fact_id|Cascade|True",
                "matches|calendar_entries|calendar_entry_id|Cascade|True",
            }.Order(StringComparer.Ordinal),
            actual);
    }

    [Fact]
    public void CheckConstraints_AreTheApprovedOnes_AndDissolvedReasonHasNone()
    {
        var actual = Model().GetEntityTypes()
            .SelectMany(e => e.GetCheckConstraints().Select(c => $"{e.GetTableName()}|{c.Sql}"))
            .Order(StringComparer.Ordinal);

        Assert.Equal(
            new[]
            {
                "workout_templates|sport IN ('run', 'ride', 'swim', 'multisport')",
                "plans|sport IN ('run', 'ride', 'swim', 'multisport')",
                "calendar_entries|sport IN ('run', 'ride', 'swim', 'multisport')",
                "activity_facts|sport IN ('run', 'ride', 'swim', 'other')",
                "matches|state IN ('automatic', 'manual', 'dissolved')",
            }.Order(StringComparer.Ordinal),
            actual);
    }

    [Fact]
    public void Version_IsTheConcurrencyToken_OfTheThreeVersionedEntitiesOnly()
    {
        var model = Model();

        foreach (var table in new[] { "workout_templates", "plans", "calendar_entries" })
        {
            var tokens = Entity(model, table).GetProperties().Where(p => p.IsConcurrencyToken).Select(p => p.Name).ToArray();
            Assert.Equal(["Version"], tokens);
        }

        foreach (var table in new[] { "activity_facts", "matches", "inbox" })
        {
            Assert.DoesNotContain(Entity(model, table).GetProperties(), p => p.IsConcurrencyToken);
        }
    }

    [Fact]
    public void EveryOwnedTable_HasARequiredUserIdColumn_AndNoGlobalQueryFilterExists()
    {
        var model = Model();

        foreach (var table in OwnedTables)
        {
            var entity = Entity(model, table);
            Assert.True(typeof(IUserOwned).IsAssignableFrom(entity.ClrType));
            Assert.Contains(entity.GetProperties(), p => p.GetColumnName() == "user_id" && !p.IsNullable);
        }

        Assert.All(model.GetEntityTypes(), e => Assert.Empty(e.GetDeclaredQueryFilters()));
    }

    [Fact]
    public void Documents_AreJsonbText_NotMappedAsJsonOwnedTypes()
    {
        var model = Model();

        foreach (var table in new[] { "workout_templates", "plans", "calendar_entries" })
        {
            var document = Entity(model, table).FindProperty("Document")!;
            Assert.Equal(typeof(string), document.ClrType);
            Assert.Equal("jsonb", document.GetColumnType());
            Assert.False(document.IsNullable);
        }
    }

    [Fact]
    public void ForUser_TranslatesToAUserIdPredicate_WithoutOpeningAConnection()
    {
        using var context = MigratedDatabase.NewModelOnlyContext();
        var user = Guid.NewGuid();

        var sql = context.CalendarEntries.ForUser(user).ToQueryString();

        Assert.Contains("user_id", sql, StringComparison.Ordinal);
        Assert.Contains(user.ToString(), sql, StringComparison.Ordinal);
    }
}
