using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Metrica.Messaging.Tests;

/// <summary>
/// Opzioni dei consumatori condivise (<see cref="ConsumerSettings"/>): chiavi ammesse, valori predefiniti (AckWait per consumatore),
/// override, chiavi sconosciute e valori non validi rifiutati con un messaggio che nomina la chiave. Nessun container.
/// </summary>
[Trait("Category", "Consumer")]
public sealed class ConsumerSettingsTests
{
    private const string Section = "Consumers:Sample";
    private const string Durable = "sample-durable";
    private const string Subject = "sample.subject";

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => $"{Section}:{v.Key}", v => v.Value))
            .Build();

    private static ConsumerOptions Create(IConfiguration configuration, int defaultAckWaitSeconds = 60) =>
        ConsumerSettings.Create(configuration, Section, Durable, Subject, defaultAckWaitSeconds);

    [Fact]
    public void Defaults_AreTheDocumentedOnes()
    {
        var options = Create(new ConfigurationBuilder().Build());

        Assert.Equal(Durable, options.DurableName);
        Assert.Equal(Subject, options.FilterSubject);
        Assert.Equal(5, options.MaxDeliver);
        Assert.Equal(TimeSpan.FromSeconds(60), options.AckWait);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], options.Backoff);
        Assert.Equal(1, options.MaxConcurrency);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    [InlineData(1)]
    public void TheDefaultAckWait_IsPerConsumer(int seconds)
    {
        var options = Create(new ConfigurationBuilder().Build(), seconds);

        Assert.Equal(TimeSpan.FromSeconds(seconds), options.AckWait);
    }

    [Fact]
    public void AnAckWaitOverride_WinsOverTheConsumerDefault()
    {
        var options = Create(Config(("AckWaitSeconds", "7")), defaultAckWaitSeconds: 120);

        Assert.Equal(TimeSpan.FromSeconds(7), options.AckWait);
    }

    [Fact]
    public void Overrides_AreApplied_AndNameAndFilterAreNotConfigurable()
    {
        var options = Create(Config(("MaxDeliver", "2"), ("AckWaitSeconds", "7"), ("BackoffMilliseconds:0", "50"), ("BackoffMilliseconds:1", "150")));

        Assert.Equal(2, options.MaxDeliver);
        Assert.Equal(TimeSpan.FromSeconds(7), options.AckWait);
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150)], options.Backoff);
        Assert.Equal(Durable, options.DurableName);
        Assert.Equal(Subject, options.FilterSubject);
    }

    [Fact]
    public void ABackoffOverride_ReplacesTheDefaultBackoff_InsteadOfBeingAppendedToIt()
    {
        var options = Create(Config(("BackoffMilliseconds:0", "50")));

        Assert.Equal([TimeSpan.FromMilliseconds(50)], options.Backoff);
    }

    [Fact]
    public void AnotherSection_DoesNotLeakIn()
    {
        var other = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Consumers:Other:MaxDeliver"] = "2" })
            .Build();

        Assert.Equal(5, Create(other).MaxDeliver);
    }

    [Theory]
    [InlineData("MaxDeliver", "0", "MaxDeliver")]
    [InlineData("MaxDeliver", "-3", "MaxDeliver")]
    [InlineData("MaxDeliver", "abc", "MaxDeliver")]
    [InlineData("MaxDeliver", "", "MaxDeliver")]
    [InlineData("MaxDeliver", "2.5", "MaxDeliver")]
    [InlineData("MaxDeliver", "101", "MaxDeliver")]
    [InlineData("AckWaitSeconds", "0", "AckWaitSeconds")]
    [InlineData("AckWaitSeconds", "-1", "AckWaitSeconds")]
    [InlineData("AckWaitSeconds", "tanto", "AckWaitSeconds")]
    [InlineData("AckWaitSeconds", "86401", "AckWaitSeconds")]
    [InlineData("BackoffMilliseconds:0", "0", "BackoffMilliseconds")]
    [InlineData("BackoffMilliseconds:0", "-5", "BackoffMilliseconds")]
    [InlineData("BackoffMilliseconds:0", "1s", "BackoffMilliseconds")]
    [InlineData("BackoffMilliseconds:0", "", "BackoffMilliseconds")]
    [InlineData("BackoffMilliseconds:0", "3600001", "BackoffMilliseconds")]
    [InlineData("BackoffMillis", "50", "BackoffMillis")]   // chiave sconosciuta (refuso): mai ignorata in silenzio
    [InlineData("DurableName", "altro", "DurableName")]    // il nome non e' configurabile
    [InlineData("MaxConcurrency", "4", "MaxConcurrency")]
    [InlineData("FilterSubject", "x.y", "FilterSubject")]
    [InlineData("Backoff", "50", "Backoff")]
    public void InvalidValuesAndUnknownKeys_Fail_WithAMessageNamingTheKey(string key, string value, string expectedInMessage)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Create(Config((key, value))));

        Assert.Contains(Section, error.Message, StringComparison.Ordinal);
        Assert.Contains(expectedInMessage, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASingleBackoffValueInsteadOfAList_Fails()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Create(Config(("BackoffMilliseconds", "50"))));

        Assert.Contains("BackoffMilliseconds", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BackoffEntriesWithNonIntegerIndexes_Fail()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Create(Config(("BackoffMilliseconds:uno", "50"))));

        Assert.Contains("BackoffMilliseconds:uno", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TooManyBackoffSteps_Fail_AndTheMaximumIsAccepted()
    {
        var tooMany = Enumerable.Range(0, ConsumerSettings.MaxBackoffSteps + 1).Select(i => ($"BackoffMilliseconds:{i}", (string?)"100")).ToArray();
        var maximum = tooMany.Take(ConsumerSettings.MaxBackoffSteps).ToArray();

        var error = Assert.Throws<InvalidOperationException>(() => Create(Config(tooMany)));

        Assert.Contains("BackoffMilliseconds", error.Message, StringComparison.Ordinal);
        Assert.Equal(ConsumerSettings.MaxBackoffSteps, Create(Config(maximum)).Backoff.Length);
    }

    [Fact]
    public void TheConsumerDefaultAckWait_MustBeWithinTheAllowedRange()
    {
        var empty = new ConfigurationBuilder().Build();

        Assert.Throws<ArgumentOutOfRangeException>(() => Create(empty, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(empty, ConsumerSettings.MaxAckWaitSeconds + 1));
    }

    [Fact]
    public void ExtremeValidOptions_AreAcceptedByTheMessagingValidation()
    {
        // Gli estremi ammessi qui devono essere accettati anche da AddEventConsumer: niente sorprese piu' tardi.
        var options = Create(Config(
            ("MaxDeliver", ConsumerSettings.MaxMaxDeliver.ToString()),
            ("AckWaitSeconds", ConsumerSettings.MaxAckWaitSeconds.ToString()),
            ("BackoffMilliseconds:0", "1"),
            ("BackoffMilliseconds:1", ConsumerSettings.MaxBackoffMilliseconds.ToString())));

        new ServiceCollection().AddEventConsumer<TestDbContext, TestPayload, TestHandler>(options);
    }
}
