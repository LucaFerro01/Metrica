using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan;

/// <summary>Lettura del corpo JSON delle richieste di scrittura: dimensione limitata, un solo oggetto, nessun contenuto nei messaggi.</summary>
internal static class ApiBody
{
    /// <summary>
    /// Dimensione massima del corpo in byte (256 KiB): un template al limite (200 step con etichette di 200 caratteri) sta in circa 60 KiB,
    /// la descrizione in 2 KiB.
    /// </summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>
    /// Profondita' massima del JSON del corpo: sopra i livelli del documento (corpo, documento, due blocchi annidati, step, target) con un
    /// margine, cosi' un annidamento oltre il limite arriva alla validazione (<c>nesting-too-deep</c>) e non e' un corpo non valido.
    /// </summary>
    private const int MaxDepth = 32;

    /// <summary>L'oggetto JSON del corpo, o <c>null</c> se manca, e' troppo grande, non e' JSON valido o non e' un oggetto.</summary>
    public static async Task<JsonElement?> ReadObjectAsync(HttpRequest request, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes + 1);
        try
        {
            var total = 0;
            while (total <= MaxBytes)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(total, MaxBytes + 1 - total), ct);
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
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
