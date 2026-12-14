using System.Text.Json;
using System.Text.Json.Serialization;
using Metrica.Contracts;
using Metrica.ServiceDefaults;
using Metrica.TrainingPlan;

// Content root = cartella dell'assembly: appsettings*.json (Kestrel solo su 127.0.0.1:5085) si leggono anche se il
// processo parte da un'altra cartella (`dotnet <dll>`); altrimenti Kestrel ricadrebbe su localhost:5000 o su ASPNETCORE_URLS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.AddServiceDefaults();
builder.AddServiceAuthentication(ApiAudiences.TrainingPlan);   // token firmati da identity con audience metrica-training-plan (DEC-009)

// JSON delle API (e quindi dello schema OpenAPI) come i contratti: enum in camelCase come stringhe; numeri solo come numeri.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
});

builder.Services.AddOpenApi(options => options.AddTrainingPlanApiDocument());

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();   // /openapi/v1.json: documento dell'API, solo in sviluppo
}

// Gestore globale delle eccezioni: la PRIMA cosa nella pipeline (dentro la pagina di errore dello sviluppatore, che quindi non mostra
// mai lo stack): risposta 500 fissa e nei log solo il tipo dell'eccezione.
app.UseMiddleware<UnhandledErrorMiddleware>();

app.MapServiceDefaults();

// Il fallback autenticato rende il confine di sicurezza esplicito: senza token valido per l'audience metrica-training-plan ogni percorso
// e' 401 (e non rivela quali esistano), con un token valido e' 404, anche per un metodo HTTP sbagliato su un percorso esistente (non 405).
// Gli endpoint veri avranno comunque RequireAuthorization().
app.MapFallback(() => Results.NotFound()).RequireAuthorization().ExcludeFromDescription();

app.Run();

/// <summary>Punto d'ingresso reso visibile ai test di integrazione (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
