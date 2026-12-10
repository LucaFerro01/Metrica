using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Metrica.Analytics;

/// <summary>Lettura del corpo JSON delle richieste di scrittura: dimensione limitata, un solo oggetto, nessun contenuto nei messaggi.</summary>
internal static class ApiBody
{
    /// <summary>Dimensione massima del corpo in byte: i corpi legittimi sono di poche decine di byte.</summary>
    public const int MaxBytes = 4096;

    /// <summary>Profondita' massima del JSON: i corpi sono piatti (al piu' un elenco di numeri).</summary>
    private const int MaxDepth = 4;

    /// <summary>L'oggetto JSON del corpo, o <c>null</c> se manca, e' troppo grande, non e' JSON valido o non e' un oggetto.</summary>
    public static async Task<JsonElement?> ReadObjectAsync(HttpRequest request, CancellationToken ct)
    {
        var buffer = new byte[MaxBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        if (total > MaxBytes)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, total), new JsonDocumentOptions { MaxDepth = MaxDepth });
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Errori per campo raccolti durante la convalida di una richiesta.</summary>
internal sealed class FieldErrors
{
    private readonly List<FieldError> _items = [];

    public bool Any => _items.Count > 0;

    public IReadOnlyList<FieldError> Items => _items;

    public void Add(string field, string code) => _items.Add(ApiProblems.Field(field, code));

    /// <summary>Segnala una sola volta <c>body=unknown-field</c> se l'oggetto ha proprieta' diverse da quelle note (il nome non si riporta).</summary>
    public void RejectUnknownProperties(JsonElement body, params string[] known)
    {
        if (body.EnumerateObject().Any(p => !known.Contains(p.Name, StringComparer.Ordinal)))
        {
            Add("body", ApiErrorCodes.UnknownField);
        }
    }

    /// <summary>Proprieta' del corpo, o <c>null</c> se manca.</summary>
    public static JsonElement? Property(JsonElement body, string name) => body.TryGetProperty(name, out var value) ? value : null;
}
