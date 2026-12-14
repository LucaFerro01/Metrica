using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Metrica.Messaging;

/// <summary>
/// Lettura e validazione delle opzioni dei consumatori durevoli, uguale per tutti i servizi: sezione
/// <c>Consumers:&lt;Nome&gt;</c> con le sole chiavi <c>MaxDeliver</c>, <c>AckWaitSeconds</c> e <c>BackoffMilliseconds:N</c>.
/// Nome del durevole, subject e concorrenza non sono configurabili; una chiave sconosciuta (un refuso) o un valore non valido
/// fanno fallire l'avvio con un messaggio che nomina la chiave: mai ignorati in silenzio.
/// </summary>
public static class ConsumerSettings
{
    public const int DefaultMaxDeliver = 5;

    public const int MaxMaxDeliver = 100;

    public const int MaxAckWaitSeconds = 86_400;

    public const int MaxBackoffMilliseconds = 3_600_000;

    public const int MaxBackoffSteps = 10;

    /// <summary>Chiave del numero massimo di consegne.</summary>
    public const string MaxDeliverKey = "MaxDeliver";

    /// <summary>Chiave dell'attesa dell'ack, in secondi.</summary>
    public const string AckWaitKey = "AckWaitSeconds";

    /// <summary>Chiave dell'elenco delle attese tra i tentativi, in millisecondi (<c>BackoffMilliseconds:N</c>).</summary>
    public const string BackoffKey = "BackoffMilliseconds";

    private static readonly string[] AllowedKeys = [MaxDeliverKey, AckWaitKey, BackoffKey];

    private static readonly TimeSpan[] DefaultBackoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    /// <summary>
    /// Costruisce le opzioni dai valori predefiniti e dalla sezione <paramref name="sectionName"/>. <paramref name="defaultAckWaitSeconds"/> e'
    /// il valore predefinito di <c>AckWait</c> del consumatore (usato se la sezione non ha <c>AckWaitSeconds</c>): ogni consumatore ha il suo.
    /// </summary>
    /// <exception cref="InvalidOperationException">Chiave sconosciuta o valore non valido (il messaggio nomina la chiave).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="defaultAckWaitSeconds"/> fuori da 1..<see cref="MaxAckWaitSeconds"/>.</exception>
    public static ConsumerOptions Create(
        IConfiguration configuration, string sectionName, string durableName, string filterSubject, int defaultAckWaitSeconds)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentOutOfRangeException.ThrowIfLessThan(defaultAckWaitSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(defaultAckWaitSeconds, MaxAckWaitSeconds);
        var section = configuration.GetSection(sectionName);

        foreach (var child in section.GetChildren())
        {
            if (!AllowedKeys.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Chiave di configurazione sconosciuta '{sectionName}:{child.Key}': ammesse {string.Join(", ", AllowedKeys)} "
                    + "(nome del consumatore, subject e concorrenza non sono configurabili).");
            }
        }

        // Gli estremi ammessi qui sono dentro quelli che AddEventConsumer verifica (un test lo prova): niente sorprese piu' tardi.
        return new ConsumerOptions
        {
            DurableName = durableName,
            FilterSubject = filterSubject,
            MaxDeliver = ReadInt(section, sectionName, MaxDeliverKey, DefaultMaxDeliver, 1, MaxMaxDeliver),
            AckWait = TimeSpan.FromSeconds(ReadInt(section, sectionName, AckWaitKey, defaultAckWaitSeconds, 1, MaxAckWaitSeconds)),
            Backoff = ReadBackoff(section, sectionName),
            MaxConcurrency = 1,
        };
    }

    private static int ReadInt(IConfigurationSection section, string sectionName, string key, int defaultValue, int min, int max)
    {
        var value = section[key];
        return value is null ? defaultValue : ParseInt(value, $"{sectionName}:{key}", min, max);
    }

    private static TimeSpan[] ReadBackoff(IConfigurationSection section, string sectionName)
    {
        var list = section.GetSection(BackoffKey);
        var name = $"{sectionName}:{BackoffKey}";
        // ConfigurationManager (host reale) restituisce "" e non null per una sezione che ha figli.
        if (!string.IsNullOrEmpty(list.Value))
        {
            throw new InvalidOperationException(
                $"'{name}' deve essere un elenco ('{name}:0', '{name}:1', ...) di attese in millisecondi, non un valore singolo.");
        }

        var steps = list.GetChildren().ToArray();
        if (steps.Length == 0)
        {
            return [.. DefaultBackoff];
        }

        if (steps.Length > MaxBackoffSteps)
        {
            throw new InvalidOperationException($"'{name}' ha {steps.Length} attese: al massimo {MaxBackoffSteps}.");
        }

        return [.. steps.Select(step =>
        {
            if (!int.TryParse(step.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                throw new InvalidOperationException($"'{name}:{step.Key}': le voci dell'elenco si numerano con indici interi (0, 1, ...).");
            }

            return TimeSpan.FromMilliseconds(ParseInt(step.Value, $"{name}:{step.Key}", 1, MaxBackoffMilliseconds));
        })];
    }

    private static int ParseInt(string? value, string key, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
        {
            throw new InvalidOperationException($"'{key}' deve essere un numero intero tra {min} e {max}.");
        }

        return number;
    }
}
