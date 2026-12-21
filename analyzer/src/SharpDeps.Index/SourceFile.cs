namespace SharpDeps.Index;

using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Core.Text;

internal sealed class SourceFile(string text, bool changed)
{
    private SyntaxTree? syntax;
    internal string Text { get; } = text;
    internal int[] Lines { get; } = GraphProjection.LineStarts(text);
    internal bool Changed { get; } = changed;

    internal static SourceFile Open(string root, string path, byte[] hash, long size, SourceFile? previous, CancellationToken token)
    {
        IndexSnapshotValidator.ValidateRelativePath(path);
        using var stream = File.OpenRead(IndexPaths.Absolute(Path.Combine(root,path)));
        if (stream.Length > IndexSnapshotValidator.MaximumInputFileBytes || size is < 0 or > IndexSnapshotValidator.MaximumInputFileBytes)
            throw new IndexStoreException("SOURCE_CHANGED_SINCE_STAGING",$"Source exceeds the reading limit: {path}.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        var text = SourceTextEncoding.Decode(bytes);
        var changed = bytes.Length != size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(hash);
        if (changed && previous?.Text == text) return previous;
        var current = new SourceFile(text, changed);
        if (current.Changed && previous?.syntax is { } tree)
        {
            var before = previous.Text;
            var start = text.AsSpan().CommonPrefixLength(before);
            var tail = 0;
            while (tail < Math.Min(before.Length,text.Length) - start && before[^(tail+1)] == text[^(tail+1)]) tail++;
            var edit = new TextChange(new TextSpan(start,before.Length - start - tail), text[start..^tail]);
            current.syntax = tree.WithChangedText(tree.GetText(token).WithChanges(edit));
        }
        return current;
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
            if (!Find(Declarations(syntax.GetCompilationUnitRoot(token),symbol.Name), 0)) return null;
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

    private static bool Matches(MemberDeclarationSyntax node, GraphQuery.Symbol symbol, string? signature, bool razor)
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
        var saved = SyntaxFactory.ParseParameterList(signature[prefix.Length..(end+1)]).Parameters;
        return actual.Count == saved.Count && actual.Select(Parameter).SequenceEqual(saved.Select(Parameter));
    }

    private static string Parameter(ParameterSyntax parameter)
    {
        var modifiers = parameter.Modifiers.Where(m => m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.InKeyword or SyntaxKind.OutKeyword);
        var type = parameter.Type?.DescendantTokens().Where(t => t.Kind() is not (SyntaxKind.DotToken or SyntaxKind.ColonColonToken)
            && t.GetNextToken().Kind() is not (SyntaxKind.DotToken or SyntaxKind.ColonColonToken)) ?? [];
        return string.Concat(modifiers.Concat(type).Select(t => t.ValueText switch
        {
            "int" => "Int32", "uint" => "UInt32", "long" => "Int64", "ulong" => "UInt64", "short" => "Int16", "ushort" => "UInt16",
            "bool" => "Boolean", "byte" => "Byte", "sbyte" => "SByte", "char" => "Char", "string" => "String", "object" => "Object",
            "float" => "Single", "double" => "Double", "decimal" => "Decimal", _ => t.ValueText
        })).Replace("String?","String").Replace("Object?","Object");
    }
}
