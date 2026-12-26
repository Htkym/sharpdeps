namespace SharpDeps.Cli;

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Mcp;

internal static class GitDiffSeedExtractor
{
    private sealed record Hunk(int Old, int Removed, int Start, int Added)
    {
        internal readonly List<string> Before = [];
        internal readonly List<string> After = [];
    }

    private sealed record Declaration(int Sid, int Kind, string Name, string FullName, int First, int Last, string? Signature);
    private static readonly Regex Header = new(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.NonBacktracking);
    private static readonly Regex Infrastructure = new(
        @"\b(Add(?:Keyed)?(?:Scoped|Transient|Singleton|HostedService|HttpClient|Options)|TryAdd\w*|Map\w+|Bind\w*|Configure\w*|Http(?:Get|Post|Put|Delete|Patch)|Route|Options)\b|@(?:page|inject)\b",
        RegexOptions.NonBacktracking);

    internal static ImpactSelection Extract(IndexReader reader, string root, string reference, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 256 || reference.StartsWith('-') || reference.Any(char.IsControl))
            throw new McpArgumentException("Invalid gitDiff reference.");
        var paths = new Dictionary<string,List<Hunk>>(StringComparer.Ordinal);
        string? path = null;
        Hunk? hunk = null;
        foreach (var line in Git("diff","--relative","--unified=0","--no-color","--no-ext-diff","--no-textconv",
            "--no-renames","--src-prefix=a/","--dst-prefix=b/",reference,"--").Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                path = null;
                hunk = null;
            }
            else if (hunk == null && (line.StartsWith("--- a/", StringComparison.Ordinal) || line.StartsWith("+++ b/", StringComparison.Ordinal)))
                path = line[6..].TrimEnd('\t','\r');
            else if (path != null && line.StartsWith("@@ ",StringComparison.Ordinal) && Header.Match(line) is { Success:true } match)
            {
                int Number(int i) => match.Groups[i].Success ? int.Parse(match.Groups[i].Value) : 1;
                if (!paths.TryGetValue(path,out var hunks)) paths[path] = hunks = [];
                hunks.Add(hunk = new(Number(1),Number(2),Number(3),Number(4)));
            }
            else if (hunk != null && line.StartsWith('-')) hunk.Before.Add(line[1..]);
            else if (hunk != null && line.StartsWith('+')) hunk.After.Add(line[1..]);
        }
        foreach (var file in Git("ls-files","--others","--exclude-standard","-z","--",".").Split('\0',StringSplitOptions.RemoveEmptyEntries))
            if (CliIndexer.IsInput(file) && !file.Split('/').Any(part => part is ".sharpdeps" or "bin" or "obj"))
                paths.TryAdd(file, []);
        var seeds = new SortedSet<int>();
        var docs = true;
        var cascade = false;
        var incomplete = false;
        foreach (var (file,hunks) in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!CliIndexer.IsInput(file)) continue;
            var markdown = CliIndexer.IsMarkdown(file);
            var js = CliIndexer.IsJavaScript(file);
            var cs = file.EndsWith(".cs",StringComparison.OrdinalIgnoreCase);
            var razor = file.EndsWith(".razor",StringComparison.OrdinalIgnoreCase);
            docs &= markdown;
            if (!markdown && !js && !cs && !razor) cascade = true;
            var declarations = new List<Declaration>();
            using var command = reader.Command("""
                WITH parts AS (
                    SELECT sid,file_id,start_line,end_line FROM symbols WHERE file_id=(SELECT file_id FROM files WHERE path=$path)
                    UNION ALL SELECT sid,file_id,start_line,end_line FROM symbol_partials WHERE file_id=(SELECT file_id FROM files WHERE path=$path))
                SELECT s.sid,s.kind,s.name,s.full_name,p.start_line,p.end_line,s.signature,f.sha256,f.size
                FROM parts p JOIN symbols s ON s.sid=p.sid JOIN files f ON f.file_id=p.file_id ORDER BY p.start_line,s.sid
                """, ("$path",file));
            using var rows = command.ExecuteReader();
            SourceFile? source = null;
            while (rows.Read())
            {
                if (declarations.Count == 0 && File.Exists(Path.Combine(root,file)))
                    source = SourceFile.Open(root,file,(byte[])rows[7],rows.GetInt64(8),null,token);
                declarations.Add(new(rows.GetInt32(0),rows.GetInt32(1),rows.GetString(2),rows.GetString(3),
                    rows.GetInt32(4),rows.GetInt32(5),rows.IsDBNull(6) ? null : rows.GetString(6)));
            }
            if (declarations.Count == 0) incomplete = true;
            if (!markdown && (hunks.Count == 0 || source == null ||
                hunks.Any(h => h.Before.Concat(h.After).Any(line => Infrastructure.IsMatch(line))))) cascade = true;
            if (cs && !cascade && source != null) cascade = ApiChanged(source.Text, hunks, token);
            if (hunks.Count == 0)
            {
                foreach (var entry in declarations) seeds.Add(entry.Sid);
                continue;
            }
            var current = declarations;
            if ((cs || razor) && source is { Changed:true })
            {
                current = [];
                foreach (var d in declarations)
                {
                    var symbol = new GraphQuery.Symbol(d.Sid,d.Name,d.FullName,d.Kind switch { 12 => "route", 2 => "class", _ => "method" },
                        file,d.First,d.Last,false,0);
                    if (source.Locate(file,symbol,d.Signature,token) is { } span)
                        current.Add(d with { First=span.First,Last=span.Last });
                }
            }
            foreach (var change in hunks)
            {
                if (change.Added != 0)
                {
                    if (!Select(current,change.Start,change.Added) && !Select(declarations,change.Old,Math.Max(1,change.Removed)))
                        incomplete = true;
                }
                else if (!Select(declarations,change.Old,change.Removed)) incomplete = true;
            }

            bool Select(List<Declaration> candidates, int start, int length)
            {
                var end = start + length - 1;
                var matches = candidates.Where(d => d.First <= end && d.Last >= start).ToArray();
                if (js || markdown)
                {
                    var group = js ? 6 : 11;
                    var sections = candidates.Where(d => d.Kind == group && d.First <= end).ToArray();
                    var last = sections.Where(d => d.First <= start).Select(d => d.First).DefaultIfEmpty(start).Max();
                    if (sections.Length > 0) matches = sections.Where(d => d.First >= last).ToArray();
                }
                foreach (var d in matches)
                {
                    if (d.Kind is <= 5 or 10 or 13 && matches.Any(m => m.Kind is >= 6 and <= 9 or 11 or 12 or 14 &&
                        d.First <= m.First && d.Last >= m.Last)) continue;
                    if (d.Kind == 12 || d.FullName.Contains("Options.",StringComparison.Ordinal)) cascade = true;
                    seeds.Add(d.Sid);
                }
                return matches.Length != 0;
            }
        }
        return new(seeds.ToArray(),cascade ? "cascade" : docs && paths.Count != 0 ? "docs-only" : "local",incomplete);

        string Git(params string[] args)
        {
            var start = new ProcessStartInfo(CliIndexer.GitExecutable(),
                ["-c","core.quotepath=false","-c","core.fsmonitor=false","-c","diff.external=",..args])
            {
                WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StartDetached = true
            };
            using var process = Process.Start(start)!;
            using var cancel = token.Register(() => { if (!process.HasExited) process.Kill(true); });
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null,token);
            var result = new StringBuilder();
            var buffer = new char[16384];
            while (process.StandardOutput.Read(buffer) is > 0 and var n)
            {
                if (result.Length + n > 32 * 1024 * 1024)
                {
                    process.Kill(true);
                    throw new CliFailure("GIT_DIFF_TOO_LARGE", 4);
                }
                result.Append(buffer,0,n);
            }
            process.WaitForExit();
            errors.GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new CliFailure("GIT_DIFF_FAILED", 2);
            return result.ToString();
        }
    }

    private static bool ApiChanged(string text, List<Hunk> changes, CancellationToken token)
    {
        var original = text.ReplaceLineEndings("\n").Split('\n').ToList();
        foreach (var change in changes.AsEnumerable().Reverse())
        {
            var index = change.Start - (change.Added == 0 ? 0 : 1);
            if (index < 0 || index + change.Added > original.Count ||
                !original.Skip(index).Take(change.Added).SequenceEqual(change.After.Select(line => line.TrimEnd('\r')))) return true;
            original.RemoveRange(index,change.Added);
            original.InsertRange(index,change.Before);
        }
        byte[] Hash(string source) => PublicApiHashBuilder.Compute(CSharpCompilation.Create("Diff",
            [CSharpSyntaxTree.ParseText(source,cancellationToken:token)]),token);
        return !Hash(text).AsSpan().SequenceEqual(Hash(string.Join('\n',original)));
    }
}
