namespace SharpDeps.Index;

using System.Text;

internal static class SearchTokenizer
{
    internal static string Index(string text)
    {
        var output = new StringBuilder(text.Length);
        foreach (var (start, length) in Tokens(text, false))
        {
            if (output.Length > 0) output.Append(' ');
            output.Append(text, start, length);
        }
        return output.ToString().ToLowerInvariant();
    }

    internal static string Match(string text) => string.Join(" AND ", Tokens(text, true)
        .Select(t => text.Substring(t.Start, t.Length).ToLowerInvariant()).Distinct().Select(t => $"\"{t}\""));

    private static IEnumerable<(int Start, int Length)> Tokens(string text, bool query)
    {
        for (var i = 0; i < text.Length;)
        {
            var start = i++;
            if (Cjk(text[start]))
            {
                while (i < text.Length && Cjk(text[i])) i++;
                for (var j = start; j < i; j++)
                {
                    if (j + 1 < i) yield return (j, 2);
                    if ((!query || i == start + 1) && Kanji(text[j])) yield return (j, 1);
                }
                continue;
            }
            if (!char.IsLetterOrDigit(text[start])) continue;
            while (i < text.Length && !Cjk(text[i]) && char.IsLetterOrDigit(text[i])) i++;
            var part = start;
            for (var j = start + 1; j < i; j++)
            {
                if (!char.IsUpper(text[j]) || !(char.IsLower(text[j - 1]) || char.IsDigit(text[j - 1])
                    || j + 1 < i && char.IsLower(text[j + 1]))) continue;
                yield return (part, j - part);
                part = j;
            }
            if (part != start) yield return (part, i - part);
            if (part == start || !query) yield return (start, i - start);
        }
    }

    private static bool Cjk(char ch) => Kanji(ch) || ch is >= '\u3040' and <= '\u30ff';
    private static bool Kanji(char ch) => ch is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
}
