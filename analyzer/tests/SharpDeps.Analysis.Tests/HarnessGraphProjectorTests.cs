using Microsoft.CodeAnalysis;
using SharpDeps.Index;

namespace SharpDeps.Analysis.Tests;

public sealed class HarnessGraphProjectorTests : IDisposable
{
    private static readonly Guid Workspace = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private readonly TestSources _sources = new();

    public void Dispose() => _sources.Dispose();

    [Fact]
    public void FileLocalMembersResolveOnlyToTheirOwnFile()
    {
        static string Source(string caller) => $$"""
            file class Worker
            {
                public class Inner
                {
                    public Inner(int value) => Value = value;
                    public int Value { get; }
                    public int Run() => Value;
                }
            }
            partial class Entry { int {{caller}}() => new Worker.Inner(1).Run(); }
            """;
        var (input, documents, index, resolver) = _sources.Analyze([("A.cs", Source("A")), ("B.cs", Source("B"))]);
        var operations = new OperationDependencyCollector(resolver, documents, index, "fixture")
            .Collect([input], TestContext.Current.CancellationToken);
        var project = new HarnessProjectVariant(input.VariantId, HarnessIdentity.ProjectId(Workspace, "Sample.csproj"),
            "Sample", "net11.0", "Debug");
        var graph = Project(new(index, operations.Evidence, operations.Stats, [project]));

        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var entry = Assert.Single(index.Types, t => t.Name == "Entry");
        Assert.Equal(2, entry.Declarations.Count);
        Assert.Contains(index.Members, m => m.Id == Identity.MemberId(input.VariantId, "doc:M:Entry.A"));
        foreach (var name in new[] { ".ctor", "Value", "Run" })
            Assert.Equal(2, graph.Nodes.Count(n => n.Kind == HarnessNodeKind.Member && n.Name == name));
        Assert.Equal(2, graph.Edges.Count(e => e.Kind == "calls"));
        foreach (var call in graph.Edges.Where(e => e.Kind is "calls" or "constructs" or "reads"))
        {
            var caller = Assert.Single(graph.SymbolOccurrences, o => o.Id == call.SourceOccurrenceId);
            var callee = Assert.Single(graph.SymbolOccurrences, o => o.Id == call.TargetOccurrenceId);
            Assert.Equal(caller.Location!.SourceId, callee.Location!.SourceId);
        }
    }

    [Fact]
    public void ConflictingMemberIdsReportBothDeclarationsWithoutPaths()
    {
        var sample = Collect("class A { void Run() { } }\nclass B { void Run() { } }");
        var members = sample.Index.Members;
        var index = sample.Index with { Members = [members[0], members[1] with { Id = members[0].Id }] };
        var collision = Assert.Throws<MemberIdentityCollisionException>(() => Project(sample with { Index = index }));
        Assert.Equal("Sample", collision.Project);
        Assert.Equal("net10.0", collision.TargetFramework);
        Assert.Equal(["A.Run (Sample.cs:1)", "B.Run (Sample.cs:2)"], collision.Declarations.Select(d =>
        {
            var site = Assert.Single(d.Member.Declarations);
            return $"{d.Type}.{d.Member.Name} ({site.RelativePath}:{site.StartLine + 1})";
        }).Order());
    }

    [Fact]
    public void ProjectsActualMemberEvidenceWithSeparateVariantsAndStableLogicalIds()
    {
        var sample = Collect("""
            namespace Sample;
            public partial class Service
            {
                public int Value { get; set; }
                public int Run() { Value = 1; Value += 2; return Value; }
            }
            """, twoVariants: true);
        var sites = new HashSet<(string Key, HarnessSymbolOccurrence Site)>();
        var graph = Project(sample, symbolSites: sites);
        var value = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Value");
        var run = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Run");
        Assert.NotEmpty(value.Signature!);
        Assert.Equal(2, graph.SymbolOccurrences.Count(o => o.LogicalSymbolId == value.Id));
        Assert.Equal(2, graph.Variants.Count);
        var accesses = graph.Edges.Where(e => e.SourceNodeId == run.Id && e.TargetNodeId == value.Id).ToArray();
        Assert.Equal(4, accesses.Count(e => e.Kind == "writes"));
        Assert.Equal(4, accesses.Count(e => e.Kind == "reads"));
        Assert.All(accesses, e =>
        {
            Assert.Equal(HarnessCertainty.Resolved, e.Certainty);
            Assert.Equal("roslyn-operation", e.Producer);
            Assert.Equal("userSource", e.Origin);
            Assert.NotNull(e.Evidence?.RawSpan);
            Assert.NotEmpty(e.Evidence!.ContentHash!);
            var source = Assert.Single(graph.SymbolOccurrences, o => o.Id == e.SourceOccurrenceId);
            var target = Assert.Single(graph.SymbolOccurrences, o => o.Id == e.TargetOccurrenceId);
            Assert.Equal(e.VariantId, source.VariantId);
            Assert.Equal(e.VariantId, target.VariantId);
        });
        Assert.All(graph.SymbolOccurrences.Where(o => o.LogicalSymbolId == run.Id), o => Assert.NotEmpty(o.Declarations!));
        Assert.Contains(sites, r => r.Site.LogicalSymbolId == value.Id && r.Key.StartsWith("mb_", StringComparison.Ordinal));
        var json = JsonSerializer.Serialize(graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope);
        var restored = HarnessGraphContract.Read(json);
        Assert.Equal(graph.Edges.Count, restored.Edges.Count);
        Assert.Equal(value.Signature, Assert.Single(restored.Nodes, n => n.Id == value.Id).Signature);
        var again = Project(sample, generation: 2);
        Assert.Equal(graph.Nodes.Select(n => n.Id), again.Nodes.Select(n => n.Id));
        Assert.Equal(graph.Edges.Select(e => e.Id), again.Edges.Select(e => e.Id));
    }

    [Fact]
    public void ManyExternalCallsKeepEverySiteInOrdinalOrderAndMergeConflictingEvidence()
    {
        var sample = Collect("class Service { void Run() { System.Console.WriteLine(1); } }");
        var call = Assert.Single(sample.Evidence, e => e.Evidence.Kind == "calls");
        var sites = Enumerable.Range(0, 10_000).Select(i => call with
        {
            Evidence = call.Evidence with { PhysicalSpan = call.Evidence.PhysicalSpan! with { Start = i } }
        }).ToArray();
        var conflict = sites[0] with { Evidence = sites[0].Evidence with { Confidence = "candidate" } };
        var projected = new HashSet<(string Key, HarnessSymbolOccurrence Site)>();
        var graph = Project(sample with { Evidence = [.. sites, conflict] }, symbolSites: projected);
        Assert.Equal(sites.Length, graph.Edges.Count);
        Assert.Equal(Enumerable.Range(0, sites.Length), graph.Edges.Select(edge => edge.Evidence!.RawSpan!.Value.Start).Order());
        Assert.Equal(graph.Edges.Select(e => e.Id).Order(StringComparer.Ordinal), graph.Edges.Select(e => e.Id));
        var occurrenceId = Assert.Single(graph.Edges.Select(e => e.TargetOccurrenceId).Distinct());
        var target = Assert.Single(graph.SymbolOccurrences, o => o.Id == occurrenceId);
        Assert.Contains(graph.Nodes, n => n.Id == target.LogicalSymbolId && n.Name == "WriteLine");
        Assert.Equal(call.TargetSymbol!.LegacyMemberId, Assert.Single(projected, r => r.Site.Id == occurrenceId).Key);
        Assert.Equal(0, Assert.Single(graph.Edges, e => e.Certainty == HarnessCertainty.Candidate).Evidence!.RawSpan!.Value.Start);
        Assert.Contains(graph.Diagnostics!, d => d.Code == "roslyn.nonResolvedEvidence" && d.Count == 1);
    }

    [Fact]
    public void PreservesExternalAssemblyIdentityAndReportsUnknownWithoutConfirmedEdges()
    {
        var sample = Collect("""
            public class Service
            {
                public void Run(dynamic value) { System.Console.WriteLine("saved"); value.Missing(); }
            }
            """);
        var graph = Project(sample);
        Assert.Equal(HarnessCoverage.Partial, graph.Coverage);
        Assert.Contains(graph.Diagnostics!, d => d.Code == "roslyn.dynamicReferences" && d.Count > 0);
        var call = Assert.Single(graph.Edges, e => e.Kind == "calls");
        var external = Assert.Single(graph.Nodes, n => n.Id == call.TargetNodeId);
        Assert.Equal(HarnessNodeKind.ExternalSymbol, external.Kind);
        Assert.Contains("WriteLine", external.Signature!);
        Assert.DoesNotContain(graph.Nodes, n => n.Name == "Missing");
        Assert.NotEqual(HarnessIdentity.ExternalSymbolId(Workspace, "A, Version=1.0.0.0", "method", "M:X.Run"),
            HarnessIdentity.ExternalSymbolId(Workspace, "B, Version=1.0.0.0", "method", "M:X.Run"));

        var confirmed = Assert.Single(sample.Evidence, e => e.Evidence.Kind == "calls");
        var candidate = confirmed with { Evidence = confirmed.Evidence with { Confidence = "candidate" } };
        var ambiguous = Project(sample with { Evidence = sample.Evidence.Concat([candidate]).ToArray() });
        Assert.Equal(HarnessCertainty.Candidate, Assert.Single(ambiguous.Edges, e => e.Kind == "calls").Certainty);
        Assert.Equal(HarnessCoverage.Partial, ambiguous.Coverage);
        Assert.Throws<ArgumentException>(() => HarnessGraphProjector.Project(Workspace, "snapshot", 1,
            HarnessCoverage.Partial, [], sample.Index, sample.Evidence, sample.Stats, TestContext.Current.CancellationToken));
        Assert.Throws<OperationCanceledException>(() => HarnessGraphProjector.Project(Workspace, "snapshot", 1,
            HarnessCoverage.Partial, [], sample.Index with { Namespaces = [], Types = [], Members = [] }, [],
            new(0, 0, 0, 0), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void UsesThePropertyAsInitializerOwnerAndOnlyImplicitConstructorsTargetTheType()
    {
        var graph = Project(Collect("""
            class Implicit { }
            class Explicit { public Explicit() { } }
            class Service
            {
                Implicit First { get; } = new();
                Explicit Second { get; } = new();
            }
            """));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var creations = graph.Edges.Where(e => e.Kind == "constructs").ToDictionary(e => nodes[e.SourceNodeId].Name,
            e => nodes[e.TargetNodeId]);
        Assert.Equal("Implicit", creations["First"].Name);
        Assert.Equal(HarnessNodeKind.Type, creations["First"].Kind);
        Assert.Equal(".ctor", creations["Second"].Name);
        Assert.Equal("Explicit", nodes[creations["Second"].ParentId!].Name);
    }

    [Fact]
    public void LocalTargetsAreScopedToTheirDeclarationsEvenInsideOneMethod()
    {
        const string source = """
            class Service
            {
                void Local() { }
                void Run()
                {
                    { void Local() { } Local(); }
                    { void Local<T>() { } Local<int>(); }
                }
                void Other() { void Local() { } Local(); }
            }
            """;
        var graph = Project(Collect(source));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var calls = graph.Edges.Where(e => e.Kind == "calls").ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(3, calls.Select(c => c.TargetNodeId).Distinct().Count());
        foreach (var call in calls)
        {
            var target = Assert.Single(graph.SymbolOccurrences, site => site.Id == call.TargetOccurrenceId);
            var start = target.Location!.RawSpan!.Value.Start;
            Assert.Equal(source.LastIndexOf("void Local", call.Evidence!.RawSpan!.Value.Start, StringComparison.Ordinal), start);
            Assert.NotEqual(call.SourceNodeId, call.TargetNodeId);
        }
        Assert.Equal(graph.Nodes.Select(n => n.Id), Project(Collect("\n" + source)).Nodes.Select(n => n.Id));
    }

    [Fact]
    public void NameofDoesNotPickAnOverloadOrReportAnAmbiguousInvocation()
    {
        var graph = Project(Collect("""
            class Service
            {
                public static void Run() { }
                public static void Run(int n) { }
            }
            class Consumer { string Name() => nameof(Service.Run); }
            """));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var name = Assert.Single(graph.Edges, e => e.Kind == "compileTimeName");
        Assert.Equal("Service", Assert.Single(graph.Nodes, n => n.Id == name.TargetNodeId).Name);
        Assert.DoesNotContain(graph.Edges, e => e.Kind == "calls");
    }

    [Fact]
    public void NameofOnATypeWithBothInstanceAndExtensionOverloadsKeepsOnlyTheQualifier()
    {
        var graph = Project(Collect("""
            class Source<T> { public void Items() {} }
            static class Extras { public static void Items(this Source<int> value, int n) {} }
            class Consumer { string Key() => nameof(Source<int>.Items); }
            """));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var edge = Assert.Single(graph.Edges, e => e.Kind == "compileTimeName");
        Assert.StartsWith("Source", Assert.Single(graph.Nodes, n => n.Id == edge.TargetNodeId).Name);
        Assert.DoesNotContain(graph.Edges, e => e.Kind == "calls");
    }

    [Fact]
    public void BackingFieldAccessIsDistinctFromAPropertyRead()
    {
        var graph = Project(Collect("class Service { string Text => field ??= Get(); string Get() => string.Empty; }"));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var field = Assert.Single(graph.Nodes, n => n.SymbolKind == "field");
        Assert.Contains(graph.Edges, edge => edge.TargetNodeId == field.Id && edge.Kind == "writes");
        Assert.Contains(graph.Edges, edge => edge.TargetNodeId == field.Id && edge.Kind == "reads");
        var text = Assert.Single(graph.Nodes, n => n.Name == "Text");
        Assert.DoesNotContain(graph.Edges, edge => edge.TargetNodeId == text.Id);
        Assert.Contains(graph.Edges, edge => edge.SourceNodeId == text.Id && edge.Kind == "calls");
    }

    [Fact]
    public void SeparatesDelegateInvocationsAndSynthesizedMembersFromUnknownTargets()
    {
        var graph = Project(Collect("""
            delegate int Work();
            record Item(int Value);
            class Service { string Run(Work work, Item item) => work() + item.ToString(); }
            """));
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var targets = graph.Edges.Where(e => e.Kind == "calls").Select(e => nodes[e.TargetNodeId]);
        Assert.Equal(["Item.ToString", "Work.Invoke"], targets.Select(t => $"{nodes[t.ParentId!].Name}.{t.Name}").Order());
    }

    [Fact]
    public void ProjectsEachOwnerOfSharedFieldAndEventDeclarationTokens()
    {
        var sample = Collect("""
            public delegate void D();
            public class C
            {
                [System.Obsolete] public D a, b;
                [System.Obsolete] public event D Changed, Other;
            }
            """, includeDeclarations: true);
        var graph = Project(sample);
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var target = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Type && n.Name == "D");
        foreach (var name in new[] { "a", "b", "Changed", "Other" })
        {
            var owner = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == name);
            var signature = Assert.Single(graph.Edges, e => e.SourceNodeId == owner.Id && e.Kind == "signature");
            Assert.Equal(target.Id, signature.TargetNodeId);
            Assert.Equal("roslyn-declaration", signature.Producer);
            Assert.Equal(HarnessCertainty.Resolved, signature.Certainty);
            Assert.NotNull(signature.Evidence?.RawSpan);
            var attribute = Assert.Single(graph.Edges, e => e.SourceNodeId == owner.Id && e.Kind == "attribute");
            Assert.Contains("ObsoleteAttribute", graph.Nodes.Single(n => n.Id == attribute.TargetNodeId).Signature!);
        }
        Assert.Equal(4, graph.Edges.Count(e => e.Kind == "signature" && e.TargetNodeId == target.Id));
    }

    [Fact]
    public void ProjectsMethodGroupsAsReferencesSeparatelyFromCallsAndEventWrites()
    {
        var sample = Collect("""
            public class Service
            {
                public event System.Action Changed;
                static void Target() { }
                void Handler() { }
                public void Run()
                {
                    System.Action a = Target;
                    System.Action b = new System.Action(Target);
                    Changed += Handler;
                    System.Action<string> outside = System.Console.WriteLine;
                    a();
                    Target();
                }
            }
            """);
        var graph = Project(sample);
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var run = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Run");
        var target = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Target");
        var handler = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Handler");
        var references = graph.Edges.Where(e => e.SourceNodeId == run.Id && e.Kind == "references_member").ToArray();
        Assert.Equal(4, references.Length);
        Assert.Equal(2, references.Count(e => e.TargetNodeId == target.Id));
        Assert.Single(references, e => e.TargetNodeId == handler.Id);
        var external = Assert.Single(references, e => graph.Nodes.Single(n => n.Id == e.TargetNodeId).Kind == HarnessNodeKind.ExternalSymbol);
        Assert.Contains("WriteLine", graph.Nodes.Single(n => n.Id == external.TargetNodeId).Signature!);
        Assert.All(references, edge =>
        {
            Assert.Equal("roslyn-operation", edge.Producer);
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            Assert.NotNull(edge.Evidence?.RawSpan);
            Assert.NotEmpty(edge.Evidence!.ContentHash!);
        });
        Assert.Single(graph.Edges, e => e.SourceNodeId == run.Id && e.TargetNodeId == target.Id && e.Kind == "calls");
        Assert.DoesNotContain(graph.Edges, e => e.TargetNodeId == handler.Id && e.Kind == "calls");
        Assert.DoesNotContain(graph.Edges, e => e.TargetNodeId == external.TargetNodeId && e.Kind == "calls");
        var changed = Assert.Single(graph.Nodes, n => n.Kind == HarnessNodeKind.Member && n.Name == "Changed");
        Assert.Single(graph.Edges, e => e.SourceNodeId == run.Id && e.TargetNodeId == changed.Id && e.Kind == "writes");
    }

    [Fact]
    public void ProjectsMemberDeclarationFactsToDefiningAndExternalOccurrences()
    {
        var sample = Collect("""
            public class Derived : Library.Base<string>, Library.IContract<string>
            {
                public override string Convert(string value) => value;
                string Library.IContract<string>.Convert(string value) => value;
                public override string ToString() => "saved";
            }
            """, twoVariants: true, includeDeclarations: true, referencedSource: """
            namespace Library;
            public class Base<T> { public virtual T Convert(T value) => value; }
            public interface IContract<T> { T Convert(T value); }
            """);
        var graph = Project(sample);
        var facts = graph.Edges.Where(e => e.Kind == "overrides" || e.Kind == "implements" && graph.Nodes.Any(n => n.Id == e.SourceNodeId && n.Kind == HarnessNodeKind.Member)).ToArray();
        Assert.Equal(6, facts.Length);
        Assert.Equal(HarnessCoverage.CompleteWithinScope, graph.Coverage);
        var libraryVariant = Assert.Single(graph.Variants, v => v.ProjectId == HarnessIdentity.ProjectId(Workspace, "Library.csproj"));
        Assert.All(facts, edge =>
        {
            var source = Assert.Single(graph.SymbolOccurrences, o => o.Id == edge.SourceOccurrenceId);
            var target = Assert.Single(graph.SymbolOccurrences, o => o.Id == edge.TargetOccurrenceId);
            Assert.Equal(HarnessNodeKind.Member, Assert.Single(graph.Nodes, n => n.Id == source.LogicalSymbolId).Kind);
            Assert.Equal(edge.VariantId, source.VariantId);
            var targetNode = Assert.Single(graph.Nodes, n => n.Id == target.LogicalSymbolId);
            if (targetNode.Kind == HarnessNodeKind.ExternalSymbol)
            {
                Assert.Equal("ToString", targetNode.Name);
                Assert.Equal(source.VariantId, target.VariantId);
                Assert.Contains("System.Object.ToString", targetNode.Signature!, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(HarnessNodeKind.Member, targetNode.Kind);
                Assert.Equal(libraryVariant.Id, target.VariantId);
                Assert.NotEqual(source.VariantId, target.VariantId);
            }
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            Assert.Equal("roslyn-declaration", edge.Producer);
            Assert.Equal("userSource", edge.Origin);
            Assert.NotNull(edge.Evidence?.RawSpan);
            Assert.NotEmpty(edge.Evidence!.ContentHash!);
        });
        Assert.DoesNotContain(graph.Edges, e => e.Kind is "calls" or "constructs");
        Assert.Equal(facts.Select(e => e.Id), Project(sample, generation: 2).Edges
            .Where(e => e.Kind == "overrides" || e.Kind == "implements" && graph.Nodes.Any(n => n.Id == e.SourceNodeId && n.Kind == HarnessNodeKind.Member)).Select(e => e.Id));
        var restored = HarnessGraphContract.Read(JsonSerializer.Serialize(graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        Assert.Equal(facts.Select(e => e.Id), restored.Edges
            .Where(e => e.Kind == "overrides" || e.Kind == "implements" && graph.Nodes.Any(n => n.Id == e.SourceNodeId && n.Kind == HarnessNodeKind.Member)).Select(e => e.Id));

        var missing = Project(sample with
        {
            Index = sample.Index with { Members = sample.Index.Members.Where(m => m.ProjectVariantId != "library10").ToArray() }
        });
        Assert.Equal(HarnessCoverage.Partial, missing.Coverage);
        Assert.Contains(missing.Diagnostics!, d => d.Code == "roslyn.missingTarget" && d.Count == 4);
        Assert.DoesNotContain(missing.Edges, e => e.Kind == "implements" && missing.Nodes.Any(n => n.Id == e.SourceNodeId && n.Kind == HarnessNodeKind.Member));
    }

    [Fact]
    public void PreservesHttpGetLiteralProvenanceOnMembersWithoutChangingAttributeIdentities()
    {
        const string text = """
            using Microsoft.AspNetCore.Mvc;
            public partial class Endpoints
            {
                [HttpGet("one"), HttpGet(template: "")]
                public partial int Read();
            }
            public partial class Endpoints
            {
                public partial int Read() => 1;
            }
            """;
        var sample = Collect(text, twoVariants: true, includeDeclarations: true);
        var graph = Project(sample);
        var declarations = graph.Edges.Where(edge => edge.HttpGetDeclaration is not null).ToArray();
        Assert.Equal(4, declarations.Length);
        foreach (var edge in declarations)
        {
            var declaration = Assert.IsType<HarnessHttpGetDeclaration>(edge.HttpGetDeclaration);
            Assert.Equal(HarnessHttpGetDeclarationState.Saved, declaration.State);
            Assert.Equal("attribute", edge.Kind);
            Assert.Equal("roslyn-declaration", edge.Producer);
            var evidence = edge.Evidence!;
            var name = evidence.RawSpan!.Value;
            Assert.Equal("HttpGet", text.Substring(name.Start, name.Length));
            var literal = declaration.TemplateSpan!.Value;
            Assert.Equal("\"" + declaration.Template + "\"", text.Substring(literal.Start, literal.Length));
            var source = graph.SymbolOccurrences.Single(occurrence => occurrence.Id == edge.SourceOccurrenceId);
            Assert.Equal(edge.VariantId, source.VariantId);
            Assert.Contains(source.Declarations!, saved => saved.SourceId == evidence.SourceId
                && saved.SourceVersion == evidence.SourceVersion && saved.ContentHash == evidence.ContentHash
                && saved.RawSpan is { } range && range.Start <= name.Start && range.End >= literal.End);
            Assert.True(source.Declarations!.Count > 1);
            Assert.Equal(HarnessNodeKind.ExternalSymbol, graph.Nodes.Single(node => node.Id == edge.TargetNodeId).Kind);
            Assert.Equal(edge.VariantId, graph.SymbolOccurrences.Single(occurrence => occurrence.Id == edge.TargetOccurrenceId).VariantId);
        }
        var plain = Project(sample with { Evidence = sample.Evidence.Select(entry => entry with { HttpGetDeclaration = null }).ToArray() });
        Assert.Equal(plain.Nodes, graph.Nodes);
        Assert.Equal(plain.Edges, graph.Edges.Select(edge => edge with { HttpGetDeclaration = null }));
        Assert.Equal(graph.Edges, Project(sample, generation: 2).Edges);
        Assert.Equal(graph.Edges, HarnessGraphContract.Read(JsonSerializer.Serialize(graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope)).Edges);

        var entry = sample.Evidence.First(entry => entry.HttpGetDeclaration is not null);
        var conflict = entry with { HttpGetDeclaration = entry.HttpGetDeclaration! with { Template = "different" } };
        var conflicted = Project(sample with { Evidence = sample.Evidence.Append(conflict).ToArray() });
        var omission = Assert.Single(conflicted.Edges, edge => edge.HttpGetDeclaration?.State == HarnessHttpGetDeclarationState.Omitted);
        Assert.Equal("semantic-unavailable", omission.HttpGetDeclaration!.OmissionReason);
        Assert.Null(omission.HttpGetDeclaration.Template);
        Assert.Null(omission.HttpGetDeclaration.TemplateSpan);
        Assert.Equal(graph.Coverage, conflicted.Coverage);
        Assert.Equal(conflicted.Edges, Project(sample with { Evidence = sample.Evidence.Append(conflict).Reverse().ToArray() }).Edges);

        var candidate = Project(sample with { Evidence = sample.Evidence.Append(entry with
        { Evidence = entry.Evidence with { Confidence = "candidate" } }).ToArray() });
        Assert.Contains(candidate.Edges, edge => edge.Id == omission.Id && edge.Certainty == HarnessCertainty.Candidate && edge.HttpGetDeclaration is null);
        var foreignSpan = Project(sample with { Evidence = sample.Evidence.Select(value => value == entry ? value with
        { HttpGetDeclaration = value.HttpGetDeclaration! with { TemplateSpan = new(0, 1) } } : value).ToArray() });
        Assert.Contains(foreignSpan.Edges, edge => edge.Id == omission.Id && edge.HttpGetDeclaration is null);
        var missingHash = Project(sample with { Evidence = sample.Evidence.Select(value => value with
        { Evidence = value.Evidence with { SourceContentHash = null! } }).ToArray() });
        Assert.DoesNotContain(missingHash.Edges, edge => edge.HttpGetDeclaration is not null);
    }

    [Fact]
    public void PreservesExtensionBindingWithoutChangingCallIdentityOrDefiningOccurrences()
    {
        var sample = Collect("""
            using System.Collections.Generic;
            using System.Linq;
            using Library;
            public class Service
            {
                public string Run(List<int> items) => items.Convert("saved");
                public int[] Copy(IEnumerable<int> items) => items.ToArray();
                public int[] InstanceCopy(List<int> items) => items.ToArray();
            }
            """, twoVariants: true, referencedSource: """
            namespace Library;
            public static class Extensions
            {
                public static R Convert<T, R>(this System.Collections.Generic.IEnumerable<T> items, R result) => result;
            }
            """);
        var graph = Project(sample);
        var bindings = graph.Edges.Where(edge => edge.ExtensionBinding is not null).ToArray();
        Assert.Equal(4, bindings.Length);
        var library = graph.Variants.Single(v => v.ProjectId == sample.Projects.Single(p => p.Key == "library10").ProjectId);
        foreach (var edge in bindings)
        {
            Assert.Equal("calls", edge.Kind);
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            var binding = Assert.IsType<HarnessExtensionBinding>(edge.ExtensionBinding);
            Assert.Equal(HarnessExtensionBindingState.Saved, binding.State);
            Assert.Contains("IEnumerable<int>", binding.ConstructedMethodDisplay!, StringComparison.Ordinal);
            var target = graph.Nodes.Single(n => n.Id == edge.TargetNodeId);
            var occurrence = graph.SymbolOccurrences.Single(o => o.Id == edge.TargetOccurrenceId);
            if (target.Kind == HarnessNodeKind.ExternalSymbol)
            {
                Assert.Equal(edge.VariantId, occurrence.VariantId);
                Assert.Contains("IEnumerable<int>", binding.ReceiverTypeDisplay!, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("List<int>", binding.ReceiverTypeDisplay!, StringComparison.Ordinal);
                Assert.Equal(library.Id, occurrence.VariantId);
                Assert.Contains("Convert<int, string>", binding.ConstructedMethodDisplay!, StringComparison.Ordinal);
            }
        }
        var instanceOwner = graph.Nodes.Single(node => node.Kind == HarnessNodeKind.Member && node.Name == "InstanceCopy");
        var instanceCalls = graph.Edges.Where(edge => edge.SourceNodeId == instanceOwner.Id && edge.Kind == "calls").ToArray();
        Assert.Equal(2, instanceCalls.Length);
        Assert.All(instanceCalls, edge =>
        {
            Assert.Null(edge.ExtensionBinding);
            var target = graph.Nodes.Single(node => node.Id == edge.TargetNodeId);
            Assert.Equal("ToArray", target.Name);
            Assert.Contains("List", graph.Nodes.Single(node => node.Id == target.ParentId).Name, StringComparison.Ordinal);
        });
        var plain = Project(sample with { Evidence = sample.Evidence.Select(entry => entry with { ExtensionBinding = null }).ToArray() });
        Assert.Equal(plain.Edges, graph.Edges.Select(edge => edge with { ExtensionBinding = null }));
        Assert.Equal(plain.Nodes, graph.Nodes);
        var restored = HarnessGraphContract.Read(JsonSerializer.Serialize(graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        Assert.Equal(graph.Edges, restored.Edges);
        Assert.Equal(graph.Edges, Project(sample, generation: 2).Edges);

        var entry = sample.Evidence.First(value => value.ExtensionBinding is not null);
        var conflict = entry with { ExtensionBinding = entry.ExtensionBinding! with { ReceiverTypeDisplay = "different saved label" } };
        var conflicted = Project(sample with { Evidence = sample.Evidence.Append(conflict).ToArray() });
        var omitted = Assert.Single(conflicted.Edges, edge => edge.ExtensionBinding?.State == HarnessExtensionBindingState.Omitted);
        Assert.Equal("semantic-unavailable", omitted.ExtensionBinding!.OmissionReason);
        Assert.Equal(graph.Coverage, conflicted.Coverage);

        var unavailable = Project(sample with { Evidence = sample.Evidence.Select(value => value with
        { Evidence = value.Evidence with { SourceContentHash = null! } }).ToArray() });
        Assert.DoesNotContain(unavailable.Edges, edge => edge.ExtensionBinding is not null);
        Assert.Equal(graph.Edges.Count, unavailable.Edges.Count);
    }

    [Fact]
    public void ProjectsScopedRegistrationRolesAsCompleteSitesWithDefiningAndExternalVariants()
    {
        var sample = Collect("""
            using Microsoft.Extensions.DependencyInjection;
            public class Startup
            {
                public void Configure(IServiceCollection services)
                {
                    services.AddScoped<Library.IService, Library.Implementation>();
                    services.AddScoped<System.IDisposable, System.IO.MemoryStream>();
                }
            }
            """, twoVariants: true, includeDi: true, referencedSource: """
            namespace Library;
            public interface IService { }
            public sealed class Implementation : IService { }
            """);
        var graph = Project(sample);
        var roles = graph.Edges.Where(edge => edge.Producer == "roslyn-di-registration").ToArray();
        Assert.Equal(4, roles.Length);
        Assert.All(roles, edge =>
        {
            Assert.Equal("registers_scoped", edge.Kind);
            Assert.Equal(HarnessCertainty.Resolved, edge.Certainty);
            Assert.NotNull(edge.Evidence!.RawSpan);
            Assert.NotEmpty(edge.Evidence.ContentHash!);
            var service = graph.Nodes.Single(n => n.Id == edge.SourceNodeId);
            var implementation = graph.Nodes.Single(n => n.Id == edge.TargetNodeId);
            var target = graph.SymbolOccurrences.Single(o => o.Id == edge.TargetOccurrenceId);
            if (implementation.Kind == HarnessNodeKind.ExternalSymbol)
            {
                Assert.EndsWith("IDisposable", service.Name);
                Assert.EndsWith("MemoryStream", implementation.Name);
                Assert.Equal(edge.VariantId, target.VariantId);
            }
            else
            {
                Assert.Equal("Library.IService", service.Name);
                Assert.Equal("Library.Implementation", implementation.Name);
                Assert.Equal(graph.Variants.Single(v => v.ProjectId == sample.Projects.Single(p => p.Key == "library10").ProjectId).Id, target.VariantId);
            }
        });
        var restored = HarnessGraphContract.Read(JsonSerializer.Serialize(graph, HarnessGraphJsonContext.Default.HarnessGraphEnvelope));
        Assert.Equal(roles.Select(edge => edge.Id), restored.Edges.Where(edge => edge.Producer == "roslyn-di-registration").Select(edge => edge.Id));
        Assert.Equal(roles.Select(edge => edge.Id), Project(sample, generation: 2).Edges.Where(edge => edge.Producer == "roslyn-di-registration").Select(edge => edge.Id));

        var pair = sample.Evidence.Where(entry => entry.Producer == "roslyn-di-registration" && entry.TargetIsExternal)
            .GroupBy(entry => (entry.SourceVariantId, entry.Evidence.PhysicalSpan)).First().ToArray();
        Assert.Equal(2, pair.Length);
        foreach (var incomplete in new[]
        {
            pair.Take(1).ToArray(),
            pair.Select(entry => entry.Evidence.Kind == "registers_scoped_service" ? entry with
            { TargetIsExternal = false, TargetSymbol = null, Evidence = entry.Evidence with { TargetEntityId = "missing-type" } } : entry).ToArray()
        })
        {
            var missing = Project(sample with { Evidence = incomplete });
            Assert.Empty(missing.Edges);
            Assert.DoesNotContain(missing.Nodes, node => node.Kind == HarnessNodeKind.ExternalSymbol);
            Assert.Equal(HarnessCoverage.Partial, missing.Coverage);
            Assert.Contains(missing.Diagnostics!, diagnostic => diagnostic.Code == "roslyn.incompleteDiRegistration" && diagnostic.Count == 1);
        }
    }

    [Fact]
    public void ProjectsFactoryImplementationsOpenGenericsAndNestedRegistrationSites()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.DependencyInjection.Extensions;
            public interface IService { }
            public class Controller : IService { }
            public class Other : IService { }
            public interface IRepository<T> { }
            public class EfRepository<T> : IRepository<T> { }
            public static class Services
            {
                static IService Create(System.IServiceProvider sp) => sp.GetRequiredService<Controller>();
                public static void AddApp(this IServiceCollection services)
                {
                    services.AddScoped<IService>(sp => sp.GetRequiredService<Controller>());
                    services.TryAddScoped<IService>(sp => sp.GetService<Controller>()!);
                    services.AddSingleton<IService>(sp => new Controller());
                    services.AddTransient<IService>(sp => ActivatorUtilities.CreateInstance<Controller>(sp));
                    services.AddKeyedScoped<IService>("a", (sp, key) => sp.GetKeyedService<Controller>(key)!);
                    services.AddKeyedSingleton<IService>("b", (sp, key) => sp.GetRequiredKeyedService<Controller>(key));
                    services.AddKeyedTransient<IService>("c", (sp, key) => new Controller());
                    services.AddScoped<IService>(Create);
                    services.TryAddSingleton<IService>(sp => { var controller = sp.GetRequiredService<Controller>(); return controller; });
                    services.AddTransient<IService>(sp => { _ = new Other(); return new Controller(); });
                    services.AddScoped<IService>(sp => sp == null ? new Controller() : new Other());
                    services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
                }
                public static void AddAll(this IServiceCollection services) => services.AddApp();
                public static void Configure(IServiceCollection services) => services.AddAll();
            }
            """;
        var graph = Project(Collect(source, includeDeclarations: true, includeDi: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var direct = graph.Edges.Where(e => e.Producer == "roslyn-di-registration").ToArray();
        var factories = direct.Where(e => nodes[e.SourceNodeId].Name == "IService").ToArray();
        var expected = source.Split('\n').Where(line => line.TrimStart().StartsWith("services.", StringComparison.Ordinal)
            && line.Contains("<IService>", StringComparison.Ordinal)).Select(line => line.Trim().TrimEnd(';')).Order();
        Assert.Equal(expected, factories.Where(e => nodes[e.TargetNodeId].Name == "Controller").Select(Site).Order());
        Assert.All(factories, edge => Assert.Equal(Site(edge).Contains("Scoped", StringComparison.Ordinal)
            ? "registers_scoped" : Site(edge).Contains("Singleton", StringComparison.Ordinal)
                ? "registers_singleton" : "registers_transient", edge.Kind));
        Assert.Contains("new Controller() : new Other()", Site(Assert.Single(factories, e => nodes[e.TargetNodeId].Name == "Other")));
        Assert.Contains(direct, e => nodes[e.SourceNodeId].Name == "IRepository<T>" && nodes[e.TargetNodeId].Name == "EfRepository<T>");
        Assert.Equal(["services.AddAll()", "services.AddApp()"], graph.Edges
            .Where(e => e.Kind == "registers_scoped" && e.Producer == "roslyn-di-summary").Select(Site).Distinct().Order());
        Assert.Contains(graph.Edges, e => e.Kind == "implements" && nodes[e.SourceNodeId].Name == "Controller" &&
            nodes[e.TargetNodeId].Name == "IService");

        string Site(HarnessEdge edge) => source.Substring(edge.Evidence!.RawSpan!.Value.Start, edge.Evidence.RawSpan.Value.Length);
    }

    [Fact]
    public void LinksConfigurationValidatorsAndInjectedOptionsToTheirType()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.Options;
            public class Settings { }
            [OptionsValidator]
            public partial class Validator : IValidateOptions<Settings>
            {
                public ValidateOptionsResult Validate(string name, Settings settings) => ValidateOptionsResult.Success;
            }
            public class Primary(IOptions<Settings> settings) { }
            public class Consumer
            {
                public Consumer(IOptionsMonitor<Settings> settings) { }
                public void Configure(IServiceCollection services, IConfiguration config)
                {
                    services.Configure<Settings>(config.GetSection("Site:Default"));
                    services.AddOptions<Settings>().BindConfiguration("Site:Next");
                }
            }
            """;
        var graph = Project(Collect(source, includeDeclarations: true, includeDi: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var bindings = graph.Edges.Where(e => e.Kind == "binds_options" && nodes[e.TargetNodeId].Name == "Settings").ToArray();
        Assert.Equal(["Configure", "Configure", "Consumer", "Primary", "Validator"],
            bindings.Select(e => nodes[e.SourceNodeId].Name).Order());
        Assert.Equal(["Site:Default", "Site:Next"], bindings.Where(e => nodes[e.SourceNodeId].Name == "Configure")
            .Select(e => source.Substring(e.Evidence!.RawSpan!.Value.Start, e.Evidence.RawSpan.Value.Length).Trim('"')).Order());
    }

    [Fact]
    public void InheritedImplementationUsesDeclaringProject()
    {
        var sample = Collect("public interface IService { void Save(); } public class Service : Base, IService { }",
            includeDeclarations: true, referencedSource: "public class Base { public void Save() { } }");
        var graph = Project(sample);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var edge = Assert.Single(graph.Edges, e => e.Kind == "implements" && nodes[e.SourceNodeId].Name == "Save");
        Assert.Equal("Base", nodes[nodes[edge.SourceNodeId].ParentId!].Name);
        Assert.Equal("IService", nodes[nodes[edge.TargetNodeId].ParentId!].Name);
        Assert.Equal(sample.Projects.Single(p => p.Key == "library10").ProjectId,
            graph.Variants.Single(v => v.Id == edge.VariantId).ProjectId);
    }

    [Fact(DisplayName = "Implicit methods, properties and events resolve to their interface members")]
    public void ImplicitImplementations()
    {
        var graph = Project(Collect("""
            public interface IService { void SaveAsync(); int Id { get; } event System.Action Saved; }
            public class Service : IService
            {
                public void SaveAsync() { }
                public void SaveAsync(int other) { }
                public int Id => 0;
                public event System.Action Saved;
            }
            """, includeDeclarations: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var links = graph.Edges.Where(e => e.Kind == "implements" && nodes[e.SourceNodeId].Kind == HarnessNodeKind.Member);
        Assert.Equal(["Id", "SaveAsync", "Saved"], links.Select(e => nodes[e.SourceNodeId].Name).Order(StringComparer.Ordinal));
        Assert.All(links, e =>
        {
            Assert.Equal(nodes[e.SourceNodeId].Name, nodes[e.TargetNodeId].Name);
            Assert.Equal("IService", nodes[nodes[e.TargetNodeId].ParentId!].Name);
        });
    }

    [Fact(DisplayName = "Typed registrations and HTTP clients connect to minimal API, MVC and SignalR endpoints")]
    public void RoutesAndLifetimes()
    {
        var sample = Collect("""
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using Microsoft.AspNetCore.SignalR;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.DependencyInjection.Extensions;
            using Microsoft.Extensions.Hosting;
            using System.Net.Http;
            using System.Net.Http.Json;
            public interface IService { }
            public class Service : IService { }
            public class Worker : BackgroundService
            {
                protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken token)
                    => System.Threading.Tasks.Task.CompletedTask;
            }
            public class DisplayHub : Hub { }
            public class FeaturesAttribute(params string[] flags) : System.Attribute { }
            [Features("ui", "api")]
            [Route("/api/[controller]")]
            public class DisplaysController
            {
                [HttpGet("{id:int}")]
                public int Read(int id, IHubContext<DisplayHub> hub) => id;
                public void Publish(HttpClient http, int id)
                {
                    http.PostAsJsonAsync("/api/v1/displays/publish", id);
                    http.GetAsync($"api/displays/{id}");
                    http.GetAsync("other");
                }
                public void Configure(IServiceCollection services, IEndpointRouteBuilder app)
                {
                    services.AddScoped<IService,Service>();
                    services.AddSingleton<IService,Service>();
                    services.AddTransient<IService,Service>();
                    services.TryAddScoped<IService,Service>();
                    services.TryAddSingleton<IService,Service>();
                    services.TryAddTransient<IService,Service>();
                    services.AddKeyedScoped<IService,Service>("a");
                    services.AddKeyedSingleton<IService,Service>("b");
                    services.AddKeyedTransient<IService,Service>("c");
                    services.AddHttpClient<IService,Service>();
                    services.AddHostedService<Worker>();
                    var group = app.MapGroup("/api").MapGroup("v1");
                    group.MapPost("/displays/publish", () => "ok");
                    app.MapHub<DisplayHub>("/hubs/displays");
                }
            }
            """, includeDeclarations: true, includeDi: true);
        var graph = Project(sample);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        Assert.Equal(["GET /api/Displays/{id:int}", "HUB /hubs/displays", "POST /api/v1/displays/publish"],
            graph.Edges.Where(e => e.Kind == "maps_route").Select(e => nodes[e.TargetNodeId].Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, graph.Edges.Count(e => e.Kind == "calls_endpoint"));
        Assert.Equal("DisplayHub", nodes[Assert.Single(graph.Edges, e => e.Kind == "uses_hub_context").TargetNodeId].Name);
        foreach (var lifetime in new[] { "scoped", "singleton", "transient" })
            Assert.Equal(3, graph.Edges.Count(e => e.Kind == "registers_" + lifetime));
        Assert.Single(graph.Edges, e => e.Kind == "registers_http_client");
        Assert.Single(graph.Edges, e => e.Kind == "registers_hosted");
    }

    [Fact]
    public void JavaScriptImportsAndCallsPreserveModuleIdentity()
    {
        var sample = Collect("""
            using Microsoft.JSInterop;
            public class Viewer
            {
                public async System.Threading.Tasks.Task Render(IJSRuntime js, string dynamicName)
                {
                    var module = await js.InvokeAsync<IJSObjectReference>("import", "./modules/player.js?version=2");
                    await module.InvokeVoidAsync("play");
                    await module.InvokeAsync<bool>("stop");
                    await js.InvokeVoidAsync("dashboard.refresh");
                    await js.InvokeAsync<string>("format");
                    await js.InvokeVoidAsync("play");
                    await js.InvokeVoidAsync("wrong");
                    await js.InvokeVoidAsync(dynamicName);
                }
            }
            """);
        var documents = _sources.Registry();
        var token = TestContext.Current.CancellationToken;
        var graph = HarnessGraphProjector.Project(Workspace, "snapshot", 1, HarnessCoverage.CompleteWithinScope,
            sample.Projects, sample.Index, sample.Evidence, sample.Stats, token, javaScript:
            [
                Script("Client/wwwroot/modules/player.js", """
                    export async function play() { }
                    export const stop = async () => true;
                    const text = "export function wrong() {}";
                    """),
                Script("wwwroot/other.js", "export function play() {} export function format() {}"),
                Script("wwwroot/global.js", "window.dashboard.refresh = function () {};")
            ]);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var targets = graph.Edges.Where(e => e.Kind == "calls_js").Select(e => nodes[e.TargetNodeId]).ToArray();
        Assert.Equal(["Client/wwwroot/modules/player.js", "dashboard.refresh", "format", "play", "stop"],
            targets.Select(n => n.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Client/wwwroot/modules/player.js", nodes[targets.Single(n => n.Name == "play").ParentId!].Name);
        Assert.DoesNotContain(graph.Nodes, n => n.Name == "wrong");

        var path = Path.Combine(_sources.Root, ".sharpdeps", "index.sqlite");
        var files = sample.Index.Documents.Concat(documents.Documents).Select(d => new IndexFile(
            d.Id, d.RelativePath, "source", d.ContentHash, d.ByteLength!.Value, File.ReadAllText(Path.Combine(_sources.Root, d.RelativePath)).Length));
        using (var writer = IndexWriter.Open(_sources.Root, path, Workspace, true))
            writer.WriteFull(new(graph, files.ToArray(), [], []), token);
        var rows = IndexTools.Query(_sources.Root, path, "relations", JsonSerializer.SerializeToElement(new
        {
            workspaceUuid = Workspace, symbol = "Viewer.Render", edgeKinds = new[] { "calls_js" }
        }), cancellationToken: token);
        Assert.Contains("calls_js Client/wwwroot/modules/player.js.stop", rows, StringComparison.Ordinal);
        var location = IndexTools.Query(_sources.Root, path, "locate", JsonSerializer.SerializeToElement(new
        {
            workspaceUuid = Workspace, queries = new[] { "stop" }
        }), cancellationToken: token);
        Assert.Contains("Client/wwwroot/modules/player.js:2", location, StringComparison.Ordinal);
        Assert.DoesNotContain("wwwroot/other.js.play", rows, StringComparison.Ordinal);

        JavaScriptSource Script(string path, string text)
        {
            var document = documents.Register(_sources.Write(path, text));
            return new(document.Id, path, document.ContentHash, text);
        }
    }

    [Fact]
    public void DynamicComponentsAndNavigationMatchPageRoutes()
    {
        const string markup = """
            @page "/start"
            <DynamicComponent Type="typeof(Details)" />
            <NavLink href="/items/7" />
            <MudNavLink Href="/items/9" />
            """;
        var sample = Collect("""
            #pragma checksum "Page.razor" "{8829d00f-11b8-4213-878b-770e8597ac16}" "01"
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Components.Rendering;
            using Microsoft.AspNetCore.Components.Routing;
            public interface IDialogService
            {
                void ShowAsync<T>() where T : IComponent;
                void Ignore<T>();
            }
            public sealed class Dialog : ComponentBase { }
            public sealed class MudNavLink : ComponentBase { }
            [Route("/items/{id:int}")]
            public sealed class Details : ComponentBase { }
            [Route("/start")]
            public partial class Page : ComponentBase
            {
                void Open(IDialogService dialogs, NavigationManager navigation, int id)
                {
                    dialogs.ShowAsync<Dialog>();
                    dialogs.Ignore<Dialog>();
                    navigation.NavigateTo($"/items/{id}?sort=asc");
                    navigation.NavigateTo("/missing");
                }
                protected override void BuildRenderTree(RenderTreeBuilder b)
                {
                    b.OpenComponent<DynamicComponent>(0);
                    b.AddComponentParameter(1, "Type", typeof(Details));
                    b.CloseComponent();
                    b.OpenComponent<NavLink>(2);
                    b.AddAttribute(3, "href", "/items/7");
                    b.CloseComponent();
                    b.OpenComponent<MudNavLink>(4);
                    b.AddComponentParameter(5, "Href", "/items/9");
                    b.CloseComponent();
                    b.OpenElement(6, "a");
                    b.AddAttribute(7, "href", "/items/7");
                    b.CloseElement();
                }
            }
            """, includeDeclarations: true, razor: markup);
        var graph = Project(sample);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var source = sample.Index.Documents.Single(d => d.RelativePath == "Page.razor").Id;
        Assert.Equal(["Details", "Dialog", "MudNavLink"], graph.Edges.Where(e => e.Kind == "renders_component")
            .Select(e => nodes[e.TargetNodeId].Name).Order());
        var links = graph.Edges.Where(e => e.Kind == "calls_endpoint").ToArray();
        Assert.Equal(3, links.Length);
        Assert.All(links, e => Assert.Equal("GET /items/{id:int}", nodes[e.TargetNodeId].Name));
        Assert.Equal([markup.IndexOf("<NavLink", StringComparison.Ordinal), markup.IndexOf("<MudNavLink", StringComparison.Ordinal)],
            links.Where(e => e.Evidence!.SourceId == source).Select(e => e.Evidence!.RawSpan!.Value.Start).Order());
    }

    [Fact]
    public void TypedHttpClientsComposeOnlyRelativeUrisWithTheirOwnBaseAddress()
    {
        var graph = Project(Collect("""
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Routing;
            using System.Net.Http;
            public static class ApiRoutes { public const string Prefix = "/api/v1"; }
            public class Orders(HttpClient client)
            {
                public void Read(int id) => client.GetAsync($"orders/{id}");
                public void Health() => client.GetAsync("/health");
            }
            public interface IProducts { }
            public class Products(HttpClient client) : IProducts
            {
                public void List() => client.GetAsync("products");
            }
            public class Setup
            {
                public void Bind(IServiceCollection services, IEndpointRouteBuilder app)
                {
                    services.AddHttpClient<Orders>(c => c.BaseAddress = new System.Uri("https://example.test" + ApiRoutes.Prefix + "/"));
                    services.AddHttpClient<IProducts, Products>().ConfigureHttpClient(c =>
                    {
                        c.BaseAddress = new System.Uri("https://example.test/store/old");
                    });
                    app.MapGet(ApiRoutes.Prefix + "/orders/{id:int}", () => 1);
                    app.MapGet("/orders/{id:int}", () => 2);
                    app.MapGet("/store/products", () => 3);
                    app.MapGet("/health", () => 4);
                    app.MapGet(ApiRoutes.Prefix + "/health", () => 5);
                }
                public void Constant(HttpClient http, int id) => http.GetAsync($"{ApiRoutes.Prefix}/orders/{id}");
            }
            """, includeDeclarations: true, includeDi: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        Assert.Equal(["Constant GET /api/v1/orders/{id:int}", "Health GET /health", "List GET /store/products",
            "Read GET /api/v1/orders/{id:int}"], graph.Edges.Where(e => e.Kind == "calls_endpoint")
            .Select(e => nodes[e.SourceNodeId].Name + " " + nodes[e.TargetNodeId].Name).Order());
    }

    [Fact]
    public void ConnectsHubAndClientMethodsByDirectionAndRejectsAmbiguousNames()
    {
        var graph = Project(Collect("""
            using Microsoft.AspNetCore.SignalR;
            using Microsoft.AspNetCore.SignalR.Client;
            public interface INotifications { void Changed(); }
            public class Updates : Hub<INotifications>
            {
                public void Save() { }
                [HubMethodName("ping")] public void SendPing() { }
                public void Duplicate() { }
            }
            public class Other : Hub { public void Duplicate() { } }
            public class Connection
            {
                public void Listen(HubConnection hub)
                {
                    hub.InvokeAsync("Save");
                    hub.InvokeAsync("ping");
                    hub.InvokeAsync("Duplicate");
                    hub.On("Changed", () => { });
                    hub.On("Save", () => { });
                }
            }
            namespace Microsoft.AspNetCore.SignalR.Client
            {
                public class HubConnection { }
                public static class HubConnectionExtensions
                {
                    public static void InvokeAsync(this HubConnection hub, string methodName) { }
                    public static void On(this HubConnection hub, string methodName, System.Action action) { }
                }
            }
            """, includeDeclarations: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        Assert.Equal(["INotifications.Changed", "Updates.Save", "Updates.SendPing"], graph.Edges
            .Where(e => e.Kind == "calls_endpoint")
            .Select(e => nodes[nodes[e.TargetNodeId].ParentId!].Name + "." + nodes[e.TargetNodeId].Name).Order());
    }

    [Fact]
    public void LinksPolymorphicDtosDbSetsAndEntityConfigurations()
    {
        var graph = Project(Collect("""
            using Microsoft.EntityFrameworkCore;
            using System.Text.Json.Serialization;
            [JsonDerivedType(typeof(Order), "order")]
            public abstract class Message { }
            public class Order : Message { }
            public class Database : DbContext { public DbSet<Order> Orders { get; set; } }
            public class Unrelated { public DbSet<Order> Orders { get; set; } }
            public class Mapping : IEntityTypeConfiguration<Order> { }
            namespace Microsoft.EntityFrameworkCore
            {
                public class DbContext { }
                public class DbSet<T> { }
                public interface IEntityTypeConfiguration<T> { }
            }
            """, includeDeclarations: true));
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var dto = Assert.Single(graph.Edges, e => e.Kind == "serializes_polymorphic");
        Assert.Equal(("Message", "Order"), (nodes[dto.SourceNodeId].Name, nodes[dto.TargetNodeId].Name));
        Assert.Equal(["Database", "Mapping"], graph.Edges.Where(e => e.Kind == "persists_entity"
            && nodes[e.TargetNodeId].Name == "Order").Select(e => nodes[e.SourceNodeId].Name).Order());
    }

    [Fact(DisplayName = "Razor partials and injected and rendered dependencies retain markup positions")]
    public void RazorLocations()
    {
        const string markup = "@page \"/display\"\n@inject IService Service\n<Child />\n<Other />\n";
        var sample = Collect("""
            #pragma checksum "Page.razor" "{8829d00f-11b8-4213-878b-770e8597ac16}" "01"
            using Microsoft.AspNetCore.Components;
            using Microsoft.AspNetCore.Components.Rendering;
            public interface IService { }
            public class Child : ComponentBase { }
            public class Other : ComponentBase { }
            [Route("/display")]
            public partial class Page : ComponentBase
            {
                [Inject] public IService Service { get; set; }
                protected override void BuildRenderTree(RenderTreeBuilder builder)
                {
            #line 3 "Page.razor"
                    builder.OpenComponent<Child>(0);
            #line default
                    builder.OpenComponent(1, typeof(Other));
                }
            }
            """, includeDeclarations: true, razor: markup, referencedSource: null);
        var graph = Project(sample);
        var page = graph.Nodes.Single(n => n.Name == "Page");
        var raw = sample.Index.Documents.Single(d => d.RelativePath == "Page.razor");
        var occurrence = graph.SymbolOccurrences.Single(o => o.LogicalSymbolId == page.Id);
        Assert.Equal(raw.Id, occurrence.Location!.SourceId);
        Assert.Contains(occurrence.Declarations!, d => d.SourceId != raw.Id);
        var mapped = graph.Edges.Where(e => e.Kind is "renders_component" or "injects_service").ToArray();
        Assert.Equal(3, mapped.Length);
        Assert.All(mapped, edge =>
        {
            Assert.Equal(page.Id, edge.SourceNodeId);
            Assert.Equal(raw.Id, edge.Evidence!.SourceId);
        });
        Assert.Equal([markup.IndexOf("@inject", StringComparison.Ordinal), markup.IndexOf("<Child", StringComparison.Ordinal),
            markup.IndexOf("<Other", StringComparison.Ordinal)], mapped.Select(e => e.Evidence!.RawSpan!.Value.Start).Order());
        Assert.Contains(graph.Nodes, n => n.Kind == HarnessNodeKind.Route && n.Name == "GET /display");
    }

    [Fact(DisplayName = "Razor declarations map inner line directives even without a checksum")]
    public void RazorDeclarationTree()
    {
        const string markup = "@page \"/editor\"\n@inject IService Drafts\n";
        var sample = Collect("""
            using Microsoft.AspNetCore.Components;
            public interface IService { }
            public partial class Page : ComponentBase
            {
                [Inject] private
            #line (2,9)-(2,17) "Page.razor"
                IService
            #line default
                Drafts { get; set; }
            }
            """, includeDeclarations: true, razor: markup);
        var graph = Project(sample);
        var injection = Assert.Single(graph.Edges, e => e.Kind == "injects_service");
        Assert.Equal(sample.Index.Documents.Single(d => d.RelativePath == "Page.razor").Id, injection.Evidence!.SourceId);
        Assert.Equal(markup.IndexOf("@inject", StringComparison.Ordinal), injection.Evidence.RawSpan!.Value.Start);
    }

    [Fact(DisplayName = "Public API hashes ignore method bodies and include signatures, constants and friend assemblies")]
    public void ApiHashAndOutline()
    {
        const string code = """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Friend")]
            public class Service
            {
                public const int Count = 10;
                private int Internal() => 0;
                public int Read() => 1;
            }
            """;
        var reference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        byte[] Hash(string text) => PublicApiHashBuilder.Compute(CSharpCompilation.Create("App",
            [CSharpSyntaxTree.ParseText(text)], [reference]));
        var hash = Hash(code);
        Assert.Equal(hash, Hash(code.Replace("=> 1", "=> 2")));
        Assert.NotEqual(hash, Hash(code.Replace("Read()", "Read(int value)")));
        Assert.NotEqual(hash, Hash(code.Replace("10", "12")));
        Assert.NotEqual(hash, Hash(code.Replace("Friend", "Other")));
        var graph = Project(Collect(code.Replace("=> 1", new string('\n', 280) + "=> 1")));
        var outline = graph.Nodes.Single(n => n.Name == "Service").Outline;
        Assert.Contains("Read()", outline);
        Assert.DoesNotContain("Internal", outline);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(outline!), 1, 1500);
    }

    [Fact]
    public void PartialTypeOutlineKeepsTheSameMembersWhenGeneratedFilesArriveInReverseOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var a = CSharpSyntaxTree.ParseText("partial class Context {\n" +
            string.Join("\n", Enumerable.Range(0, 100).Select(i => $"public int Property{i} {{ get; }}")) +
            "\n}", path: "A.g.cs", cancellationToken: token);
        var b = CSharpSyntaxTree.ParseText("partial class Context { public int Last { get; } }", path: "B.g.cs", cancellationToken: token);
        var outline = Outline(a, b);
        Assert.Contains("Property0", outline);
        Assert.DoesNotContain("Last", outline);
        Assert.Equal(outline, Outline(b, a));

        string? Outline(params SyntaxTree[] trees)
        {
            var compilation = CSharpCompilation.Create("App", trees, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
            var declarations = trees.Select(t => new SymbolDeclarationLocation(t.FilePath, t.FilePath, 0, t.Length,
                0, 0, t.GetText(token).Lines.Count - 1, 1)).ToArray();
            return SymbolOutlineExtractor.Extract(compilation.GetTypeByMetadataName("Context")!, declarations, token);
        }
    }

    [Fact]
    public void MarksAttributedTestsWithoutChangingMethodIdentity()
    {
        var graph = Project(Collect("""
            public sealed class Cases
            {
                [Xunit.Fact] public void Direct() { }
                [Xunit.TheoryAttribute] public void Parameterized(int x) { }
                [NUnit.Framework.Test] public void Integration() { }
                public void Helper() { }
            }
            namespace NUnit.Framework { public class TestAttribute : System.Attribute { } }
            """, includeDeclarations: true));
        Assert.Equal(["Direct", "Integration", "Parameterized"],
            graph.Nodes.Where(n => n.SymbolKind == "test_method").Select(n => n.Name).Order());
        Assert.Contains(graph.Nodes, n => n.Name == "Helper" && n.SymbolKind == "method");
    }

    private sealed record Sample(SymbolIndex Index, IReadOnlyList<CollectedEvidence> Evidence,
        OperationCollectionStats Stats, IReadOnlyList<HarnessProjectVariant> Projects);

    private HarnessGraphEnvelope Project(Sample sample, long generation = 1,
        ISet<(string Key, HarnessSymbolOccurrence Site)>? symbolSites = null)
        => HarnessGraphProjector.Project(Workspace, "snapshot", generation, HarnessCoverage.CompleteWithinScope,
            sample.Projects, sample.Index, sample.Evidence, sample.Stats, symbolSites: symbolSites);

    private Sample Collect(string text, bool twoVariants = false, bool includeDeclarations = false,
        string? referencedSource = null, bool includeDi = false, string? razor = null)
    {
        var tree = _sources.Parse("Sample.cs", text);
        var references = TestSources.PlatformReferences(includeDi);
        var library = referencedSource is null ? null
            : TestSources.Compile([_sources.Parse("Library.cs", referencedSource)], references, "Library");
        var compilation = TestSources.Compile([tree],
            library is null ? references : references.Append(library.ToMetadataReference()));
        var sampleInputs = twoVariants
            ? new[] { new SymbolIndexInput("sample10", "Sample", compilation), new SymbolIndexInput("sample9", "Sample", compilation) }
            : new[] { new SymbolIndexInput("sample10", "Sample", compilation) };
        var inputs = library is null ? sampleInputs : sampleInputs.Append(new("library10", "Library", library)).ToArray();
        var documents = _sources.Registry();
        if (razor is not null)
        {
            documents.Register(_sources.Write("Page.razor", razor));
            documents.RegisterGenerated("sample10", "Sample", "Razor", "Page_razor.g.cs", tree.FilePath, "sample-hash", text.Length);
        }
        var index = SymbolIndexBuilder.Build(documents, inputs);
        var resolver = new SymbolResolver(inputs.ToDictionary(i => i.VariantId, i =>
        {
            var map = new Dictionary<string, string> { [i.Compilation.AssemblyName!] = i.VariantId };
            if (library is not null) map["Library"] = "library10";
            return (IReadOnlyDictionary<string, string>)map;
        }));
        var collector = new OperationDependencyCollector(resolver, documents, index, "fixture");
        var collected = collector.Collect(inputs);
        var projects = inputs.Select(i => new HarnessProjectVariant(i.VariantId,
            HarnessIdentity.ProjectId(Workspace, i.ProjectName + ".csproj"), i.ProjectName,
            i.VariantId == "sample9" ? "net9.0" : "net10.0", "Debug")).ToArray();
        var evidence = collected.Evidence;
        if (includeDeclarations)
        {
            var declaration = new DeclarationDependencyCollector(resolver, documents, index, "fixture").Collect(inputs);
            evidence = declaration.Concat(evidence).ToArray();
        }
        return new(index, evidence, collected.Stats, projects);
    }
}
