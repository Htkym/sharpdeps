namespace SharpDeps.Cli;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using static CliProjectReuse;

internal static class ProjectCache
{
    private const byte CurrentVersion = 18;

    internal sealed record Header(ProjectBuildRecipe Recipe, byte[] ApiHash, GeneratedSourceDocumentInfo[] Generated,
        CliPackageSource.RestorePaths? RestorePaths, PackageInput[] Packages,
        OperationPartition? Operations = null)
    {
        internal static Header From(Cached c) => new(c.Recipe, c.ApiHash, c.Generated, c.RestorePaths, c.Packages, c.Extraction.Operations);
    }

    internal static Header[] Headers(byte[] bytes, CancellationToken token)
    {
        using var reader = new SnapshotDecoder(bytes, token);
        var version = reader.ReadByte();
        if (version is not (14 or 15 or 16 or 17 or CurrentVersion)) throw new InvalidDataException();
        if (reader.Read7BitEncodedInt() != 2)
            return Decode(bytes, token).Select(Header.From).ToArray();
        return [ReadHeader(reader, version)];
    }

    private static void WriteHeader(SnapshotEncoder w, Cached project)
    {
        var recipe = project.Recipe;
        var variant = recipe.Variant;
        w.Text(variant.ProjectName); w.Text(variant.ProjectPath); w.Text(variant.TargetFramework);
        w.Text(variant.Configuration); w.Text(variant.VariantKey); w.Text(variant.LoadState);
        w.Write7BitEncodedInt(variant.GeneratedDocumentCount); w.Text(variant.GeneratedDocumentError);
        w.Write7BitEncodedInt(variant.AddedTransitiveReferences);
        w.Write(variant.CompilationObtained); w.Write7BitEncodedInt(variant.ErrorDiagnosticCount);
        w.Text(variant.FailureReason); w.Text(variant.Kind); w.Text(variant.FirstCompilerErrorCode);
        w.Write7BitEncodedInt(variant.GeneratorErrorCount); w.Text(variant.FirstGeneratorErrorCode);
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
                w.Write7BitEncodedInt(t.Count);
                w.Write7BitEncodedInt(t.Stats.BodiesScanned); w.Write7BitEncodedInt(t.Stats.UnresolvedOperations);
                w.Write7BitEncodedInt(t.Stats.DynamicReferences); w.Write7BitEncodedInt(t.Stats.CandidateOnlySymbols);
                w.Write7BitEncodedInt(t.Stats.ProvenDataReads);
                if (w.Present(t.DeclarationHash)) w.Write(t.DeclarationHash!);
            });
            w.Text(op.Layout);
        }

        void Reference(ReferenceRecipe reference)
        {
            w.Text(reference.Path); w.Items(reference.Aliases, w.Text); w.Write(reference.EmbedInteropTypes);
        }
    }

    private static Header ReadHeader(SnapshotDecoder r, byte version)
    {
        int Number() => r.Read7BitEncodedInt();
        ReportDiagnostic Severity()
        {
            var value = (ReportDiagnostic)Number();
            return Enum.IsDefined(value) ? value : throw new InvalidDataException();
        }
        string[] Strings() => r.RequiredItems(r.Required);
        ReferenceRecipe Reference() => new(r.Required(), Strings(), r.ReadBoolean());
        var variant = new ProjectVariantInfo(r.Required(), r.Required(), r.Text(), r.Required(), r.Required(), r.Required(),
            Number(), r.Text(), Number(), r.ReadBoolean(), Number(),
            r.Text(), r.Required())
        {
            FirstCompilerErrorCode = r.Text(),
            GeneratorErrorCount = version >= 15 ? Number() : 0,
            FirstGeneratorErrorCode = version >= 15 ? r.Text() : null
        };
        if (variant.GeneratorErrorCount > variant.ErrorDiagnosticCount) throw new InvalidDataException();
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
        if (r.ReadBoolean())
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
            new OperationSlice(Number(), new(Number(), Number(), Number(), Number()) { ProvenDataReads = version >= 17 ? Number() : 0 },
                r.ReadBoolean() ? r.ReadBytes(32) : null)), r.Text()) : null;
        return new(recipe, api, generated, restore, packages, operations);
    }

    private readonly record struct Endpoint(string Entity, string? Member, string? CanonicalMember,
        string? Variant, bool External = false, HarnessTargetSymbol? Symbol = null);

    internal static bool Same(Cached left, Cached right, string? edited = null)
    {
        if (edited == null || left.Extraction.Evidence.Where(Outside).SequenceEqual(right.Extraction.Evidence.Where(Outside)))
        {
            var sharedContracts = ReferenceEquals(left.Contracts, right.Contracts);
            (left, right) = (Remaining(left, right), Remaining(right, left));

            Cached Remaining(Cached project, Cached other)
            {
                var source = project.Extraction.Symbols;
                var target = other.Extraction.Symbols;
                return project with
                {
                    Contracts = sharedContracts ? null : project.Contracts,
                    Extraction = project.Extraction with
                    {
                        Evidence = edited == null ? Differing(project.Extraction.Evidence, other.Extraction.Evidence) : [],
                        Symbols = new(Differing(source.Namespaces, target.Namespaces),
                            Differing(source.Types, target.Types), Differing(source.Members, target.Members))
                    }
                };
            }

            static T[] Differing<T>(T[] source, T[] other) where T : class
            {
                if (ReferenceEquals(source, other)) return [];
                if (source.Length != other.Length) return source;
                var count = 0;
                for (var i = 0; i < source.Length; i++)
                    if (!ReferenceEquals(source[i], other[i])) count++;
                if (count == 0) return [];
                if (count == source.Length) return source;
                var result = new T[count];
                var index = 0;
                for (var i = 0; i < source.Length; i++)
                    if (!ReferenceEquals(source[i], other[i])) result[index++] = source[i];
                return result;
            }
        }
        bool Outside(CollectedEvidence row) => row.Evidence.DocumentId != edited;

        using var encoder = new Encoder();
        var expected = encoder.Encode([left], edited).ToArray();
        return encoder.Encode([right], edited).SequenceEqual(expected);
    }

    internal sealed class Encoder : IDisposable
    {
        private readonly MemoryStream output;
        private readonly SnapshotEncoder writer;
        private readonly Dictionary<string, (int Id, Endpoint Value)> endpoints = new(StringComparer.Ordinal);

        internal Encoder(int capacity = 0)
        {
            output = new(capacity);
            writer = new(output);
        }

        internal ReadOnlySpan<byte> Encode(Cached[] projects, string? edited = null)
        {
            writer.Reset();
            endpoints.Clear();
            WriteProjects(writer, endpoints, projects, edited);
            return output.GetBuffer().AsSpan(0, (int)output.Length);
        }

        public void Dispose()
        {
            writer.Dispose();
            output.Dispose();
        }
    }

    private static void WriteProjects(SnapshotEncoder w, Dictionary<string, (int Id, Endpoint Value)> endpoints,
        Cached[] projects, string? edited)
    {
        var nextEndpoint = 0;
        w.Write(CurrentVersion);
        w.Items(projects, project =>
        {
            if (edited != null)
                project = project with
                {
                    Recipe = project.Recipe with { BindingFilter = null },
                    Extraction = project.Extraction with
                    {
                        Operations = null,
                        Evidence = project.Extraction.Evidence.Where(e => e.Evidence.DocumentId != edited).ToArray()
                    }
                };
            WriteHeader(w, project);
            var symbols = project.Extraction.Symbols;
            w.Items(symbols.Namespaces, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.Name);
            });
            w.Items(symbols.Types, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.NamespaceId); w.Text(x.ContainingTypeId);
                w.Text(x.Name); w.Text(x.FullName); w.Text(x.DocumentationId); w.Text(x.Kind); w.Text(x.Accessibility);
                w.Write(x.IsPartial);
                w.Write7BitEncodedInt(x.Arity); w.Items(x.Declarations, Declaration);
                w.Text(x.AssemblyIdentity); w.Text(x.SymbolKey); w.Text(x.Outline);
            });
            w.Items(symbols.Members, x =>
            {
                w.Text(x.Id); w.Text(x.ProjectVariantId); w.Text(x.TypeId); w.Text(x.Kind); w.Text(x.Name);
                w.Text(x.Accessibility); w.Text(x.DocumentationId); w.Write7BitEncodedInt(x.Arity); w.Text(x.Signature);
                w.Items(x.Declarations, Declaration); w.Text(x.HarnessSignature); w.Items(x.HarnessDeclarations, Declaration);
            });
            w.Items(project.Extraction.Evidence, Evidence);
            var stats = project.Extraction.Stats;
            w.Write(stats.BodiesScanned); w.Write(stats.UnresolvedOperations);
            w.Write(stats.DynamicReferences); w.Write(stats.CandidateOnlySymbols);
            w.Write7BitEncodedInt(stats.ProvenDataReads);
            w.Items(project.Extraction.UnboundCalls, c =>
            {
                w.Text(c.Name); w.Text(c.Path); w.Write7BitEncodedInt(c.Line); w.Write7BitEncodedInt(c.Column); w.Write(c.Dynamic); w.Write(c.Test);
            });
            w.Items(project.Contracts, pair =>
            {
                var api = pair.Value;
                w.Text(pair.Key); w.Text(api.Name); w.Text(api.Kind); w.Text(api.Signature);
                w.Text(api.Contract); w.Text(api.Defaults); w.Text(api.Owner);
            });
        });

        void Declaration(SymbolDeclarationLocation x)
        {
            w.Text(x.DocumentId); w.Text(x.RelativePath);
            if (x.DocumentId == edited) Position(0,0,0,0,0,0);
            else Position(x.Start, x.Length, x.StartLine, x.StartCharacter, x.EndLine, x.EndCharacter);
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
            w.Text(endpoint.Entity); w.Text(endpoint.Member); w.Text(endpoint.CanonicalMember);
            w.Text(endpoint.Variant); w.Write(endpoint.External);
            if (w.Present(endpoint.Symbol)) WriteTarget(w, endpoint.Symbol!);
        }

        void Evidence(CollectedEvidence x)
        {
            var e = x.Evidence;
            var derived = e.PhysicalSpan != null && x.Producer is "roslyn-operation" or "roslyn-declaration" or "roslyn-di-registration";
            w.Text(derived ? null : e.Id);
            w.Text(e.RelationId);
            WriteEndpoint(new(e.SourceEntityId, e.SourceMemberId, x.CanonicalSourceMemberId, x.SourceVariantId));
            WriteEndpoint(new(e.TargetEntityId, e.TargetMemberId, x.CanonicalTargetMemberId,
                x.TargetVariantId, x.TargetIsExternal, x.TargetSymbol));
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
            w.Text(e.SourceContentHash); w.Text(e.Confidence); w.Write((byte)(((int)x.Limitation << 1) | (e.PublicSurface ? 1 : 0)));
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
        using var r = new SnapshotDecoder(bytes, token);
        var version = r.ReadByte();
        if (version is not (14 or 15 or 16 or 17 or CurrentVersion)) throw new InvalidDataException();
        var endpoints = new List<Endpoint>();
        var projects = r.RequiredItems(() =>
        {
            var header = ReadHeader(r, version);
            var namespaces = r.RequiredItems(() => new IndexedNamespace(r.Required(), r.Required(), r.Required()));
            var types = r.RequiredItems(() => new IndexedType(r.Required(), r.Required(), r.Text(), r.Text(),
                r.Required(), r.Required(), r.Text(), r.Required(), r.Required(), r.ReadBoolean(),
                N(), r.RequiredItems(Declaration), r.Text(), r.Required(), r.Text()));
            var members = r.RequiredItems(() => new IndexedMember(r.Required(), r.Required(), r.Required(), r.Required(),
                r.Required(), r.Required(), r.Text(), N(), r.Required(), r.RequiredItems(Declaration), r.Text(), r.Items(Declaration)));
            var symbols = new Symbols(namespaces, types, members);
            var evidence = r.RequiredItems(Evidence);
            var stats = new OperationCollectionStats(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32())
                { ProvenDataReads = version >= 17 ? N() : 0 };
            var calls = version < 16 ? [] : r.RequiredItems(() => new UnboundCall(r.Required(), r.Required(), N(), N(), r.ReadBoolean(), r.ReadBoolean()));
            return new Cached(header.Recipe, header.ApiHash, header.Generated,
                new(symbols, evidence, stats, header.Operations) { UnboundCalls = calls }, header.RestorePaths, header.Packages)
            {
                Contracts = version < 18 ? null : r.Items(() => new KeyValuePair<string, ApiSurface>(r.Required(),
                    new(r.Required(), r.Required(), r.Required(), r.Required(), r.Text(), r.Text())))
            };
        });
        if (!r.AtEnd) throw new InvalidDataException();
        return projects;

        int N() => r.Read7BitEncodedInt();
        SymbolDeclarationLocation Declaration() => new(r.Required(), r.Required(), N(), N(), N(), N(), N(), N());
        Endpoint ReadEndpoint()
        {
            var id = N();
            if (id != 0)
                return (uint)(id - 1) < endpoints.Count ? endpoints[id - 1] : throw new InvalidDataException();
            var endpoint = new Endpoint(r.Required(), r.Text(), r.Text(), r.Text(),
                r.ReadBoolean(), r.ReadBoolean() ? ReadTarget(r) : null);
            endpoints.Add(endpoint);
            return endpoint;
        }

        PhysicalSpan? ReadPosition()
        {
            var kind = r.ReadByte();
            if (kind == 0) return null;
            if (kind == 1) return new(N(), N(), N(), N(), N(), N());
            if (kind != 2) throw new InvalidDataException();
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
            var source = ReadEndpoint();
            var target = ReadEndpoint();
            var record = new EvidenceRecord(savedId ?? "", relation,
                source.Entity, target.Entity, source.Member, target.Member,
                r.Required(), r.Required(), r.Required(), ReadPosition(),
                r.ReadBoolean() ? new MappedLocation(r.Required(), N(), N()) : null,
                r.Required(), r.Required(), ReadFlags(out var limitation));
            if (record.RelationId.Length > 2048 || record.Kind.Length > 128 || record.DocumentId.Length > 2048)
                throw new InvalidDataException();
            if (savedId is null) record = record with { Id = EvidenceId(record) ?? throw new InvalidDataException() };
            if (source.Variant == null || source.External || source.Symbol != null) throw new InvalidDataException();
            return new(record, source.Variant, target.Variant, target.External,
                source.CanonicalMember, target.CanonicalMember, r.Text(), target.Symbol, r.Text(),
                r.Items(() => new HarnessDeclarationOwner(r.Text(), r.ReadBoolean())), r.Binding(), r.Http(), r.Text())
                { Limitation = limitation };
        }

        bool ReadFlags(out TargetLimitation limitation)
        {
            var flags = r.ReadByte();
            limitation = (TargetLimitation)(flags >> 1);
            if (limitation > (version < 16 ? TargetLimitation.None : TargetLimitation.SynthesizedMember)) throw new InvalidDataException();
            return (flags & 1) != 0;
        }
    }
}
