using System.Text;

namespace Metrica.TrainingPlan.Core.Tests;

/// <summary>Una proprieta' ICS letta dal file: nome, parametri grezzi e valore grezzo (ancora con gli escape).</summary>
public sealed record IcsProperty(string Name, string Params, string RawValue);

/// <summary>Un componente ICS (VCALENDAR o VEVENT) con le sue proprieta' dirette, nell'ordine del file.</summary>
public sealed record IcsComponent(string Name, List<IcsProperty> Properties, List<IcsComponent> Children);

/// <summary>
/// Lettore RFC 5545 minimo, SOLO DI PROVA: verifica le garanzie strutturali del file e non e' un parser generico.
/// Decodifica ogni riga fisica in UTF-8 rigoroso (cosi' una sequenza spezzata dal ripiegamento fa fallire il test).
/// </summary>
public static class IcsTestReader
{
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>Righe fisiche (senza CRLF) con controllo di terminatori, lunghezza e UTF-8; ritorna anche i byte di ogni riga.</summary>
    public static List<string> PhysicalLines(byte[] bytes)
    {
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "BOM presente");
        Assert.True(bytes.Length >= 2 && bytes[^2] == 13 && bytes[^1] == 10, "il file deve terminare con CRLF");

        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 10)
            {
                Assert.True(i > start && bytes[i - 1] == 13, "LF senza CR");
                var len = i - 1 - start;
                Assert.True(len <= 75, $"riga di {len} ottetti");
                var line = Strict.GetString(bytes, start, len);
                Assert.DoesNotContain('\r', line);
                Assert.DoesNotContain('\n', line);
                lines.Add(line);
                start = i + 1;
            }
            else if (bytes[i] == 13)
            {
                Assert.True(i + 1 < bytes.Length && bytes[i + 1] == 10, "CR senza LF");
            }
        }

        return lines;
    }

    public static List<string> Unfold(List<string> physical)
    {
        var logical = new List<string>();
        foreach (var line in physical)
        {
            if (line.StartsWith(' '))
            {
                Assert.NotEmpty(logical);
                logical[^1] += line[1..];
            }
            else
            {
                Assert.False(line.StartsWith('\t'));
                logical.Add(line);
            }
        }

        return logical;
    }

    public static IcsProperty ParseLine(string line)
    {
        var colon = line.IndexOf(':');
        Assert.True(colon > 0, "riga senza ':'");
        var head = line[..colon];
        var semi = head.IndexOf(';');
        return semi < 0
            ? new IcsProperty(head, string.Empty, line[(colon + 1)..])
            : new IcsProperty(head[..semi], head[(semi + 1)..], line[(colon + 1)..]);
    }

    public static IcsComponent Parse(byte[] bytes)
    {
        var logical = Unfold(PhysicalLines(bytes));
        var stack = new Stack<IcsComponent>();
        IcsComponent? root = null;
        foreach (var line in logical)
        {
            var p = ParseLine(line);
            if (p.Name == "BEGIN")
            {
                var c = new IcsComponent(p.RawValue, [], []);
                if (stack.Count == 0)
                {
                    Assert.Null(root);
                    root = c;
                }
                else
                {
                    stack.Peek().Children.Add(c);
                }

                stack.Push(c);
            }
            else if (p.Name == "END")
            {
                Assert.Equal(stack.Pop().Name, p.RawValue);
            }
            else
            {
                stack.Peek().Properties.Add(p);
            }
        }

        Assert.Empty(stack);
        return root!;
    }

    /// <summary>Annulla l'escape TEXT (RFC 5545 3.3.11); rifiuta ';' e ',' non preceduti da '\' e sequenze sconosciute.</summary>
    public static string Unescape(string raw)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\')
            {
                Assert.True(i + 1 < raw.Length, "escape finale");
                var n = raw[++i];
                switch (n)
                {
                    case 'n' or 'N': sb.Append('\n'); break;
                    case '\\' or ';' or ',': sb.Append(n); break;
                    default: Assert.Fail($"escape sconosciuto \\{n}"); break;
                }
            }
            else
            {
                Assert.True(c != ';' && c != ',', "separatore non escapato");
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
