using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Contratto OpenAPI dei corpi delle richieste (il web genera i tipi dal documento): i campi obbligatori sono dichiarati
/// <c>required</c> e non nullabili, e le richieste a cui manca un campo continuano a ricevere l'errore di validazione
/// specifico (400 <c>invalid-email</c> e simili) e non un errore generico.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Accounts")]
public sealed class OpenApiContractTests(TimescaleFixture db, NatsFixture nats)
{
    public static TheoryData<string, string[]> RequiredFields => new()
    {
        { "RegisterRequest", ["email", "password", "displayName"] },
        { "LoginRequest", ["email", "password"] },
        { "UpdateProfileRequest", ["displayName"] },
        { "ChangePasswordRequest", ["currentPassword", "newPassword"] },
        { "AddCredentialsRequest", ["email", "password"] },
    };

    [Theory]
    [MemberData(nameof(RequiredFields))]
    public async Task RequestSchemas_DeclareTheirFieldsAsRequired_AndNotNullable(string schemaName, string[] fields)
    {
        await using var system = AccountsHarness.Start(db, nats);

        var document = (await system.Client.GetAsync("/openapi/v1.json")).Json();
        var schema = document.GetProperty("components").GetProperty("schemas").GetProperty(schemaName);

        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToHashSet();
        Assert.Equal(fields.ToHashSet(), required);
        foreach (var field in fields)
        {
            var type = schema.GetProperty("properties").GetProperty(field).GetProperty("type");
            var types = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Select(t => t.GetString()).ToList()
                : [type.GetString()];
            Assert.Equal(["string"], types);   // niente "null": il web genera `string`, non `string | null`
        }
    }

    [Fact]
    public async Task ResponseSchema_AndOperationIds_AreUnchanged()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var document = (await system.Client.GetAsync("/openapi/v1.json")).Json();

        var account = document.GetProperty("components").GetProperty("schemas").GetProperty("AccountResponse");
        Assert.Equal(
            new[] { "displayName", "email", "hasPassword", "id", "stravaLinked", "stravaStatus" },
            account.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            "RegisterAccount",
            document.GetProperty("paths").GetProperty("/account/register").GetProperty("post").GetProperty("operationId").GetString());
    }

    [Fact]
    public async Task AMissingRequiredField_StillGetsTheSpecificValidationError_NotAGenericOne()
    {
        await using var system = AccountsHarness.Start(db, nats);
        var account = await system.RegisterAsync();

        var register = await system.Client.NewSession().PostAsync("/account/register", new { password = Unique.Password(), displayName = "Nome" });
        var login = await system.Client.NewSession().PostAsync("/account/login", new { email = account.Email });
        var profile = await system.Client.PutAsync("/account/profile", new { });
        var password = await system.Client.PostAsync("/account/password", new { currentPassword = account.Password });

        Assert.Equal("urn:metrica:problem:invalid-email", register.ProblemType);
        Assert.Equal("urn:metrica:problem:invalid-credentials", login.ProblemType);
        Assert.Equal("urn:metrica:problem:invalid-display-name", profile.ProblemType);
        Assert.Equal("urn:metrica:problem:weak-password", password.ProblemType);
        Assert.All([register, login, profile, password], r => Assert.Equal(400, r.Code));
    }

    [Fact]
    public async Task ABodyThatIsNotJson_IsStillMalformedRequest()
    {
        await using var system = AccountsHarness.Start(db, nats);

        var reply = await system.Client.RawAsync(HttpMethod.Post, "/account/register", "{non json", "application/json");

        Assert.Equal(400, reply.Code);
        Assert.Equal("urn:metrica:problem:malformed-request", reply.ProblemType);
    }
}
