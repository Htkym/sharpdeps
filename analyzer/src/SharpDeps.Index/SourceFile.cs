namespace SharpDeps.Index;

using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal sealed class SourceFile(string text, bool changed)
{
    private sealed record SavedParameters(string Signature, ParameterListSyntax List);
    private SavedParameters? parameters;
    private SyntaxTree? syntax;
    internal string Text { get; } = text;
    internal int[] Lines { get; } = GraphProjection.LineStarts(text);
    internal bool Changed { get; } = changed;

    internal static SourceFile Open(string root, string path, byte[] hash, long size, SourceFile? previous, CancellationToken token)
    {
        ValidateRelativePath(path);
        using var stream = WorkspaceFile.OpenRead(IndexPaths.Absolute(Path.Combine(root,path)));
        var length = stream.Length;
        if (length > MaximumInputFileBytes || size is < 0 or > MaximumInputFileBytes)
            throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING",$"Source exceeds the reading limit: {path}.");
        var bytes = WorkspaceFile.Read(stream, length);
        var text = SourceTextEncoding.Decode(bytes);
        var changed = bytes.Length != size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(hash);
        if (changed && previous?.Text == text) return previous;
        var current = new SourceFile(text, changed);
        if (changed && previous != null) current.Rebase(previous, token);
        return current;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Rebase(SourceFile previous, CancellationToken token)
    {
        parameters = previous.parameters;
        if (previous.syntax is not { } tree) return;
        var (start, end, replacement) = WorkspaceFile.Change(previous.Text, Text);
        var edit = new TextChange(TextSpan.FromBounds(start, end), replacement);
        syntax = tree.WithChangedText(tree.GetText(token).WithChanges(edit));
    }

    internal bool Locate(string path, GraphQuery.Symbol symbol, int offset, CancellationToken token)
    {
        if (offset < 0 || offset >= Text.Length) return false;
        if (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
        {
            var line = GraphProjection.Line(Lines, offset);
            return Locate(path, symbol, null, token) is { } range && range.First <= line && line <= range.Last;
        }
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        syntax ??= CSharpSyntaxTree.ParseText(Text, cancellationToken: token);
        var node = syntax.GetRoot(token).FindToken(offset).Parent?.AncestorsAndSelf()
            .OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(n => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && n.Span.Contains(offset));
        return node != null && Matches(node, symbol, null, false);
    }

    internal (int First, int Last)? Locate(string path, GraphQuery.Symbol symbol, string? signature, CancellationToken token)
    {
        var razor = path.EndsWith(".razor",StringComparison.OrdinalIgnoreCase);
        if (symbol.Kind is "file" or "document" || razor && symbol.Kind == "class" &&
            symbol.Name.Split('<')[0] == Path.GetFileNameWithoutExtension(path))
            return (1, GraphProjection.Line(Lines, Math.Max(0,Text.Length - 1)));
        (int, int)? match = null;
        if (razor)
        {
            for (var i = 0; i < Lines.Length; i++)
            {
                var start = Lines[i];
                var line = Text.AsSpan(start, (i+1 < Lines.Length ? Lines[i+1] : Text.Length) - start).Trim();
                if (line.StartsWith("@page ") && symbol.Kind == "route" && symbol.Name.StartsWith("GET ",StringComparison.Ordinal)
                    && line[6..].Trim().Trim('"').SequenceEqual(symbol.Name.AsSpan(4)))
                    return (i+1,i+1);
                if (line.StartsWith("@inject ") && line.EndsWith(" " + symbol.Name)) return (i+1,i+1);
                var prefix = line.StartsWith("@code") ? "@code" : line.StartsWith("@functions") ? "@functions" : null;
                if (prefix == null) continue;
                var brace = Text.IndexOf(prefix,start,StringComparison.Ordinal) + prefix.Length;
                while (brace < Text.Length && char.IsWhiteSpace(Text[brace])) brace++;
                if (brace >= Text.Length || Text[brace] != '{') continue;
                const string wrapper = "class _";
                if (SyntaxFactory.ParseMemberDeclaration(wrapper + Text[brace..],consumeFullText:false) is ClassDeclarationSyntax block
                    && !Find(block.Members,brace - wrapper.Length)) return null;
            }
        }
        else if (path.EndsWith(".cs",StringComparison.OrdinalIgnoreCase))
        {
            syntax ??= CSharpSyntaxTree.ParseText(Text,cancellationToken:token);
            if (Declaration(syntax, symbol, signature, token) is { } node)
                return (GraphProjection.Line(Lines,node.SpanStart), GraphProjection.Line(Lines,node.Span.End - 1));
        }
        return match;

        bool Find(IEnumerable<MemberDeclarationSyntax> declarations, int offset)
        {
            foreach (var node in declarations)
            {
                token.ThrowIfCancellationRequested();
                if (!Matches(node,symbol,signature,razor)) continue;
                if (match != null) return false;
                match = (GraphProjection.Line(Lines,node.SpanStart + offset),
                    GraphProjection.Line(Lines,node.Span.End - 1 + offset));
            }
            return true;
        }
    }

    internal MemberDeclarationSyntax? Declaration(SyntaxTree tree, GraphQuery.Symbol symbol, string? signature, CancellationToken token)
    {
        MemberDeclarationSyntax? match = null;
        foreach (var node in Declarations(tree.GetCompilationUnitRoot(token), symbol.Name))
        {
            token.ThrowIfCancellationRequested();
            if (!Matches(node, symbol, signature, false)) continue;
            if (match != null) return null;
            match = node;
        }
        return match;
    }

    private IEnumerable<MemberDeclarationSyntax> Declarations(CompilationUnitSyntax root, string name)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || Text.Contains("\\u") || Text.Contains("\\U"))
        {
            foreach (var declaration in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax)
                .OfType<MemberDeclarationSyntax>()) yield return declaration;
            yield break;
        }
        var previous = -1;
        for (var i = Text.IndexOf(name,StringComparison.Ordinal); i >= 0; i = Text.IndexOf(name,i+name.Length,StringComparison.Ordinal))
            if (root.FindToken(i).Parent?.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } node && node.SpanStart != previous)
            {
                previous = node.SpanStart;
                yield return node;
            }
    }

    private bool Matches(MemberDeclarationSyntax node, GraphQuery.Symbol symbol, string? signature, bool razor)
    {
        static string TypeName(BaseTypeDeclarationSyntax type) => type.Identifier.ValueText +
            (type is TypeDeclarationSyntax { TypeParameterList: { } args } ? args.ToString() : "");
        var name = node switch
        {
            BaseTypeDeclarationSyntax type => TypeName(type),
            DelegateDeclarationSyntax item => item.Identifier.ValueText,
            ConstructorDeclarationSyntax ctor => ctor.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor",
            MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier?.ToString() + method.Identifier.ValueText,
            PropertyDeclarationSyntax property => property.ExplicitInterfaceSpecifier?.ToString() + property.Identifier.ValueText,
            IndexerDeclarationSyntax => "this[]",
            EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
            EventDeclarationSyntax item => item.Identifier.ValueText,
            BaseFieldDeclarationSyntax field when field.Declaration.Variables.Any(v => v.Identifier.ValueText == symbol.Name) => symbol.Name,
            _ => null
        };
        if (name == null || name.Replace(" ","") != symbol.Name.Replace(" ","")) return false;
        if (!razor)
        {
            var parts = node.Ancestors().Reverse().Select(a => a switch
            {
                BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
                BaseTypeDeclarationSyntax type => TypeName(type),
                _ => null
            }).OfType<string>().Append(name);
            if (string.Join('.',parts).Replace(" ","") != symbol.FullName.Replace(" ","")) return false;
        }
        if (node is not BaseMethodDeclarationSyntax methodNode || signature == null) return true;
        var end = signature.IndexOf(") -> ",StringComparison.Ordinal);
        if (end < 0) return true;
        var arity = (node as MethodDeclarationSyntax)?.Arity ?? 0;
        var prefix = arity == 0 ? "" : $"`{arity}";
        if (!signature.StartsWith(prefix+"(",StringComparison.Ordinal)) return false;
        var actual = methodNode.ParameterList.Parameters;
        if (end == prefix.Length + 1) return actual.Count == 0;
        var parsed = parameters;
        if (parsed?.Signature != signature)
            parameters = parsed = new(signature, SyntaxFactory.ParseParameterList(signature[prefix.Length..(end + 1)]));
        var saved = parsed.List.Parameters;
        if (actual.Count != saved.Count) return false;
        for (var i = 0; i < actual.Count; i++)
        {
            using var expected = Parameter(saved[i]).GetEnumerator();
            foreach (var part in Parameter(actual[i]))
                if (!expected.MoveNext() || expected.Current != part && !expected.Current.EndsWith("." + part, StringComparison.Ordinal))
                    return false;
            if (expected.MoveNext()) return false;
        }
        return true;
    }

    private static IEnumerable<string> Parameter(ParameterSyntax parameter)
    {
        foreach (var modifier in parameter.Modifiers)
            if (modifier.Kind() is SyntaxKind.RefKeyword or SyntaxKind.InKeyword or SyntaxKind.OutKeyword)
                yield return modifier.ValueText;
        var prefix = "";
        foreach (var token in parameter.Type?.DescendantTokens() ?? [])
        {
            if (token.Kind() is SyntaxKind.DotToken or SyntaxKind.ColonColonToken) continue;
            if (token.Parent is SimpleNameSyntax && token.GetNextToken().Kind() is SyntaxKind.DotToken or SyntaxKind.ColonColonToken)
            {
                prefix += token.ValueText + ".";
                continue;
            }
            if (token.IsKind(SyntaxKind.QuestionToken) && token.GetPreviousToken().ValueText is "string" or "object" or "String" or "Object")
                continue;
            yield return token.Parent is not PredefinedTypeSyntax ? prefix + token.ValueText : token.ValueText switch
            {
                "int" => "System.Int32", "uint" => "System.UInt32", "long" => "System.Int64", "ulong" => "System.UInt64",
                "short" => "System.Int16", "ushort" => "System.UInt16", "bool" => "System.Boolean", "byte" => "System.Byte",
                "sbyte" => "System.SByte", "char" => "System.Char", "string" => "System.String", "object" => "System.Object",
                "float" => "System.Single", "double" => "System.Double", "decimal" => "System.Decimal", _ => token.ValueText
            };
            prefix = "";
        }
    }
}
