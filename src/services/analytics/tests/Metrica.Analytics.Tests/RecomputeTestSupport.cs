using Metrica.Analytics.Formulas;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>Lavoro di ricalcolo letto come superutente, con cursore e battito.</summary>
internal sealed record JobDetail(
    Guid Id, Guid UserId, string Reason, DateOnly? From, DateOnly? To, int AlgorithmVersion, string State, DateTime? CursorStartTime,
    Guid? CursorActivityId, int Processed, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>
/// Processore del ricalcolo di prova: un contesto dedicato, versione dell'algoritmo e orologio scelti dal test (predefiniti: versione 1,
/// lotto di 10, lease di 120 s). Si pilota a mano, un lotto per volta: nessun servizio in background.
/// </summary>
internal sealed class ProcessorRig : IDisposable
{
    private readonly AnalyticsDbContext _context;

    private ProcessorRig(
        AnalyticsDbContext context, RecomputeProcessor processor, RecomputeMaintenance maintenance, RecomputeOptions settings,
        RecomputeInfrastructureFailures failures)
    {
        _context = context;
        Failures = failures;
        Processor = processor;
        Maintenance = maintenance;
        Settings = settings;
    }

    public RecomputeProcessor Processor { get; }

    public RecomputeMaintenance Maintenance { get; }

    public RecomputeOptions Settings { get; }

    /// <summary>Conteggio in memoria dei guasti dell'infrastruttura per lavoro (di questo "processo" di prova).</summary>
    public RecomputeInfrastructureFailures Failures { get; }

    public static ProcessorRig Create(
        TimescaleFixture db, int version = 1, TimeProvider? clock = null, int batchSize = 10, int leaseSeconds = 120, int retentionDays = 30,
        ILoggerFactory? logs = null, RecomputeInfrastructureFailures? failures = null, IRecomputeProbe? probe = null)
    {
        failures ??= new RecomputeInfrastructureFailures();
        var context = MigratedDatabase.NewContext(db);
        var options = new RecomputeOptions { BatchSize = batchSize, LeaseSeconds = leaseSeconds, RetentionDays = retentionDays };
        var provider = new FixedVersion(version);
        var time = clock ?? new ManualTimeProvider(TestCalculator.Now);
        var calculator = new ActivityMetricsCalculator(context, provider, time);
        var processor = new RecomputeProcessor(
            context, calculator, provider, time, Options.Create(options), failures, probe ?? new NoRecomputeProbe(),
            (logs ?? LoggerFactory.Create(_ => { })).CreateLogger<RecomputeProcessor>());
        var maintenance = new RecomputeMaintenance(context, provider, time, Options.Create(options));
        return new ProcessorRig(context, processor, maintenance, options, failures);
    }

    /// <summary>Prende un lavoro e lo esegue fino alla fine (o fino a <paramref name="maxBatches"/> lotti); restituisce l'esito dell'ultimo lotto.</summary>
    public async Task<BatchResult?> RunNextJobAsync(CancellationToken ct = default, int maxBatches = int.MaxValue)
    {
        var job = await Processor.ClaimAsync(ct);
        if (job is null)
        {
            return null;
        }

        BatchResult result;
        var batches = 0;
        do
        {
            result = await Processor.RunBatchAsync(job, ct);
        }
        while (result.Outcome == BatchOutcome.Continue && ++batches < maxBatches);
        return result;
    }

    /// <summary>Esegue tutti i lavori disponibili, uno dopo l'altro, finche' non ce ne sono piu'; restituisce quanti.</summary>
    public async Task<int> RunAllAsync(CancellationToken ct = default)
    {
        var jobs = 0;
        while (await RunNextJobAsync(ct) is not null)
        {
            jobs++;
        }

        return jobs;
    }

    public void Dispose() => _context.Dispose();

    private sealed class FixedVersion(int version) : IAlgorithmVersionProvider
    {
        public int Version => version;
    }
}

/// <summary>Orologio che annulla un token dopo un certo numero di letture dell'ora: fa cadere l'arresto in un punto preciso (ma non fisso) del lotto.</summary>
internal sealed class CancelAfterReadsClock(DateTimeOffset now, int reads, CancellationTokenSource cancellation) : TimeProvider
{
    private int _count;

    public override DateTimeOffset GetUtcNow()
    {
        if (Interlocked.Increment(ref _count) == reads)
        {
            cancellation.Cancel();
        }

        return now;
    }
}

/// <summary>Letture e scritture di verifica per il ricalcolo (come superutente, indipendenti dal codice sotto test).</summary>
internal static class RecomputeData
{
    public static async Task<IReadOnlyList<JobDetail>> JobsAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT id, user_id, reason, from_date, to_date, algorithm_version, state, cursor_start_time, cursor_activity_id, processed_count, created_at, updated_at
            FROM analytics.recompute_jobs WHERE user_id = @u ORDER BY created_at, reason, from_date NULLS FIRST, id
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<JobDetail>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new JobDetail(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
                reader.GetInt32(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetInt32(9),
                DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc), DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc)));
        }

        return rows;
    }

    public static async Task<JobDetail> JobAsync(TimescaleFixture db, Guid userId, Guid jobId) =>
        (await JobsAsync(db, userId)).Single(j => j.Id == jobId);

    /// <summary>Inserisce un lavoro come farebbero le API (stato <c>queued</c>) o in un altro stato; restituisce l'id.</summary>
    public static async Task<Guid> InsertJobAsync(
        TimescaleFixture db, Guid userId, string reason, string? from, string? to, string state = "queued", DateTimeOffset? createdAt = null,
        int version = 1, int processed = 0)
    {
        var id = Guid.NewGuid();
        var created = createdAt ?? TestCalculator.Now;
        await AnalyticsData.ExecuteAsync(
            db,
            """
            INSERT INTO analytics.recompute_jobs (id, user_id, reason, from_date, to_date, algorithm_version, state, processed_count, created_at, updated_at)
            VALUES (@i, @u, @r, @f, @t, @v, @s, @p, @c, @c)
            """,
            ("i", id), ("u", userId), ("r", reason), ("f", from is null ? DBNull.Value : ApiData.D(from)), ("t", to is null ? DBNull.Value : ApiData.D(to)),
            ("v", version), ("s", state), ("p", processed), ("c", created));
        return id;
    }

    public static string Interval(JobDetail job) =>
        $"{job.Reason} {job.From?.ToString("yyyy-MM-dd") ?? "*"}..{job.To?.ToString("yyyy-MM-dd") ?? "*"} {job.State}";

    /// <summary>Metriche di tutte le attivita' dell'utente per id esterno (senza identificativi e istante di calcolo: confrontabili tra utenti).</summary>
    public static async Task<IReadOnlyDictionary<string, MetricsRow>> AllMetricsAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT a.external_id, m.algorithm_version, m.computed_at, m.day, m.sport, m.tss, m.tss_method, m.normalized_power,
                   m.intensity_factor, m.pace_per_100m, m.vo2max_sample, m.vo2max_method, m.energy_kj, m.energy_method,
                   m.zone_seconds::text, m.omitted::text, m.anomalies::text
            FROM analytics.activity_metrics m JOIN analytics.activities a ON a.id = m.activity_id
            WHERE a.user_id = @u
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new Dictionary<string, MetricsRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            double? D(int i) => reader.IsDBNull(i) ? null : reader.GetDouble(i);
            string? S(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            rows[reader.GetString(0)] = new MetricsRow(
                Guid.Empty, userId, reader.GetInt32(1), DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc), reader.GetFieldValue<DateOnly>(3),
                reader.GetString(4), D(5), S(6), D(7), D(8), D(9), D(10), S(11), D(12), S(13), reader.GetString(14), reader.GetString(15), reader.GetString(16));
        }

        return rows;
    }

    /// <summary>Record di tutte le attivita' dell'utente come <c>idEsterno|kind|finestra</c> -> valore.</summary>
    public static async Task<IReadOnlyDictionary<string, double>> AllBestEffortsAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT a.external_id, b.kind, b.window_key, b.value
            FROM analytics.best_efforts b JOIN analytics.activities a ON a.id = b.activity_id WHERE a.user_id = @u
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new Dictionary<string, double>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}", reader.GetDouble(3));
        }

        return rows;
    }

    /// <summary>
    /// Stato finale delle proposte di soglia dell'utente, senza identificativi, istanti e dati di base (che nominano le attivita'):
    /// <c>tipo|valore|confidenza|stato</c>, ordinate. Due utenti con lo stesso storico e profilo finale devono dare lo stesso elenco.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ProposalSummaryAsync(TimescaleFixture db, Guid userId)
    {
        var rows = new List<string>();
        foreach (var kind in new[] { ProposalKinds.Ftp, ProposalKinds.HeartRateMax })
        {
            rows.AddRange((await MetricsData.ProposalsAsync(db, userId, kind)).Select(p => $"{p.Kind}|{p.Value:0.###}|{p.Confidence}|{p.Status}"));
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    /// <summary>Numero di righe di <c>best_efforts</c> dell'utente.</summary>
    public static Task<long> BestEffortCountAsync(TimescaleFixture db, Guid userId) =>
        AnalyticsData.ScalarAsync<long>(db, "SELECT count(*) FROM analytics.best_efforts WHERE user_id = @u", ("u", userId));

    /// <summary>Istanti <c>last_event_at</c> e lapidi dell'utente: il ricalcolo non deve cambiarli (DEC-002).</summary>
    public static async Task<IReadOnlyList<string>> EventClockAsync(TimescaleFixture db, Guid userId)
    {
        await using var connection = new NpgsqlConnection(db.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT 'a|' || external_id || '|' || to_char(last_event_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') FROM analytics.activities WHERE user_id = @u
            UNION ALL
            SELECT 't|' || external_id || '|' || to_char(deleted_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') FROM analytics.activity_tombstones WHERE user_id = @u
            ORDER BY 1
            """,
            connection);
        command.Parameters.AddWithValue("u", userId);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    /// <summary>Quante sessioni dell'applicazione attendono un blocco (consultivo o di riga).</summary>
    public static Task<long> LockWaitersAsync(TimescaleFixture db) =>
        AnalyticsData.ScalarAsync<long>(db, "SELECT count(*) FROM pg_stat_activity WHERE usename = 'analytics_svc' AND wait_event_type = 'Lock'");

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string description, int seconds = 15)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"Condizione non raggiunta entro {seconds} s: {description}");
    }
}

/// <summary>
/// Attivita' sintetiche deterministiche per i test del ricalcolo (nessun dato reale): bici con potenza e FC, corsa con velocita' e FC, nuoto con
/// velocita'. L'indice decide sport, giorno (UTC, dal 1 gennaio 2026), ora e valori; alcune attivita' hanno lo stesso istante di inizio (prova
/// dell'ordine per identificativo del cursore).
/// </summary>
internal static class Synthetic
{
    public const string Source = "file";

    public static readonly DateOnly FirstDay = new(2026, 1, 1);

    public static string ExternalId(int index) => $"syn-{index:D4}";

    public static DateTimeOffset StartOf(int index)
    {
        // Le attivita' 10..13 iniziano tutte allo stesso istante; le altre due al giorno (mattina e sera).
        var slot = index is >= 10 and <= 13 ? 10 : index;
        return new DateTimeOffset(FirstDay.AddDays(slot / 2).ToDateTime(new TimeOnly(slot % 2 == 0 ? 6 : 18, 0)), TimeSpan.Zero);
    }

    public static ActivitySnapshot Activity(int index, int points = 300)
    {
        var sport = (index % 3) switch { 0 => Sport.Ride, 1 => Sport.Run, _ => Sport.Swim };
        var seed = index * 7;
        var stream = sport switch
        {
            Sport.Ride => Streams.Build(points, power: i => 150 + (i * 7 + seed) % 100, heartRate: i => 120 + (i + seed) % 40),
            Sport.Run => Streams.Build(points, speed: i => 3 + ((i + seed) % 10) * 0.1, heartRate: i => 130 + (i + seed) % 40),
            _ => Streams.Build(points, speed: i => 0.9 + ((i + seed) % 7) * 0.02, heartRate: i => 110 + (i + seed) % 30),
        };
        var distance = sport == Sport.Ride ? 5000 : sport == Sport.Run ? 900 : 270;
        return Streams.Activity(ExternalId(index), sport, stream, StartOf(index), distance, moving: points - 1, source: Source);
    }

    /// <summary>Salva <paramref name="count"/> attivita' come farebbe il consumatore (una transazione per evento), con la versione e l'orologio indicati.</summary>
    public static async Task SeedAsync(TimescaleFixture db, Guid userId, int count, int version = 1, TimeProvider? clock = null, int firstIndex = 0)
    {
        for (var i = firstIndex; i < firstIndex + count; i++)
        {
            await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(userId, Activity(i), T0.AddSeconds(i + 1))), version, clock);
        }
    }

    /// <summary>Profilo di base: FTP 200 W e le altre soglie tonde, valido da una data lontana.</summary>
    public static Task BaseProfileAsync(TimescaleFixture db, Guid userId) => MetricsData.SetFullProfileAsync(db, userId);
}

/// <summary>
/// Conta ogni inserimento di una riga di <c>activity_metrics</c> dell'utente (cioe' ogni calcolo confermato) con un trigger: l'inserimento
/// nella tabella di controllo e' nella stessa transazione, quindi un calcolo annullato non lascia traccia. Si toglie con <see cref="DisposeAsync"/>.
/// </summary>
internal sealed class ComputationAudit : IAsyncDisposable
{
    private readonly TimescaleFixture _db;
    private readonly string _suffix;

    private ComputationAudit(TimescaleFixture db, string suffix)
    {
        _db = db;
        _suffix = suffix;
    }

    public static async Task<ComputationAudit> StartAsync(TimescaleFixture db, params Guid[] users)
    {
        await MigratedDatabase.EnsureAsync(db);
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var list = string.Join(",", users.Select(u => $"'{u}'::uuid"));
        await AnalyticsData.ExecuteAsync(
            db,
            $"""
            CREATE TABLE public.audit_{suffix} (activity_id uuid NOT NULL);
            GRANT ALL ON public.audit_{suffix} TO PUBLIC;
            CREATE FUNCTION public.audit_fn_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.user_id IN ({list}) THEN INSERT INTO public.audit_{suffix} VALUES (NEW.activity_id); END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER audit_trg_{suffix} AFTER INSERT ON analytics.activity_metrics FOR EACH ROW EXECUTE FUNCTION public.audit_fn_{suffix}();
            """);
        return new ComputationAudit(db, suffix);
    }

    /// <summary>Calcoli confermati dall'avvio del controllo (azzerabile con <see cref="ResetAsync"/>).</summary>
    public Task<long> CountAsync() => AnalyticsData.ScalarAsync<long>(_db, $"SELECT count(*) FROM public.audit_{_suffix}");

    /// <summary>Attivita' calcolate piu' di una volta dall'ultimo azzeramento.</summary>
    public Task<long> RepeatedAsync() =>
        AnalyticsData.ScalarAsync<long>(_db, $"SELECT count(*) FROM (SELECT activity_id FROM public.audit_{_suffix} GROUP BY activity_id HAVING count(*) > 1) t");

    public Task ResetAsync() => AnalyticsData.ExecuteAsync(_db, $"TRUNCATE public.audit_{_suffix}");

    public async ValueTask DisposeAsync() =>
        await AnalyticsData.ExecuteAsync(
            _db,
            $"""
            DROP TRIGGER IF EXISTS audit_trg_{_suffix} ON analytics.activity_metrics;
            DROP FUNCTION IF EXISTS public.audit_fn_{_suffix}();
            DROP TABLE IF EXISTS public.audit_{_suffix};
            """);
}

/// <summary>Fa fallire il calcolo di una sola attivita' (trigger sulle metriche che solleva un errore con un testo sentinella).</summary>
internal sealed class PoisonedActivity : IAsyncDisposable
{
    private readonly TimescaleFixture _db;
    private readonly string _suffix;

    private PoisonedActivity(TimescaleFixture db, string suffix)
    {
        _db = db;
        _suffix = suffix;
    }

    /// <param name="errorCode">SQLSTATE dell'errore: predefinito <c>P0001</c> (errore dell'attivita'); <c>40001</c> o <c>57P01</c> sono guasti dell'infrastruttura.</param>
    public static async Task<PoisonedActivity> StartAsync(TimescaleFixture db, Guid userId, string externalId, string errorCode = "P0001")
    {
        await MigratedDatabase.EnsureAsync(db);
        var suffix = Guid.NewGuid().ToString("N")[..12];
        await AnalyticsData.ExecuteAsync(
            db,
            $"""
            CREATE FUNCTION public.poison_fn_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.user_id = '{userId}'::uuid AND EXISTS (SELECT 1 FROM analytics.activities a WHERE a.id = NEW.activity_id AND a.external_id = '{externalId}') THEN
                    RAISE EXCEPTION '{SnapshotEvents.Marker}' USING ERRCODE = '{errorCode}';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER poison_trg_{suffix} BEFORE INSERT ON analytics.activity_metrics FOR EACH ROW EXECUTE FUNCTION public.poison_fn_{suffix}();
            """);
        return new PoisonedActivity(db, suffix);
    }

    public async ValueTask DisposeAsync() =>
        await AnalyticsData.ExecuteAsync(
            _db,
            $"""
            DROP TRIGGER IF EXISTS poison_trg_{_suffix} ON analytics.activity_metrics;
            DROP FUNCTION IF EXISTS public.poison_fn_{_suffix}();
            """);
}

/// <summary>
/// Cancello per i test del servizio vero: dopo che il lavoro ha confermato <paramref name="stopAfter"/> attivita' segnala <see cref="Reached"/> e
/// resta fermo (senza tenere blocchi: e' dopo il commit) finche' il token non si annulla, cioe' all'arresto dell'host.
/// </summary>
internal sealed class GateProbe(int stopAfter) : IRecomputeProbe
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => _reached.Task;

    public async Task AfterActivityAsync(Guid jobId, int processedInJob, CancellationToken ct)
    {
        if (processedInJob < stopAfter)
        {
            return;
        }

        _reached.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
    }
}

/// <summary>
/// Ferma la presa di un lavoro dell'utente DOPO la fusione e PRIMA del commit: un trigger sull'aggiornamento a <c>running</c> attende un blocco
/// consultivo che il test tiene. Nel frattempo il test puo' inserire righe (come farebbero le API) e poi rilasciare il blocco.
/// </summary>
internal sealed class ClaimPause : IAsyncDisposable
{
    private readonly TimescaleFixture _db;
    private readonly string _suffix;
    private readonly NpgsqlConnection _holder;
    private readonly long _key;

    private ClaimPause(TimescaleFixture db, string suffix, NpgsqlConnection holder, long key)
    {
        _db = db;
        _suffix = suffix;
        _holder = holder;
        _key = key;
    }

    public static async Task<ClaimPause> StartAsync(TimescaleFixture db, Guid userId)
    {
        await MigratedDatabase.EnsureAsync(db);
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var key = Random.Shared.NextInt64(1_000_000, long.MaxValue / 2);
        await AnalyticsData.ExecuteAsync(
            db,
            $"""
            CREATE FUNCTION public.pause_fn_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock({key});
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause_trg_{suffix} BEFORE UPDATE ON analytics.recompute_jobs FOR EACH ROW
                WHEN (OLD.state = 'queued' AND NEW.state = 'running' AND NEW.user_id = '{userId}'::uuid) EXECUTE FUNCTION public.pause_fn_{suffix}();
            """);
        var holder = new NpgsqlConnection(db.AdminConnectionString);
        await holder.OpenAsync();
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_lock({key})", holder))
        {
            await command.ExecuteScalarAsync();
        }

        return new ClaimPause(db, suffix, holder, key);
    }

    /// <summary>Lascia proseguire le prese in attesa.</summary>
    public async Task ReleaseAsync()
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({_key})", _holder);
        await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _holder.DisposeAsync();   // chiudendo la sessione il blocco cade
        await AnalyticsData.ExecuteAsync(
            _db,
            $"""
            DROP TRIGGER IF EXISTS pause_trg_{_suffix} ON analytics.recompute_jobs;
            DROP FUNCTION IF EXISTS public.pause_fn_{_suffix}();
            """);
    }
}
