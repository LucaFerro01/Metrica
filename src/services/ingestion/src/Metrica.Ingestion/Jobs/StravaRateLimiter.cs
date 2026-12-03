using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Metrica.Ingestion.Jobs;

/// <summary>Utilizzo dichiarato da Strava nelle intestazioni <c>X-RateLimit-Limit</c> e <c>X-RateLimit-Usage</c> (valori "15 minuti,giorno").</summary>
public readonly record struct StravaRateLimitHeaders(int Limit15Minutes, int LimitDay, int Usage15Minutes, int UsageDay)
{
    /// <summary>Legge le due intestazioni; <c>null</c> se mancano o non sono nella forma "a,b" di interi (limiti almeno 1, utilizzo non negativo).</summary>
    public static StravaRateLimitHeaders? Parse(string? limit, string? usage)
    {
        if (!TryPair(limit, out var limit15, out var limitDay) || !TryPair(usage, out var usage15, out var usageDay))
        {
            return null;
        }

        return limit15 < 1 || limitDay < 1 || usage15 < 0 || usageDay < 0
            ? null
            : new StravaRateLimitHeaders(limit15, limitDay, usage15, usageDay);
    }

    private static bool TryPair(string? value, out int first, out int second)
    {
        first = second = 0;
        var parts = value?.Split(',');
        return parts is { Length: 2 }
            && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out first)
            && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out second);
    }
}

/// <summary>
/// Limitatore condiviso delle richieste a Strava (DEC-008), basato sulla riga unica di <c>strava_rate_usage</c>: i limiti sono per
/// applicazione e lo stato sopravvive ai riavvii. I client di Strava chiamano <see cref="EnsureAvailableAsync"/> prima di ogni richiesta
/// e <see cref="RecordResponseAsync"/> dopo ogni risposta.
/// </summary>
/// <remarks>
/// <para>Le finestre sono quelle di Strava: 15 minuti allineati a :00, :15, :30, :45 UTC e giorno UTC. Alla lettura un utilizzo di una
/// finestra passata vale zero. Pausa: a limite raggiunto (dichiarato o contato) o su 429 si resta fermi fino al prossimo quarto d'ora,
/// o fino a mezzanotte UTC se e' esaurito il limite giornaliero.</para>
/// <para>Valori di ripiego: la riga nasce con <c>Strava:RateLimit:*</c>; da li' le intestazioni di Strava li sostituiscono. Senza
/// intestazioni ogni risposta conta come una richiesta. L'aggiornamento e' leggi-calcola-scrivi senza blocco: con piu' istanze il
/// conteggio puo' perdere un'unita', ma la riga si riallinea alla prima risposta con le intestazioni.</para>
/// </remarks>
public sealed class StravaRateLimiter(IngestionDbContext db, TimeProvider clock, IOptions<StravaOptions> options)
{
    /// <summary>Lancia <see cref="StravaRateLimitedException"/> se non si puo' fare una richiesta adesso.</summary>
    public async Task EnsureAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (await PauseEndAsync(cancellationToken) is { } resetAt)
        {
            throw new StravaRateLimitedException(resetAt);
        }
    }

    /// <summary>Fino a quando si resta fermi (<c>null</c>: nessuna pausa); serve anche a mostrare lo stato «in pausa».</summary>
    public Task<DateTimeOffset?> GetPausedUntilAsync(CancellationToken cancellationToken = default) => PauseEndAsync(cancellationToken);

    /// <summary>Registra una risposta di Strava: intestazioni lette (o <c>null</c>) ed esito 429.</summary>
    public async Task RecordResponseAsync(StravaRateLimitHeaders? headers, bool tooManyRequests, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var fallback = options.Value.RateLimit;

        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO ingestion.strava_rate_usage (id, window_start, usage_15min, limit_15min, usage_day, limit_day, paused_until, updated_at)
            VALUES ({StravaRateUsage.SingletonId}, {Floor15(now)}, 0, {fallback.Per15Minutes}, 0, {fallback.PerDay}, NULL, {now})
            ON CONFLICT (id) DO NOTHING
            """,
            cancellationToken);

        var row = await db.StravaRateUsages.AsNoTracking().SingleAsync(x => x.Id == StravaRateUsage.SingletonId, cancellationToken);
        Normalize(row, now);

        if (headers is { } h)
        {
            (row.Limit15Minutes, row.LimitDay, row.Usage15Minutes, row.UsageDay) = (h.Limit15Minutes, h.LimitDay, h.Usage15Minutes, h.UsageDay);
        }
        else
        {
            row.Usage15Minutes++;
            row.UsageDay++;
        }

        DateTimeOffset? pausedUntil = null;
        if (row.UsageDay >= row.LimitDay)
        {
            pausedUntil = NextMidnight(now);
        }
        else if (tooManyRequests || row.Usage15Minutes >= row.Limit15Minutes)
        {
            pausedUntil = NextQuarter(now);
        }

        await db.StravaRateUsages
            .Where(x => x.Id == StravaRateUsage.SingletonId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.WindowStart, row.WindowStart)
                    .SetProperty(x => x.Usage15Minutes, row.Usage15Minutes)
                    .SetProperty(x => x.Limit15Minutes, row.Limit15Minutes)
                    .SetProperty(x => x.UsageDay, row.UsageDay)
                    .SetProperty(x => x.LimitDay, row.LimitDay)
                    .SetProperty(x => x.PausedUntil, pausedUntil)
                    .SetProperty(x => x.UpdatedAt, now),
                cancellationToken);
    }

    private async Task<DateTimeOffset?> PauseEndAsync(CancellationToken cancellationToken)
    {
        var row = await db.StravaRateUsages.AsNoTracking().SingleOrDefaultAsync(x => x.Id == StravaRateUsage.SingletonId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        if (row.PausedUntil > now)
        {
            return row.PausedUntil;
        }

        Normalize(row, now);
        if (row.UsageDay >= row.LimitDay)
        {
            return NextMidnight(now);
        }

        return row.Usage15Minutes >= row.Limit15Minutes ? NextQuarter(now) : null;
    }

    /// <summary>Azzera l'utilizzo delle finestre finite (solo in memoria: la riga e' letta senza tracciamento).</summary>
    private static void Normalize(StravaRateUsage row, DateTimeOffset now)
    {
        var window = Floor15(now);
        if (row.WindowStart.UtcDateTime.Date < now.UtcDateTime.Date)
        {
            row.UsageDay = 0;
        }

        if (row.WindowStart < window)
        {
            row.Usage15Minutes = 0;
            row.WindowStart = window;
        }

        if (row.PausedUntil <= now)
        {
            row.PausedUntil = null;
        }
    }

    private static DateTimeOffset Floor15(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute / 15 * 15, 0, TimeSpan.Zero);
    }

    private static DateTimeOffset NextQuarter(DateTimeOffset now) => Floor15(now).AddMinutes(15);

    private static DateTimeOffset NextMidnight(DateTimeOffset now) =>
        new(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
}
