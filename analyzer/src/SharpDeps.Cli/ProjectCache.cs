namespace SharpDeps.Cli;

using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Roslyn;
using SharpDeps.Analysis.Roslyn.Evidence;
using SharpDeps.Analysis.Roslyn.Symbols;
using SharpDeps.Index;
using static CliProjectReuse;

internal static class ProjectCache
{
    private const byte CurrentVersion = 10;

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
        var version = reader.ReadByte();
        if (version is < 2 or > CurrentVersion) throw new InvalidDataException();
        if (reader.Read7BitEncodedInt() != 2)
            return Decode(bytes, token).Select(Header.From).ToArray();
        return [version >= 3 ? ReadHeader(reader, version) : LegacyHeader(reader, bytes)];
    }

    private static Header LegacyHeader(SnapshotDecoder reader, byte[] bytes)
    {
        var length = reader.Read7BitEncodedInt();
        var start = checked((int)reader.BaseStream.Position);
        if ((uint)length > bytes.Length - start) throw new InvalidDataException();
        reader.BaseStream.Position += length;
        return JsonSerializer.Deserialize<Header>(bytes.AsSpan(start, length)) ?? throw new InvalidDataException();
    }

    private static void WriteHeader(SnapshotEncoder w, Cached project)
    {
        var recipe = project.Recipe;
        var variant = recipe.Variant;
        w.Text(variant.ProjectName); w.Text(variant.ProjectPath); w.Text(variant.TargetFramework);
        w.Text(variant.Configuration); w.Text(variant.VariantKey); w.Text(variant.LoadState);
        w.Write7BitEncodedInt(variant.DocumentCount); w.Items(variant.Documents, w.Text); w.Write(variant.DocumentsTruncated);
        w.Write7BitEncodedInt(variant.GeneratedDocumentCount); w.Text(variant.GeneratedDocumentError);
        w.Write7BitEncodedInt(variant.MetadataReferenceCount); w.Write7BitEncodedInt(variant.AddedTransitiveReferences);
        w.Write(variant.CompilationObtained); w.Write7BitEncodedInt(variant.ErrorDiagnosticCount);
        w.Text(variant.FailureReason); w.Text(variant.Kind); w.Text(variant.FirstCompilerErrorCode);
        w.Text(recipe.AssemblyName); w.Text(recipe.Output); w.Write7BitEncodedInt((int)recipe.LanguageVersion);
        w.Write7BitEncodedInt((int)recipe.DocumentationMode); w.Items(recipe.Defines, w.Text);
        w.Write7BitEncodedInt((int)recipe.OutputKind); w.Write7BitEncodedInt((int)recipe.Nullable);
        w.Write(recipe.Unsafe); w.Write(recipe.Checked); w.Write7BitEncodedInt((int)recipe.Optimization);
        w.Write7BitEncodedInt((int)recipe.Platform); w.Text(recipe.Main); w.Items(recipe.Usings, w.Text);
        w.Items(recipe.Sources, w.Text); w.Items(recipe.Additional, w.Text); w.Items(recipe.Configs, w.Text);
        w.Items(recipe.Analyzers, w.Text); w.Items(recipe.References, Reference); w.Items(recipe.ProjectReferences, Reference);
        w.Write7BitEncodedInt((int)recipe.ChecksumAlgorithm); w.Write(recipe.SupportsLiteralReuse);
        w.Text(recipe.GeneratorBaseDirectory); w.Text(recipe.GeneratorDeclarations);
        w.Write7BitEncodedInt(recipe.BindingFilter?.Length ?? 0);
        if (recipe.BindingFilter != null) w.Write(recipe.BindingFilter);
        if (w.Present(recipe.Settings))
        {
            var settings = recipe.Settings!;
            w.Write7BitEncodedInt(settings.WarningLevel);
            w.Write7BitEncodedInt((int)settings.General);
            w.Write(settings.ReportSuppressed);
            w.Items(settings.Diagnostics, item => { w.Text(item.Key); w.Write7BitEncodedInt((int)item.Value); });
            w.Items(settings.Features, item => { w.Text(item.Key); w.Text(item.Value); });
        }
        if (project.ApiHash.Length != 32) throw new InvalidDataException();
        w.Write(project.ApiHash);
        w.Items(project.Generated, g =>
        {
            w.Text(g.VariantKey); w.Text(g.ProjectName); w.Text(g.HintName); w.Text(g.FilePath);
            w.Text(g.ContentHash); w.Write(g.ByteLength); w.Text(g.Text); w.Write(g.TextTruncated); w.Text(g.GeneratorIdentity);
        });
        if (w.Present(project.RestorePaths))
        {
            var paths = project.RestorePaths!;
            w.Text(paths.Assets); w.Text(paths.Extensions); w.Text(paths.Packages); w.Text(paths.LockFile);
        }
        w.Items(project.Packages, p =>
        {
            w.Text(p.Path); w.Text(p.SourceId); w.Text(p.EvidenceHash); w.Write7BitEncodedInt(p.Offset);
        });
        if (w.Present(project.Extraction.Operations))
        {
            var op = project.Extraction.Operations!;
            w.Text(op.Declarations);
            w.Items(op.Trees, t =>
            {
                w.Write7BitEncodedInt(t.Primary); w.Write7BitEncodedInt(t.Additional);
                w.Write7BitEncodedInt(t.Stats.BodiesScanned); w.Write7BitEncodedInt(t.Stats.UnresolvedOperations);
                w.Write7BitEncodedInt(t.Stats.DynamicReferences); w.Write7BitEncodedInt(t.Stats.CandidateOnlySymbols);
                w.Items(t.Calls, site =>
                {
                    w.Write7BitEncodedInt(site.Start); w.Write7BitEncodedInt(site.ReceiverLength);
                    w.Write7BitEncodedInt(site.Index); w.Text(site.Method); w.Write((byte)site.Kind);
                });
                if (w.Present(t.DeclarationHash)) w.Write(t.DeclarationHash!);
            });
            w.Text(op.Layout);
            w.Items(op.StringMethods, target => WriteTarget(w, target));
        }

        void Reference(ReferenceRecipe reference)
        {
            w.Text(reference.Path); w.Items(reference.Aliases, w.Text); w.Write(reference.EmbedInteropTypes);
        }
    }

    private static Header ReadHeader(SnapshotDecoder r, byte version)
    {
        int Number() => r.Read7BitEncodedInt();
        CallSiteKind SiteKind()
        {
            var value = (CallSiteKind)r.ReadByte();
            if (!Enum.IsDefined(value) || version < 10 && value > CallSiteKind.Argument) throw new InvalidDataException();
            return value;
        }
        ReportDiagnostic Severity()
        {
            var value = (ReportDiagnostic)Number();
            return Enum.IsDefined(value) ? value : throw new InvalidDataException();
        }
        string[] Strings() => r.RequiredItems(r.Required);
        ReferenceRecipe Reference() => new(r.Required(), Strings(), r.ReadBoolean());
        var variant = new ProjectVariantInfo(r.Required(), r.Required(), r.Text(), r.Required(), r.Required(), r.Required(),
            Number(), Strings(), r.ReadBoolean(), Number(), r.Text(), Number(), Number(), r.ReadBoolean(), Number(),
            r.Text(), r.Required()) { FirstCompilerErrorCode = r.Text() };
        var recipe = new ProjectBuildRecipe(variant, r.Required(), r.Text(), (LanguageVersion)Number(),
            (DocumentationMode)Number(), Strings(), (OutputKind)Number(), (NullableContextOptions)Number(),
            r.ReadBoolean(), r.ReadBoolean(), (OptimizationLevel)Number(), (Platform)Number(), r.Text(),
            Strings(), Strings(), Strings(), Strings(), Strings(), r.RequiredItems(Reference), r.RequiredItems(Reference))
        {
            ChecksumAlgorithm = (SourceHashAlgorithm)Number(), SupportsLiteralReuse = r.ReadBoolean(),
            GeneratorBaseDirectory = r.Text(), GeneratorDeclarations = r.Text(),
            BindingFilter = Number() switch
            {
                0 => null, >= 64 and <= 16384 and var size => r.ReadBytes(size), _ => throw new InvalidDataException()
            }
        };
        if (version < 8) recipe = recipe with { BindingFilter = null };
        if (version >= 4 && r.ReadBoolean())
        {
            var settings = new CompilerSettings(Number(), Severity(), r.ReadBoolean(),
                r.RequiredItems(() => KeyValuePair.Create(r.Required(), Severity())),
                r.RequiredItems(() => KeyValuePair.Create(r.Required(), r.Required())));
            recipe = recipe with { Settings = settings };
        }
        var api = r.ReadBytes(32);
        var generated = r.RequiredItems(() => new GeneratedSourceDocumentInfo(r.Required(), r.Required(), r.Required(),
            r.Text(), r.Required(), r.ReadInt64(), r.Text(), r.ReadBoolean(), r.Required()));
        var restore = r.ReadBoolean() ? new CliPackageSource.RestorePaths(r.Required(), r.Required(), r.Text(), r.Text()) : null;
        var packages = r.RequiredItems(() => new PackageInput(r.Required(), r.Required(), r.Required(), Number()));
        var operations = r.ReadBoolean() ? new OperationPartition(r.Required(), r.RequiredItems(() =>
            new OperationSlice(Number(), Number(), new(Number(), Number(), Number(), Number()),
                version < 6 ? null : r.Items(() => new CallSite(Number(), Number(), Number(), r.Text(), SiteKind())),
                version >= 9 && r.ReadBoolean() ? r.ReadBytes(32) : null)),
            version >= 5 ? r.Text() : null, version < 6 ? null : r.Items(() => ReadTarget(r))) : null;
        return new(recipe, api, generated, restore, packages, operations);
    }

    private readonly record struct Endpoint(string Entity, string? Type, string? Member, string? CanonicalMember,
        string? Variant, string? Namespace, bool External = false, HarnessTargetSymbol? Symbol = null);

    internal static byte[] Encode(Cached[] projects)
    {
        using var output = new MemoryStream();
        return Encode(projects, output).ToArray();
    }

    internal static ReadOnlySpan<byte> Encode(Cached[] projects, MemoryStream output)
    {
        output.SetLength(0);
        using var w = new SnapshotEncoder(output);
        var endpoints = new Dictionary<string, (int Id, Endpoint Value)>(StringComparer.Ordinal);
        var nextEndpoint = 0;
        w.Write(CurrentVersion);
        w.Items(projects, project =>
        {
            WriteHeader(w, project);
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
        return output.GetBuffer().AsSpan(0, (int)output.Length);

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
        void WriteEndpoint(Endpoint endpoint)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(endpoints, endpoint.Member ?? endpoint.Entity, out var found);
            if (found && slot.Value == endpoint)
            {
                w.Write7BitEncodedInt(slot.Id);
                return;
            }
            slot = (++nextEndpoint, endpoint);
            w.Write7BitEncodedInt(0);
            w.Text(endpoint.Entity); w.Text(endpoint.Type); w.Text(endpoint.Member); w.Text(endpoint.CanonicalMember);
            w.Text(endpoint.Variant); w.Text(endpoint.Namespace); w.Write(endpoint.External);
            if (w.Present(endpoint.Symbol)) WriteTarget(w, endpoint.Symbol!);
        }

        void Evidence(CollectedEvidence x)
        {
            var e = x.Evidence;
            var derived = e.PhysicalSpan != null && x.Producer is "roslyn-operation" or "roslyn-declaration" or "roslyn-di-registration";
            w.Text(derived ? null : e.Id);
            w.Text(e.RelationId);
            WriteEndpoint(new(e.SourceEntityId, e.SourceTypeId, e.SourceMemberId, x.CanonicalSourceMemberId,
                x.SourceVariantId, x.SourceNamespaceId));
            WriteEndpoint(new(e.TargetEntityId, e.TargetTypeId, e.TargetMemberId, x.CanonicalTargetMemberId,
                x.TargetVariantId, x.TargetNamespaceId, x.TargetIsExternal, x.TargetSymbol));
            w.Text(e.Kind); w.Text(e.Origin); w.Text(e.DocumentId);
            if (e.PhysicalSpan is not { } p) w.Write((byte)0);
            else if (p.StartLine == p.EndLine && p.StartCharacter + (long)p.Length == p.EndCharacter)
            {
                w.Write((byte)2);
                w.Write7BitEncodedInt(p.Start); w.Write7BitEncodedInt(p.Length);
                w.Write7BitEncodedInt(p.StartLine); w.Write7BitEncodedInt(p.StartCharacter);
            }
            else
            {
                w.Write((byte)1);
                Position(p.Start, p.Length, p.StartLine, p.StartCharacter, p.EndLine, p.EndCharacter);
            }
            if (w.Present(e.MappedLocation) && e.MappedLocation is { } m)
            {
                w.Text(m.RelativePath); w.Write7BitEncodedInt(m.Line); w.Write7BitEncodedInt(m.Character);
            }
            w.Text(e.SourceContentHash); w.Text(e.Confidence); w.Write(e.PublicSurface); w.Text(e.Snippet);
            w.Text(x.Access); w.Text(x.Producer);
            w.Items(x.HarnessDeclarationOwners, o => { w.Text(o.SourceMemberId); w.Write(o.PublicSurface); });
            w.Binding(x.ExtensionBinding); w.Http(x.HttpGetDeclaration); w.Text(x.Route);
        }
    }

    private static void WriteTarget(SnapshotEncoder w, HarnessTargetSymbol s)
    {
        w.Text(s.LegacyTypeId); w.Text(s.LegacyMemberId); w.Text(s.Kind); w.Text(s.Name);
        w.Text(s.CanonicalSignature); w.Text(s.AssemblyIdentity); w.Text(s.TypeCanonicalSignature); w.Text(s.TypeName);
    }

    private static HarnessTargetSymbol ReadTarget(SnapshotDecoder r) =>
        new(r.Required(), r.Text(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required(), r.Required());

    private static string? EvidenceId(EvidenceRecord e) => e.PhysicalSpan is { } p
        ? Identity.EvidenceId(e.RelationId, e.Kind, e.DocumentId, $"{p.StartLine}:{p.StartCharacter}:{p.Length}") : null;

    internal static Cached[] Decode(byte[] bytes, CancellationToken token)
    {
        using var input = new MemoryStream(bytes);
        using var r = new SnapshotDecoder(input, token);
        var version = r.ReadByte();
        if (version is < 2 or > CurrentVersion) throw new InvalidDataException();
        var endpoints = new List<Endpoint>();
        var projects = r.RequiredItems(() =>
        {
            var header = version >= 3 ? ReadHeader(r, version) : LegacyHeader(r, bytes);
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
        Endpoint ReadEndpoint()
        {
            var id = N();
            if (id != 0)
                return (uint)(id - 1) < endpoints.Count ? endpoints[id - 1] : throw new InvalidDataException();
            var endpoint = new Endpoint(r.Required(), r.Text(), r.Text(), r.Text(), r.Text(), r.Text(),
                r.ReadBoolean(), r.ReadBoolean() ? ReadTarget(r) : null);
            endpoints.Add(endpoint);
            return endpoint;
        }

        PhysicalSpan? ReadPosition()
        {
            var kind = r.ReadByte();
            if (kind == 0) return null;
            if (kind == 1) return new(N(), N(), N(), N(), N(), N());
            if (kind != 2 || version < 7) throw new InvalidDataException();
            var start = N();
            var length = N();
            var line = N();
            var column = N();
            return new(start, length, line, column, line, checked(column + length));
        }

        CollectedEvidence Evidence()
        {
            var savedId = r.Text();
            var relation = r.Required();
            var source = version >= 7 ? ReadEndpoint() : default;
            var target = version >= 7 ? ReadEndpoint() : default;
            var record = new EvidenceRecord(savedId ?? "", relation,
                version >= 7 ? source.Entity : r.Required(), version >= 7 ? target.Entity : r.Required(),
                version >= 7 ? source.Type : r.Text(), version >= 7 ? source.Member : r.Text(),
                version >= 7 ? target.Type : r.Text(), version >= 7 ? target.Member : r.Text(),
                r.Required(), r.Required(), r.Required(), ReadPosition(),
                r.ReadBoolean() ? new MappedLocation(r.Required(), N(), N()) : null,
                r.Required(), r.Required(), r.ReadBoolean(), r.Text());
            if (record.RelationId.Length > 2048 || record.Kind.Length > 128 || record.DocumentId.Length > 2048)
                throw new InvalidDataException();
            if (savedId is null) record = record with { Id = EvidenceId(record) ?? throw new InvalidDataException() };
            if (version < 7)
                return new(record, r.Required(), r.Text(), r.Text(), r.Text(), r.ReadBoolean(), r.Text(), r.Text(), r.Text(),
                    r.ReadBoolean() ? ReadTarget(r) : null, r.Text(),
                    r.Items(() => new HarnessDeclarationOwner(r.Text(), r.ReadBoolean())), r.Binding(), r.Http(), r.Text());
            if (source.Variant == null || source.External || source.Symbol != null) throw new InvalidDataException();
            return new(record, source.Variant, source.Namespace, target.Variant, target.Namespace, target.External,
                source.CanonicalMember, target.CanonicalMember, r.Text(), target.Symbol, r.Text(),
                r.Items(() => new HarnessDeclarationOwner(r.Text(), r.ReadBoolean())), r.Binding(), r.Http(), r.Text());
        }
    }
}
