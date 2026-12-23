namespace SharpDeps.Index;

using System.Runtime.CompilerServices;

internal static class SearchTokenizer
{
    internal static string Index(params ReadOnlySpan<string?> fields)
    {
        var output = new DefaultInterpolatedStringHandler(0, 0, null, stackalloc char[256]);
        try
        {
            foreach (var text in fields)
            {
                if (string.IsNullOrEmpty(text)) continue;
                foreach (var (start, length) in Tokens(text, false))
                {
                    if (!output.Text.IsEmpty) output.AppendLiteral(" ");
                    if (length == 1 && Kanji(text[start]))
                    {
                        var next = start + 1;
                        while (next < text.Length && Hiragana(text[next])) next++;
                        if (next > start + 1 && next < text.Length && Kanji(text[next]))
                        {
                            output.AppendFormatted(text[start]);
                            output.AppendFormatted(text[next]);
                            output.AppendLiteral(" ");
                        }
                        output.AppendLiteral("u:");
                    }
                    output.AppendFormatted(text.AsSpan(start, length));
                }
            }
            return string.Create(output.Text.Length, output.Text, static (destination, text) =>
            {
                if (text.ToLowerInvariant(destination) != destination.Length) throw new InvalidDataException();
            });
        }
        finally { output.Clear(); }
    }

    internal static string Match(string text) => string.Join(" AND ", Tokens(text, true)
        .Select(t => text.Substring(t.Start, t.Length).ToLowerInvariant()).Distinct().Select(Pattern));

    private static string Pattern(string value)
    {
        if (!Cjk(value[0])) return $"\"{value}\"";
        if (value.Length == 1 && Kanji(value[0])) return $"\"u:{value}\"";
        if (value.Length <= 2) return $"\"{value}\"";
        var pattern = $"\"{value}\" OR ({Pairs(value)})";
        if (value.Any(Hiragana) && value.Count(Kanji) >= 2 && value.All(c => Kanji(c) || Hiragana(c)))
            pattern += $" OR ({Pairs(string.Concat(value.Where(Kanji)))})";
        return $"({pattern})";

        static string Pairs(string s) => string.Join(" AND ", Enumerable.Range(0, s.Length - 1)
            .Select(i => $"\"{s.AsSpan(i, 2)}\"").Distinct());
    }

    private static IEnumerable<(int Start, int Length)> Tokens(string text, bool query)
    {
        for (var i = 0; i < text.Length;)
        {
            var start = i++;
            if (Cjk(text[start]))
            {
                while (i < text.Length && Cjk(text[i])) i++;
                if (query) { yield return (start, i - start); continue; }
                var run = start;
                for (var j = start; j < i; j++)
                {
                    if (j + 1 < i) yield return (j, 2);
                    if (Kanji(text[j])) yield return (j, 1);
                    if (j + 1 < i && Kanji(text[j]) == Kanji(text[j+1]) && Hiragana(text[j]) == Hiragana(text[j+1])) continue;
                    if (j - run >= 2 || j == run && !Kanji(text[j])) yield return (run, j - run + 1);
                    run = j + 1;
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
    private static bool Hiragana(char ch) => ch is >= '\u3040' and <= '\u309f';
    private static bool Kanji(char ch) => ch is >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
}
