namespace SharpDeps.Analysis.Roslyn.Symbols;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Concurrent;
using SharpDeps.Analysis.Contracts;

public sealed partial class SourceDocumentRegistry
{
    private readonly ConcurrentDictionary<string, SourceText> _razor = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<SyntaxTree, string> _markupPaths = new();

    internal SourceDocument RazorDocument(SymbolDeclarationLocation location)
        => _byPath[Path.GetFullPath(location.RelativePath, _rootDirectory)];

    internal SymbolDeclarationLocation? RazorExpression(MappedLocation mapped, SyntaxNode syntax)
    {
        if (!mapped.RelativePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) return null;
        var path = Path.GetFullPath(mapped.RelativePath, _rootDirectory);
        if (!_razor.TryGetValue(path, out var text) || !_byPath.TryGetValue(path, out var document)
            || (uint)mapped.Line >= text.Lines.Count) return null;
        var line = text.Lines[mapped.Line];
        if ((uint)mapped.Character > line.Span.Length) return null;
        var start = line.Start + mapped.Character;
        var length = syntax.Span.Length;
        if (length > text.Length - start || text.ToString(new(start, length)) != syntax.ToString()) return null;
        var end = text.Lines.GetLinePosition(start + length);
        return new(document.Id, document.RelativePath, start, length, mapped.Line, mapped.Character, end.Line, end.Character);
    }

    internal SymbolDeclarationLocation? RazorLocation(SyntaxTree tree, TextSpan span, string? hint)
    {
        if (_razor.IsEmpty) return null;
        var mapped = tree.GetMappedLineSpan(span);
        var useLine = mapped.HasMappedPath && mapped.Path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
        var path = useLine ? mapped.Path : _markupPaths.GetOrAdd(tree, static t =>
            t.GetRoot().GetLeadingTrivia().Select(trivia => trivia.GetStructure())
                .OfType<PragmaChecksumDirectiveTriviaSyntax>().Select(d => d.File.ValueText)
                .FirstOrDefault(file => file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                ?? t.GetLineMappings().Select(mapping => mapping.MappedSpan.Path)
                    .FirstOrDefault(file => file?.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) == true) ?? "");
        if (path.Length == 0) return null;
        try { path = Path.GetFullPath(path, _rootDirectory); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!_razor.TryGetValue(path, out var text) || !_byPath.TryGetValue(path, out var document)) return null;

        var lines = text.Lines;
        var first = 0;
        var last = lines.Count - 1;
        if (useLine && (uint)mapped.StartLinePosition.Line < lines.Count)
        {
            first = mapped.StartLinePosition.Line;
            last = Math.Clamp(mapped.EndLinePosition.Line, first, lines.Count - 1);
        }
        else if (hint is not null)
        {
            var found = lines.FirstOrDefault(line => line.ToString().Contains(hint, StringComparison.Ordinal));
            if (found.Span.IsEmpty) return null;
            first = last = found.LineNumber;
        }
        var start = lines[first].Start;
        return new(document.Id, document.RelativePath, start, lines[last].End - start,
            first, 0, last, lines[last].Span.Length);
    }
}
