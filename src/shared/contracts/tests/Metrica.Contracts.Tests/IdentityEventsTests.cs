using System.Text.Json;
using Xunit;

namespace Metrica.Contracts.Tests;

public sealed class IdentityEventsTests
{
    private static readonly Guid EventId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid CorrelationId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset Now = new(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);

    private static EventEnvelope<T> Envelope<T>(string type, T data) =>
        new(EventId, type, 1, Now, UserId, CorrelationId, data);

    private static JsonElement DataOf<T>(string type, T data)
    {
        var json = JsonSerializer.Serialize(Envelope(type, data), ContractJson.Options);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").Clone();
    }

    [Fact]
    public void UserRegistered_SerializesOnlyMethod_InCamelCase()
    {
        var data = DataOf(EventNames.UserRegistered, new UserRegistered(RegistrationMethods.Password));

        Assert.Equal(["method"], data.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("password", data.GetProperty("method").GetString());
    }

    [Fact]
    public void ConnectionLinked_SerializesOnlyProvider_InCamelCase()
    {
        var data = DataOf(EventNames.ConnectionLinked, new ConnectionLinked(ConnectionProviders.Strava));

        Assert.Equal(["provider"], data.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("strava", data.GetProperty("provider").GetString());
    }

    [Fact]
    public void ConnectionRevoked_SerializesOnlyProvider_InCamelCase()
    {
        var data = DataOf(EventNames.ConnectionRevoked, new ConnectionRevoked(ConnectionProviders.Strava));

        Assert.Equal(["provider"], data.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("strava", data.GetProperty("provider").GetString());
    }

    [Fact]
    public void Envelopes_RoundTrip_WithVersionOneAndUserId()
    {
        var registered = Envelope(EventNames.UserRegistered, new UserRegistered(RegistrationMethods.Strava));
        var linked = Envelope(EventNames.ConnectionLinked, new ConnectionLinked(ConnectionProviders.Strava));
        var revoked = Envelope(EventNames.ConnectionRevoked, new ConnectionRevoked(ConnectionProviders.Strava));

        var r1 = JsonSerializer.Deserialize<EventEnvelope<UserRegistered>>(
            JsonSerializer.Serialize(registered, ContractJson.Options), ContractJson.Options);
        var r2 = JsonSerializer.Deserialize<EventEnvelope<ConnectionLinked>>(
            JsonSerializer.Serialize(linked, ContractJson.Options), ContractJson.Options);
        var r3 = JsonSerializer.Deserialize<EventEnvelope<ConnectionRevoked>>(
            JsonSerializer.Serialize(revoked, ContractJson.Options), ContractJson.Options);

        Assert.NotNull(r1);
        Assert.NotNull(r2);
        Assert.NotNull(r3);
        Assert.Equal(registered, r1);
        Assert.Equal(linked, r2);
        Assert.Equal(revoked, r3);
        Assert.All([r1.Version, r2.Version, r3.Version], v => Assert.Equal(1, v));
        Assert.All([r1.UserId, r2.UserId, r3.UserId], u => Assert.Equal(UserId, u));
    }

    [Fact]
    public void Constants_HaveExpectedValues()
    {
        Assert.Equal("UserRegistered", EventNames.UserRegistered);
        Assert.Equal("ConnectionLinked", EventNames.ConnectionLinked);
        Assert.Equal("ConnectionRevoked", EventNames.ConnectionRevoked);
        Assert.Equal("identity.user.registered", EventNames.UserRegisteredSubject);
        Assert.Equal("identity.connection.linked", EventNames.ConnectionLinkedSubject);
        Assert.Equal("identity.connection.revoked", EventNames.ConnectionRevokedSubject);
        Assert.Equal("password", RegistrationMethods.Password);
        Assert.Equal("strava", RegistrationMethods.Strava);
        Assert.Equal("strava", ConnectionProviders.Strava);
    }

    [Theory]
    [InlineData(EventNames.UserRegisteredSubject)]
    [InlineData(EventNames.ConnectionLinkedSubject)]
    [InlineData(EventNames.ConnectionRevokedSubject)]
    public void Subjects_AreAcceptedByTheOutboxRule_AndCoveredByEventsStreamOnly(string subject)
    {
        Assert.True(StartsWithAllowedPrefix(subject), $"'{subject}' non e' accettato da IOutbox.Add");
        Assert.Contains(EventNames.EventsStreamSubjects, p => Matches(p, subject));
        Assert.DoesNotContain(EventNames.DlqStreamSubjects, p => Matches(p, subject));
        Assert.StartsWith("identity.", subject);
        Assert.Equal(3, subject.Split('.').Length);
    }

    [Fact]
    public void Subjects_AreDistinct()
    {
        string[] subjects =
        [
            EventNames.UserRegisteredSubject,
            EventNames.ConnectionLinkedSubject,
            EventNames.ConnectionRevokedSubject,
            EventNames.ActivityImportedSubject,
        ];

        Assert.Equal(subjects.Length, subjects.Distinct().Count());
    }

    [Fact]
    public void ApiAudiences_AreConstantAndDistinct()
    {
        Assert.Equal("metrica-ingestion", ApiAudiences.Ingestion);
        Assert.Equal("metrica-activities", ApiAudiences.Activities);
        Assert.Equal("metrica-identity", ApiAudiences.Identity);
        Assert.Equal("metrica-analytics", ApiAudiences.Analytics);
        Assert.Equal(4, new[] { ApiAudiences.Ingestion, ApiAudiences.Activities, ApiAudiences.Identity, ApiAudiences.Analytics }.Distinct().Count());
    }

    // Stessa regola di Outbox.Add in Metrica.Messaging: prefisso di un pattern "x.>" seguito da almeno un carattere.
    private static bool StartsWithAllowedPrefix(string subject) =>
        EventNames.EventsStreamSubjects.Any(pattern =>
        {
            var prefix = pattern.TrimEnd('>');
            return subject.Length > prefix.Length && subject.StartsWith(prefix, StringComparison.Ordinal);
        });

    // Matching minimale dei wildcard NATS: '*' = un token, '>' = uno o piu' token finali.
    private static bool Matches(string pattern, string subject)
    {
        var p = pattern.Split('.');
        var s = subject.Split('.');
        for (var i = 0; i < p.Length; i++)
        {
            if (p[i] == ">")
            {
                return s.Length > i;
            }

            if (i >= s.Length)
            {
                return false;
            }

            if (p[i] != "*" && p[i] != s[i])
            {
                return false;
            }
        }

        return p.Length == s.Length;
    }
}
