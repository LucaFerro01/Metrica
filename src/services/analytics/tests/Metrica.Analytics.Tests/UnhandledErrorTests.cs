using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Gestore globale delle eccezioni (REQ-009, REQ-026): un valore non serializzabile salvato nel database (un NaN in <c>energy_kj</c> o in
/// <c>best_efforts</c>, che l'API non scrive mai ma una modifica diretta del database puo' produrre) fa fallire la serializzazione della
/// risposta; il client riceve SEMPRE lo stesso 500 fisso, senza dettagli ne' stack, e il log contiene il solo tipo dell'eccezione.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class UnhandledErrorTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset ApiNow = new(2026, 9, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ASerializationFailure_IsAFixedInternalError_WithNoDetailsAndNoStack_AndTheLogHasOnlyTheExceptionType()
    {
        await MigratedDatabase.EnsureAsync(db);
        var logs = new CapturingLoggerProvider();
        var user = Guid.NewGuid();
        var activity = await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", 123.4567, energyKj: double.NaN, energyMethod: "keytel-hr");
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow, logs, traceLogs: true);

        var response = await rig.GetAsync(user, $"/activities/{activity}/metrics");

        Assert.Equal(500, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("internal-error", response.ProblemCode);
        var json = response.Json;
        Assert.Equal("Errore interno", json.GetProperty("title").GetString());
        Assert.Equal(500, json.GetProperty("status").GetInt32());
        // Solo i campi fissi del problema: nessuna eccezione, nessuno stack, nessun dato.
        Assert.All(json.EnumerateObject().Select(p => p.Name), name => Assert.Contains(name, new[] { "type", "title", "status", "detail", "traceId" }));
        Assert.DoesNotContain("   at ", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(user.ToString(), response.Body, StringComparison.Ordinal);

        // Le altre richieste continuano a funzionare (nessuno stato rotto dall'errore).
        Assert.Equal(404, (await rig.GetAsync(user, $"/activities/{Guid.NewGuid()}/metrics")).Code);

        var messages = logs.Messages.ToArray();
        Assert.Contains(messages, m => m.Contains("Eccezione non gestita", StringComparison.Ordinal) && m.Contains("System.ArgumentException", StringComparison.Ordinal));
        var all = string.Join('\n', messages.Where(m => !m.Contains("DbCommand", StringComparison.Ordinal)));
        foreach (var forbidden in new[] { "123.4567", user.ToString(), user.ToString("N"), activity.ToString(), "   at ", "NaN" })
        {
            Assert.DoesNotContain(forbidden, all, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheFixedErrorIsTheSameForAnyFailure_AndNeverRevealsWhichOneHappened()
    {
        await MigratedDatabase.EnsureAsync(db);
        var user = Guid.NewGuid();
        var a = await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", 10, energyKj: double.NaN, energyMethod: "keytel-hr");
        var b = await ReadSeed.ActivityAsync(db, user, "2026-08-02T08:00:00Z", "run", 10, vo2max: double.PositiveInfinity, vo2maxMethod: "acsm-run");
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        var first = await rig.GetAsync(user, $"/activities/{a}/metrics");
        var second = await rig.GetAsync(user, $"/activities/{b}/metrics");

        Assert.Equal(500, first.Code);
        Assert.Equal(500, second.Code);
        Assert.Equal(first.Stable, second.Stable);
    }

    [Fact]
    public async Task AnUnauthenticatedRequest_IsStill401_NotAnInternalError()
    {
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);

        Assert.Equal(401, (await rig.GetAsync(null, $"/activities/{Guid.NewGuid()}/metrics")).Code);
    }

    /// <summary>Un logger che conserva livello e messaggio formattato (senza eccezione: e' quello che il gestore decide di scrivere).</summary>
    private sealed class LevelLogger : ILogger<UnhandledErrorMiddleware>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception) + (exception is null ? string.Empty : " [eccezione allegata]")));
    }

    private static async Task<(DefaultHttpContext Context, LevelLogger Log)> RunAsync(Exception thrown)
    {
        var log = new LevelLogger();
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        var middleware = new UnhandledErrorMiddleware(_ => throw thrown, log);
        await middleware.InvokeAsync(context);
        return (context, log);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(408)]
    [InlineData(413)]
    public async Task ABadHttpRequestFromKestrel_KeepsItsOwnStatus_AndIsNotLoggedAsAnError(int status)
    {
        var (context, log) = await RunAsync(new BadHttpRequestException("corpo troncato", status));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task TheLog_HasTheTypeOfTheExceptionAndOfItsInnermostCause_AndNeverTheMessages()
    {
        const string Secret = "valore-riservato-71.4731";
        var (context, log) = await RunAsync(new DbUpdateException("salvataggio " + Secret, new InvalidOperationException("causa " + Secret)));

        Assert.Equal(500, context.Response.StatusCode);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("Eccezione non gestita", entry.Message, StringComparison.Ordinal);
        Assert.Contains("Microsoft.EntityFrameworkCore.DbUpdateException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("causa System.InvalidOperationException", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, entry.Message, StringComparison.Ordinal);
    }
}
