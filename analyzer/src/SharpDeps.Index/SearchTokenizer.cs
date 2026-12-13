namespace SharpDeps.Index;

internal static class SearchTokenizer
{
    internal static string Index(string text) => string.Join(' ', Tokens(text, false));
    internal static string Match(string text) => string.Join(" AND ", Tokens(text, true).Distinct().Select(t => $"\"{t}\""));

    private static IEnumerable<string> Tokens(string text, bool query)
    {
        for (var i = 0; i < text.Length;)
        {
            var start = i++;
            if (Cjk(text[start]))
            {
                while (i < text.Length && Cjk(text[i])) i++;
                for (var j = start; j < i; j++)
                {
                    if (j + 1 < i) yield return text.Substring(j, 2);
                    if ((!query || i == start + 1) && Kanji(text[j])) yield return text[j].ToString();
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
                yield return text[part..j].ToLowerInvariant();
                part = j;
            }
            if (part != start) yield return text[part..i].ToLowerInvariant();
            if (part == start || !query) yield return text[start..i].ToLowerInvariant();
        }
    }

    private static bool Cjk(char ch) => Kanji(ch) || ch is >= '\u3040' and <= '\u30ff';
    private static bool Kanji(char ch) => ch is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
}
