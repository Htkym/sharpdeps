namespace SharpDeps.Cli;

using System.Text.Json;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;
using static CliProjectReuse;

internal static class ProjectCache
{
    internal sealed record Header(ProjectBuildRecipe Recipe, byte[] ApiHash, GeneratedSourceDocumentInfo[] Generated,
        CliPackageSource.RestorePaths? RestorePaths, PackageInput[] Packages,
        OperationPartition? Operations = null)
    {
        internal static Header From(Cached c) => new(c.Recipe, c.ApiHash, c.Generated, c.RestorePaths, c.Packages, c.Extraction.Operations);
    }

    internal static Header[] Headers(byte[] bytes, CancellationToken token)
    {
        using var input = new MemoryStream(bytes);
        using var reader = new SnapshotDecoder(input, token);
        if (reader.ReadByte() != 2) throw new InvalidDataException();
        if (reader.Read7BitEncodedInt() != 2)
            return Decode(bytes, token).Select(Header.From).ToArray();
        return [JsonSerializer.Deserialize<Header>(reader.ReadString()) ?? throw new InvalidDataException()];
    }

    internal static byte[] Encode(Cached[] projects)
    {
        using var output = new MemoryStream();
        using var w = new SnapshotEncoder(output);
        w.Write((byte)2);
        w.Items(projects, project =>
        {
            w.Write(JsonSerializer.Serialize(Header.From(project)));
            var symbols = project.Extraction.Symbols;
            w.Items(symbols.Namespaces, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.Name); w.Write7BitEncodedInt(x.TypeCount);
                w.Text(x.RepresentativeDocumentId);
            });
            w.Items(symbols.Types, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.NamespaceId); w.Text(x.ContainingTypeId);
                w.Text(x.Name); w.Text(x.FullName); w.Text(x.DocumentationId); w.Text(x.Kind); w.Text(x.Accessibility);
                w.Write(x.IsPartial); w.Write(x.IsNested); w.Write(x.IsFileLocal); w.Write(x.IsExternal); w.Write(x.IsGeneric);
                w.Write7BitEncodedInt(x.Arity); w.Items(x.Declarations, Declaration);
                w.Text(x.AssemblyIdentity); w.Text(x.SymbolKey); w.Text(x.Outline);
            });
            w.Items(symbols.Members, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.TypeId); w.Text(x.Kind); w.Text(x.Name);
                w.Text(x.Accessibility); w.Text(x.DocumentationId); w.Write7BitEncodedInt(x.Arity); w.Text(x.Signature);
                w.Items(x.Declarations, Declaration); w.Text(x.HarnessSignature); w.Items(x.HarnessDeclarations, Declaration);
            });
            w.Write(symbols.HasTopLevelStatements);
            w.Items(project.Extraction.Evidence, Evidence);
            var stats = project.Extraction.Stats;
            w.Write(stats.BodiesScanned); w.Write(stats.UnresolvedOperations);
            w.Write(stats.DynamicReferences); w.Write(stats.CandidateOnlySymbols);
        });
        return output.ToArray();

        void Declaration(SymbolDeclarationLocation x)
        {
            w.Text(x.DocumentId); w.Text(x.RelativePath);
            Position(x.Start, x.Length, x.StartLine, x.StartCharacter, x.EndLine, x.EndCharacter);
        }
        void Position(int start, int length, int line, int column, int endLine, int endColumn)
        {
            w.Write7BitEncodedInt(start); w.Write7BitEncodedInt(length); w.Write7BitEncodedInt(line);
            w.Write7BitEncodedInt(column); w.Write7BitEncodedInt(endLine); w.Write7BitEncodedInt(endColumn);
        }
        void Evidence(CollectedEvidence x)
        {
            var e = x.Evidence;
            w.Text(e.Id == EvidenceId(e) ? null : e.Id); w.Text(e.RelationId); w.Text(e.SourceEntityId); w.Text(e.TargetEntityId);
            w.Text(e.SourceTypeId); w.Text(e.SourceMemberId); w.Text(e.TargetTypeId); w.Text(e.TargetMemberId);
            w.Text(e.Kind); w.Text(e.Origin); w.Text(e.DocumentId);
            if (w.Present(e.PhysicalSpan) && e.PhysicalSpan is { } p)
                Position(p.Start, p.Length, p.StartLine, p.StartCharacter, p.EndLine, p.EndCharacter);
            if (w.Present(e.MappedLocation) && e.MappedLocation is { } m)
            {
                w.Text(m.RelativePath); w.Write7BitEncodedInt(m.Line); w.Write7BitEncodedInt(m.Character);
            }
            w.Text(e.SourceContentHash); w.Text(e.Confidence); w.Write(e.PublicSurface); w.Text(e.Snippet);
            w.Text(x.SourceVariantId); w.Text(x.SourceNamespaceId); w.Text(x.TargetVariantId); w.Text(x.TargetNamespaceId);
            w.Write(x.TargetIsExternal); w.Text(x.CanonicalSourceMemberId); w.Text(x.CanonicalTargetMemberId); w.Text(x.Access);
            if (w.Present(x.TargetSymbol) && x.TargetSymbol is { } s)
            {
                w.Text(s.LegacyTypeId); w.Text(s.LegacyMemberId); w.Text(s.Kind); w.Text(s.Name);
                w.Text(s.CanonicalSignature); w.Text(s.AssemblyIdentity); w.Text(s.TypeCanonicalSignature); w.Text(s.TypeName);
            }
            w.Text(x.Producer);
            w.Items(x.HarnessDeclarationOwners, o => { w.Text(o.SourceMemberId); w.Write(o.PublicSurface); });
            w.Binding(x.ExtensionBinding); w.Http(x.HttpGetDeclaration); w.Text(x.Route);
        }
    }

    private static string? EvidenceId(EvidenceRecord e) => e.PhysicalSpan is { } p
        ? Identity.EvidenceId(e.RelationId, e.Kind, e.DocumentId, $"{p.StartLine}:{p.StartCharacter}:{p.Length}") : null;

    internal static Cached[] Decode(byte[] bytes, CancellationToken token)
    {
        using var input = new MemoryStream(bytes);
        using var r = new SnapshotDecoder(input, token);
        if (r.ReadByte() != 2) throw new InvalidDataException();
        var projects = r.RequiredItems(() =>
        {
            var header = JsonSerializer.Deserialize<Header>(r.ReadString()) ?? throw new InvalidDataException();
            var namespaces = r.RequiredItems(() => new IndexedNamespace(r.Required(), r.Required(), r.Required(), N(), r.Text()));
            var types = r.RequiredItems(() => new IndexedType(r.Required(), r.Required(), r.Text(), r.Text(),
                r.Required(), r.Required(), r.Text(), r.Required(), r.Required(), r.ReadBoolean(), r.ReadBoolean(),
                r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean(), N(), r.RequiredItems(Declaration), r.Text(), r.Required(), r.Text()));
            var members = r.RequiredItems(() => new IndexedMember(r.Required(), r.Required(), r.Required(), r.Required(),
                r.Required(), r.Required(), r.Text(), N(), r.Required(), r.RequiredItems(Declaration), r.Text(), r.Items(Declaration)));
            var symbols = new Symbols(namespaces, types, members, r.ReadBoolean());
            var evidence = r.RequiredItems(Evidence);
            var stats = new OperationCollectionStats(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            return new Cached(header.Recipe, header.ApiHash, header.Generated, new(symbols, evidence, stats, header.Operations),
                header.RestorePaths, header.Packages);
        });
        if (input.Position != input.Length) throw new InvalidDataException();
        return projects;

        int N() => r.Read7BitEncodedInt();
        SymbolDeclarationLocation Declaration() => new(r.Required(), r.Required(), N(), N(), N(), N(), N(), N());
        CollectedEvidence Evidence()
        {
            var savedId = r.Text();
            var record = new EvidenceRecord(savedId ?? "", r.Required(), r.Required(), r.Required(),
                r.Text(), r.Text(), r.Text(), r.Text(), r.Required(), r.Required(), r.Required(),
                r.ReadBoolean() ? new PhysicalSpan(N(), N(), N(), N(), N(), N()) : null,
                r.ReadBoolean() ? new MappedLocation(r.Required(), N(), N()) : null,
                r.Required(), r.Required(), r.ReadBoolean(), r.Text());
            if (record.RelationId.Length > 2048 || record.Kind.Length > 128 || record.DocumentId.Length > 2048)
                throw new InvalidDataException();
            if (savedId is null) record = record with { Id = EvidenceId(record) ?? throw new InvalidDataException() };
            return new(record, r.Required(), r.Text(), r.Text(), r.Text(), r.ReadBoolean(), r.Text(), r.Text(), r.Text(),
                r.ReadBoolean() ? new HarnessTargetSymbol(r.Required(), r.Text(), r.Required(), r.Required(), r.Required(),
                    r.Required(), r.Required(), r.Required()) : null, r.Text(),
                r.Items(() => new HarnessDeclarationOwner(r.Text(), r.ReadBoolean())), r.Binding(), r.Http(), r.Text());
        }
    }
}
