namespace SharpDeps.Analysis.Roslyn;

using System.Text.RegularExpressions;
using SharpDeps.Analysis.Contracts.Harness;
using SharpDeps.Analysis.Core.Identity;

public sealed record JavaScriptSource(string SourceId, string Path, string ContentHash, string Text)
{
    private static readonly Regex Exports = new("""
        "(?:[^"\\]|\\.)*" | '(?:[^'\\]|\\.)*' | `(?:[^`\\]|\\.)*` | /{2}[^\r\n]* | /\* .*? \*/
        | \b export \s+ (?:default\s+)? (?:async\s+)? function \s* \*? \s+ (?<name>[$\w]+)
        | \b (?:export\s+(?:const|let|var)\s+ | (?:window|globalThis)\.) (?<name>[$\w.]+)
          \s* = \s* (?:async\s*)? (?: function\b | (?: \([^)]*\) | [$\w]+ ) \s* => )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    internal static Dictionary<string, string?> Index(IEnumerable<JavaScriptSource>? sources,
        string workspace, Dictionary<string, HarnessNode> nodes, CancellationToken token)
    {
        var targets = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var source in sources ?? [])
        {
            token.ThrowIfCancellationRequested();
            var path = "/" + source.Path.Replace('\\', '/');
            const string folder = "/wwwroot/";
            var start = path.LastIndexOf(folder, StringComparison.OrdinalIgnoreCase);
            if (start < 0 || !path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) continue;
            var module = path[(start + folder.Length)..];
            var file = "cli-file:" + source.SourceId;
            nodes.Add(file, new(file, HarnessNodeKind.SourceFile, source.Path, workspace,
                new(source.SourceId, null, source.ContentHash, new(0, source.Text.Length))));
            Bind(module, file);
            foreach (Match match in Exports.Matches(source.Text))
            {
                token.ThrowIfCancellationRequested();
                if (match.Groups["name"] is not { Success: true } symbol) continue;
                var name = symbol.Value;
                var id = HarnessIdentity.HashFields("hsym", "sharpdeps-js/1", workspace, file, name);
                nodes.TryAdd(id, new(id, HarnessNodeKind.Member, name, file,
                    new(source.SourceId, null, source.ContentHash, new(symbol.Index, symbol.Length)), name, "method"));
                Bind(module + "#" + name, id);
                Bind(name, id);
            }
        }
        return targets;

        void Bind(string key, string id)
        {
            if (!targets.TryAdd(key, id) && targets[key] != id) targets[key] = null;
        }
    }
}
