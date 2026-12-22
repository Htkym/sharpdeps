namespace SharpDeps.Index;

using System.Diagnostics.CodeAnalysis;
using System.Text.Unicode;
using NodeKind = SharpDeps.Analysis.Contracts.Harness.HarnessNodeKind;

/// <summary>Pure storage-boundary validation. It proves manifest/graph consistency, not filesystem freshness or trust.</summary>
public static class IndexSnapshotValidator
{
    public const int MaximumSearchFieldUtf16 = 64 * 1024;
    public const int MaximumSearchTextUtf16 = 32 * 1024 * 1024;
    public const int MaximumReuseCatalogUtf16 = 32 * 1024 * 1024;
    public const int MaximumCollectionItems = 1_000_000;
    public const long MaximumInputFileBytes = 64L * 1024 * 1024;
    public const long MaximumInputTotalBytes = 256L * 1024 * 1024;
    public const int MaximumInputFileUtf16 = 64 * 1024 * 1024;
    private const int MaximumPathUtf16 = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void Validate(IndexSnapshot snapshot, CancellationToken token = default)
        => _ = ValidateWithLookups(snapshot, token);

    internal static IndexValidationLookups ValidateWithLookups(IndexSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { var result = ValidateCore(snapshot, token); token.ThrowIfCancellationRequested(); return result; }
        catch (Exception error) when (error is ArgumentException or JsonException or OverflowException or InvalidOperationException)
        { throw InvalidSnapshot("Snapshot data does not satisfy the index contract.", error); }
    }

    public static void ValidateRelativePath(string path)
    {
        Identifier(path, "Relative path", MaximumPathUtf16);
        const string invalid = "Use an owner-normalized workspace-relative path.";
        var rest = path.AsSpan();
        Require(!rest.ContainsAny(':', '\\'), invalid);
        foreach (var range in rest.Split('/'))
            Require(rest[range] is not ("" or "." or ".."), invalid);
    }

    private static readonly System.Buffers.SearchValues<char> Hex = System.Buffers.SearchValues.Create("0123456789abcdef");

    public static void ValidateHash(string hash)
        => Require(hash is not null && hash.Length == 64 && !hash.AsSpan().ContainsAnyExcept(Hex),
            "A lowercase full SHA256 hash is required.");

    private static IndexValidationLookups ValidateCore(IndexSnapshot snapshot, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var graph = snapshot.Graph;
        HarnessGraphContract.ValidateHeader(graph);
        Identifier(graph.SnapshotId, "Snapshot ID");
        var workspace = Guid.ParseExact(graph.WorkspaceId.AsSpan(3), "N");
        var nodes = Unique(graph.Nodes, n => n.Id, "Node", token);
        var variants = Unique(graph.Variants, v => v.Id, "Variant", token);
        var occurrences = Unique(graph.SymbolOccurrences, o => o.Id, "Occurrence", token);
        Count(graph.Edges, "Edge");
        var files = Unique(snapshot.Files, f => f.SourceId, "Source file", token);
        var filesByPath = new Dictionary<string, IndexFile>(files.Count, StringComparer.OrdinalIgnoreCase);
        long inputBytes = 0;
        foreach (var file in Checked(files.Values,token))
        {
            ValidateRelativePath(file.RelativePath); Identifier(file.Kind, "File kind", 128); ValidateHash(file.ContentHash);
            Require(file.ByteLength is >= 0 and <= MaximumInputFileBytes
                && (file.Utf16Length is null || file.Utf16Length is >= 0 and <= MaximumInputFileUtf16),
                "File lengths must be nonnegative and within the selected-input limits.");
            if (!file.Deleted)
            {
                inputBytes = checked(inputBytes + file.ByteLength);
                Require(inputBytes <= MaximumInputTotalBytes, "Live input files exceed the snapshot byte limit.");
            }
            Require(filesByPath.TryAdd(file.RelativePath, file), "File paths must be unique, including case aliases.");
        }
        var storedBodies = new Dictionary<string,string>(StringComparer.Ordinal);
        IndexStoreException? bodyIntegrityError = null;
        Bodies(snapshot.StoredGeneratedBodies, IndexFileKinds.GeneratedSource, b => b.SourceId, b => b.Body);
        Bodies(snapshot.StoredPackageBodies, IndexFileKinds.PackageSource, b => b.SourceId, b => b.Body);
        Require(nodes.TryGetValue(graph.WorkspaceId, out var root) && root.Kind == NodeKind.Workspace
            && root.ParentId is null && graph.Nodes.Count(n => n.Kind == NodeKind.Workspace) == 1,
            "The graph needs exactly its declared workspace root.");
        foreach (var node in Checked(nodes.Values,token))
        {
            Require(Enum.IsDefined(node.Kind), "Unknown node kind.");
            Text(node.Name, "Node name");
            if (node.Anchor is not null)
            {
                Require(node.Kind == NodeKind.Section, "Only sections can declare anchors.");
                Text(node.Anchor, "Section anchor");
            }
            if (node.Signature is not null) Text(node.Signature, "Node signature");
            if (node.ParentId is not null) Require(nodes.ContainsKey(node.ParentId), "Node parent does not exist.");
            switch (node.Kind)
            {
                case NodeKind.Project:
                    HashId(node.Id, "hpr");
                    Require(node.ParentId == graph.WorkspaceId, "A project must belong to the workspace root.");
                    break;
                case var kind when IsSymbol(kind): HashId(node.Id, "hsym"); break;
                case NodeKind.Document: HashId(node.Id, "hdoc"); break;
                case NodeKind.Section: HashId(node.Id, "hsec"); break;
                // SourceFile and snapshot-local Markdown auxiliary IDs have no Core allocation contract.
                // Their owner-provided IDs still pass the unique, bounded identifier/reference checks.
            }
            Location(node.Location);
        }
        var owners = new Dictionary<string, (string? Project, string? Document)>(nodes.Count, StringComparer.Ordinal);
        var pending = new Stack<HarnessNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in Checked(nodes.Keys, token))
        {
            if (owners.ContainsKey(id)) continue;
            seen.Clear();
            var cursor = id;
            (string? Project, string? Document) owner;
            while (!owners.TryGetValue(cursor, out owner))
            {
                token.ThrowIfCancellationRequested();
                Require(seen.Add(cursor) && pending.Count < 4096, "Node parents contain a cycle or exceed the depth limit.");
                var node = nodes[cursor];
                pending.Push(node);
                if (node.ParentId == null) break;
                cursor = node.ParentId;
            }
            while (pending.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                if (node.Kind == NodeKind.Project) owner.Project = node.Id;
                if (node.Kind == NodeKind.Document) owner.Document = node.Id;
                owners.Add(node.Id, owner);
            }
        }
        foreach (var variant in Checked(variants.Values,token))
        {
            Require(nodes.TryGetValue(variant.ProjectId, out var project) && project.Kind == NodeKind.Project,
                "Variant project does not exist.");
            Identifier(variant.TargetFramework, "Target framework", 256); Identifier(variant.Configuration, "Configuration", 256);
            OptionalIdentifier(variant.Platform, "Platform", 256); OptionalIdentifier(variant.RuntimeIdentifier, "Runtime identifier", 256);
            OptionalIdentifier(variant.AnalysisFingerprint, "Analysis fingerprint", 4096);
            Require(variant.Id == HarnessIdentity.VariantId(workspace, variant.ProjectId, variant.TargetFramework,
                variant.Configuration, variant.Platform, variant.RuntimeIdentifier), "Variant identity does not match its selection.");
        }
        foreach (var occurrence in Checked(occurrences.Values,token))
        {
            Require(nodes.TryGetValue(occurrence.LogicalSymbolId, out var logical) && IsSymbol(logical.Kind),
                "Occurrence logical symbol does not exist.");
            Require(variants.TryGetValue(occurrence.VariantId, out var variant), "Occurrence variant does not exist.");
            Require(occurrence.Id == HarnessIdentity.SymbolOccurrenceId(workspace, occurrence.LogicalSymbolId, occurrence.VariantId),
                "Occurrence identity does not match its logical symbol and variant.");
            if (logical.Kind != NodeKind.ExternalSymbol)
                Require(owners[logical.Id].Project == variant.ProjectId, "Occurrence variant belongs to another project.");
            Location(occurrence.Location);
            if (occurrence.Declarations is not { } declarations) continue;
            Count(declarations, "Declarations");
            var unique = declarations.Count > 1 ? new HashSet<HarnessLocation>() : null;
            var primary = occurrence.Location == null;
            foreach (var declaration in declarations)
            {
                token.ThrowIfCancellationRequested();
                Require(declaration != null && unique?.Add(declaration) != false, "Declaration locations must be non-null and unique.");
                primary |= declaration == occurrence.Location;
                Location(declaration);
            }
            Require(primary, "The primary occurrence location must be one of its declared locations.");
        }
        long recipeBytes = 0;
        foreach (var project in snapshot.Projects)
        {
            ValidateRelativePath(project.Path);
            recipeBytes += project.CacheLength;
            Require(project.ApiHash.Length == 32, "Invalid API fingerprint.");
            Require(recipeBytes <= MaximumInputTotalBytes, "Compiler recipes exceed the snapshot budget.");
        }
        Count(snapshot.Catalog, "Reuse catalog");
        if (snapshot.Catalog.Count > 0)
        {
            var catalogOccurrences = Checked(occurrences.Values,token).ToLookup(o => o.LogicalSymbolId);
            long catalogLength = 0;
            foreach (var symbol in Checked(snapshot.Catalog,token))
            {
                Require(symbol is not null, "Reuse catalog symbol cannot be null.");
                Require(nodes.TryGetValue(symbol.NodeId, out var node)
                    && node.Kind is NodeKind.Type or NodeKind.Member or NodeKind.ExternalSymbol,
                    "Reuse catalog must identify a real symbol node.");
                Fields(ref catalogLength, MaximumReuseCatalogUtf16, "Reuse catalog field", "Reuse catalog exceeds its text budget.",
                    true, symbol.FullName, symbol.ShortName, symbol.DocumentationId, symbol.Project, symbol.Namespace, symbol.VariantId, symbol.SourceId);
                Require(!string.IsNullOrWhiteSpace(symbol.FullName) && !string.IsNullOrWhiteSpace(symbol.ShortName),
                    "Reuse catalog needs exact symbol names.");
                var symbolOccurrences = catalogOccurrences[symbol.NodeId];
                if (symbol.VariantId is not null)
                    Require(variants.ContainsKey(symbol.VariantId) && symbolOccurrences.Any(o => o.VariantId == symbol.VariantId),
                        "Reuse catalog variant must identify an actual occurrence.");
                if (symbol.SourceId is not null)
                    Require(files.ContainsKey(symbol.SourceId) && (node.Location?.SourceId == symbol.SourceId
                        || symbolOccurrences.Any(o => (symbol.VariantId is null || o.VariantId == symbol.VariantId)
                            && (o.Location?.SourceId == symbol.SourceId || o.Declarations?.Any(d => d.SourceId == symbol.SourceId) == true))),
                        "Reuse catalog source must identify an actual declaration.");
            }
        }
        var unordered = 0;
        long extensionDisplayLength = 0;
        long httpGetTemplateLength = 0;
        if (graph.Edges.Count < 1024)
            for (var i = 0; i < graph.Edges.Count; i++) ValidateEdge(i);
        else
        {
            try
            {
                Parallel.For(0, graph.Edges.Count, new ParallelOptions { CancellationToken = token }, ValidateEdge);
            }
            catch (AggregateException error)
            {
                token.ThrowIfCancellationRequested();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.Flatten().InnerExceptions[0]);
            }
        }
        if (unordered != 0)
        {
            var edgeIds = new HashSet<string>(graph.Edges.Count, StringComparer.Ordinal);
            foreach (var edge in Checked(graph.Edges,token))
                Require(edgeIds.Add(edge.Id), "Edge IDs must be unique.");
        }

        HarnessSymbolOccurrence? Endpoint(string node, string? id, string mismatch)
        {
            if (id == null)
            {
                Require(nodes.ContainsKey(node), "Edge endpoints do not exist.");
                return null;
            }
            Require(occurrences.TryGetValue(id, out var occurrence) && occurrence.LogicalSymbolId == node, mismatch);
            return occurrence;
        }

        void ValidateEdge(int index)
        {
            token.ThrowIfCancellationRequested();
            var edge = graph.Edges[index];
            Require(edge is not null, "Edge cannot be null.");
            Identifier(edge.Id, "Edge ID");
            if (index != 0 && Volatile.Read(ref unordered) == 0 && string.CompareOrdinal(graph.Edges[index - 1]?.Id, edge.Id) >= 0)
                Interlocked.Exchange(ref unordered, 1);
            Require(Enum.IsDefined(edge.Certainty), "Unknown edge certainty.");
            // Kind/producer are extensible strings in harness-v1, unlike the closed node/certainty enums.
            Identifier(edge.Kind, "Edge kind", 128); Identifier(edge.Producer, "Edge producer", 256);
            OptionalIdentifier(edge.Origin, "Edge origin", 256);
            var source = Endpoint(edge.SourceNodeId, edge.SourceOccurrenceId, "Edge source occurrence does not match its logical endpoint.");
            if (source != null) Require(edge.VariantId == source.VariantId, "Edge variant does not match its source occurrence.");
            else if (edge.VariantId != null) Require(variants.ContainsKey(edge.VariantId), "Edge variant does not exist.");
            var target = Endpoint(edge.TargetNodeId, edge.TargetOccurrenceId, "Edge target occurrence does not match its logical endpoint.");
            if (target != null && source == null && edge.VariantId != null)
                Require(edge.VariantId == target.VariantId, "Selected target occurrence belongs to another variant.");
            Location(edge.Evidence);
            if (edge.ExtensionBinding is { } binding)
            {
                Require(edge.Kind == "calls" && edge.Certainty == HarnessCertainty.Resolved
                    && edge.Producer == "roslyn-operation" && source != null
                    && target != null && edge.Evidence is { RawSpan: not null, ContentHash: not null },
                    "Extension binding metadata needs an occurrence-bound resolved Roslyn call with saved evidence.");
                ValidateBinding(binding, ref extensionDisplayLength);
            }
            if (edge.HttpGetDeclaration is { } declaration)
            {
                Require(edge.Kind == "attribute" && edge.Certainty == HarnessCertainty.Resolved
                    && edge.Producer == "roslyn-declaration" && source != null
                    && nodes[edge.SourceNodeId].Kind == NodeKind.Member
                    && nodes[edge.TargetNodeId].Kind is NodeKind.Type or NodeKind.ExternalSymbol
                    && (target != null || nodes[edge.TargetNodeId].Kind == NodeKind.ExternalSymbol)
                    && edge.Evidence is { RawSpan: { Length: > 0 }, ContentHash: not null },
                    "HttpGet metadata needs a resolved Roslyn member attribute with saved name evidence.");
                var evidence = edge.Evidence!;
                ValidateHttpGet(declaration, source, evidence, files[evidence.SourceId], ref httpGetTemplateLength, token);
            }
        }
        Count(graph.LegacyReferences, "Legacy references");
        var legacy = new HashSet<HarnessLegacyReference>(graph.LegacyReferences.Count);
        foreach (var reference in Checked(graph.LegacyReferences,token))
        {
            Require(reference is not null, "Legacy reference cannot be null.");
            Identifier(reference.LegacyId, "Legacy ID");
            Require(reference.SchemaVersion == 2 && nodes.ContainsKey(reference.NodeId), "Unsupported or dangling legacy reference.");
            Require(legacy.Add(reference), "Legacy references must be unique per occurrence.");
            if (reference.OccurrenceId != null)
                Endpoint(reference.NodeId, reference.OccurrenceId, "Legacy occurrence does not match its logical node.");
        }
        if (graph.Markdown is { } markdown)
        {
            Identifier(markdown.ParserVersion, "Markdown parser version", 256);
            Identifier(markdown.ContractVersion, "Markdown contract version", 128);
            Identifier(markdown.ProfileId, "Markdown profile", 256); ValidateHash(markdown.OptionsHash);
        }
        if (graph.Diagnostics is not null)
        {
            var diagnostics = Unique(graph.Diagnostics, d => d.Code, "Diagnostic", token);
            Require(diagnostics.Values.All(d => d.Count >= 0), "Diagnostic counts cannot be negative.");
        }
        Count(snapshot.Documents, "Documents");
        var documentIds = new HashSet<string>(StringComparer.Ordinal);
        var documentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explicitIds = new HashSet<string>(StringComparer.Ordinal);
        var sectionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in Checked(snapshot.Documents,token))
        {
            Require(document is not null && document.DocumentUuid != Guid.Empty, "A persisted document UUID is required.");
            ValidateRelativePath(document.RelativePath); ValidateHash(document.ContentHash); ValidateHash(document.OptionsHash);
            Identifier(document.ScopeId, "Document scope");
            Identifier(document.ParserVersion, "Document parser version", 256);
            Identifier(document.ContractVersion, "Document contract version", 128);
            Identifier(document.ProfileId, "Document profile", 256);
            if (document.ExplicitId is not null)
            {
                Identifier(document.ExplicitId, "Explicit document ID");
                Require(explicitIds.Add(document.ExplicitId), "Explicit document IDs must be unique.");
            }
            var id = HarnessIdentity.DocumentId(workspace, document.DocumentUuid);
            Require(documentIds.Add(id) && documentPaths.Add(document.RelativePath), "Document UUIDs and paths must be unique.");
            Require(filesByPath.TryGetValue(document.RelativePath, out var file) && !file.Deleted
                && file.ContentHash == document.ContentHash, "Document does not match a live manifest file.");
            Require(graph.Markdown is { } stamp && stamp.ParserVersion == document.ParserVersion
                && stamp.ContractVersion == document.ContractVersion && stamp.ProfileId == document.ProfileId
                && stamp.OptionsHash == document.OptionsHash, "Document parser/profile/options stamps do not match the graph.");
            if (snapshot.Partition?.Retained.ContainsKey(document.DocumentUuid) == true) continue;
            Require(nodes.TryGetValue(id, out var node) && node.Kind == NodeKind.Document
                && node.Location?.SourceId == file.SourceId && node.Location.ContentHash == document.ContentHash,
                "Document identity does not match its graph node/source.");
            if (file.Utf16Length is { } length)
                Require(node.Location.RawSpan == new HarnessRawSpan(0, length), "Document graph span must cover its complete raw source.");
            Count(document.Sections, "Document sections");
            var localKeys = new HashSet<string>(StringComparer.Ordinal);
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in Checked(document.Sections,token))
            {
                Require(section is not null, "Section identity cannot be null.");
                Identifier(section.LocalKey, "Section local key"); Identifier(section.Token, "Section token");
                Require(localKeys.Add(section.LocalKey) && tokens.Add(section.Token), "Section local keys and tokens must be unique per document.");
                if (section.HeadingKey is not null) Text(section.HeadingKey, "Section heading key");
                if (section.BodyHash is not null) ValidateHash(section.BodyHash);
                var sectionId = HarnessIdentity.SectionId(workspace, id, section.Token);
                Require(sectionIds.Add(sectionId) && nodes.TryGetValue(sectionId, out var sectionNode)
                    && sectionNode.Kind == NodeKind.Section && owners[sectionId].Document == id
                    && sectionNode.Location?.SourceId == file.SourceId, "Section token does not match its graph document/source.");
            }
        }
        foreach (var node in Checked(graph.Nodes,token))
            Require((node.Kind != NodeKind.Document || documentIds.Contains(node.Id))
                && (node.Kind != NodeKind.Section || sectionIds.Contains(node.Id)),
                "Graph documents and sections must have corresponding persisted identities.");
        Count(snapshot.Aliases, "Aliases");
        var aliases = new HashSet<(string Kind, string Old, string New)>();
        foreach (var alias in Checked(snapshot.Aliases,token))
        {
            Require(alias is not null, "Alias cannot be null.");
            Identifier(alias.Kind, "Alias kind", 128); Identifier(alias.OldId, "Alias old ID"); Identifier(alias.NewId, "Alias new ID");
            Identifier(alias.Reason, "Alias reason", 4096);
            Require(Enum.IsDefined(alias.Certainty) && nodes.ContainsKey(alias.NewId), "Alias certainty or target is invalid.");
            Require(aliases.Add((alias.Kind, alias.OldId, alias.NewId)), "Aliases must be unique.");
        }
        var search = Unique(snapshot.SearchText, s => s.NodeId, "Search node", token);
        long searchLength = snapshot.DeferredSearchLength ?? 0;
        Require(searchLength is >= 0 and <= MaximumSearchTextUtf16, "Invalid deferred search size.");
        foreach (var row in Checked(search.Values,token))
        {
            Require(nodes.ContainsKey(row.NodeId), "Search node does not exist.");
            Fields(ref searchLength, MaximumSearchTextUtf16, "Search field", "Selected search text exceeds the snapshot limit.",
                false, row.Name, row.Signature, row.Heading, row.Body, row.Path);
            if (row.Path.Length != 0 && !filesByPath.ContainsKey(row.Path)) ValidateRelativePath(row.Path);
        }
        token.ThrowIfCancellationRequested();
        if (bodyIntegrityError is not null)
            throw bodyIntegrityError;

        return new(nodes, files, filesByPath, search, storedBodies);

        void Fields(ref long total, int limit, string label, string overflow, bool optional, params ReadOnlySpan<string?> fields)
        {
            foreach (var value in fields)
            {
                token.ThrowIfCancellationRequested();
                if (value == null && optional) continue;
                Text(value, label);
                total = checked(total + value.Length);
                Require(total <= limit, overflow);
            }
        }

        void Bodies<T>(IReadOnlyList<T> values, string kind, Func<T,string> id, Func<T,string> text) where T : class
        {
            var generated = kind == IndexFileKinds.GeneratedSource;
            var inputs = Checked(files.Values.Where(f => !f.Deleted && f.Kind == kind),token);
            if (generated)
                foreach (var file in inputs)
                    Require(file.Utf16Length != null, "A generated input must record its UTF-16 length.");
            var bodies = Unique(values,id,generated ? "Generated body" : "Package body",token);
            var name = generated ? "generated" : "package";
            var missing = $"A stored {name} body must belong to a live {name} input.";
            var empty = $"A stored {name} body cannot be null.";
            foreach (var (source, value) in Checked(bodies,token))
            {
                Require(files.TryGetValue(source, out var file) && file.Kind == kind && !file.Deleted, missing);
                var body = text(value);
                Require(body != null, empty);
                storedBodies.Add(source, body);
                var bytes = StrictUtf8.GetBytes(body);
                var lengthMismatch = bytes.LongLength != file.ByteLength || body.Length != file.Utf16Length;
                if (!lengthMismatch && Convert.ToHexStringLower(SHA256.HashData(bytes)) == file.ContentHash) continue;
                bodyIntegrityError ??= generated
                    ? new("INDEX_GENERATED_BODY_INVALID", "A stored generated body must match its input " +
                        (lengthMismatch ? "byte and UTF-16 lengths." : "content hash."))
                    : new("INDEX_PACKAGE_BODY_INVALID", "A stored package body must match its input hash and lengths.");
            }
            foreach (var file in inputs)
                Require(file.Utf16Length != null && bodies.ContainsKey(file.SourceId), generated
                    ? "A live generated input must carry its stored body; a hash alone is not a complete index."
                    : "A live package input must carry its length and stored body; a hash alone is not a complete index.");
        }

        void Location(HarnessLocation? location)
        {
            token.ThrowIfCancellationRequested();
            if (location is null) return;
            if (!files.TryGetValue(location.SourceId ?? "", out var file))
                Identifier(location.SourceId!, "Location source ID");
            Require(file is { Deleted: false }, "Location source is not a live manifest file.");
            Require(location.ContentHash == file.ContentHash, "Location content hash differs from its manifest source.");
            if (location.SourceVersion is not null && location.SourceVersion != file.ContentHash)
                Text(location.SourceVersion, "Source version", 4096);
            if (location.RawSpan is { } span)
                Require(Within(span,file), "Location range exceeds the original UTF-16 source.");
        }
    }

    private static void ValidateBinding(HarnessExtensionBinding binding, ref long total)
    {
        Require(Enum.IsDefined(binding.State), "Unknown extension binding state.");
        if (binding.State == HarnessExtensionBindingState.Saved)
        {
            Require(binding.OmissionReason is null, "Saved extension binding metadata cannot have an omission reason.");
            Identifier(binding.ReceiverTypeDisplay!, "Extension receiver display", HarnessExtensionBinding.MaximumReceiverDisplayUtf16);
            Identifier(binding.ConstructedMethodDisplay!, "Extension method display", HarnessExtensionBinding.MaximumMethodDisplayUtf16);
            var length = binding.ReceiverTypeDisplay!.Length + binding.ConstructedMethodDisplay!.Length;
            Require(Interlocked.Add(ref total, length) <= HarnessExtensionBinding.MaximumSnapshotDisplayUtf16,
                "Extension binding displays exceed the snapshot text budget.");
        }
        else
            Require(binding.ReceiverTypeDisplay is null && binding.ConstructedMethodDisplay is null
                && binding.OmissionReason is "unsupported-type" or "metadata-budget" or "semantic-unavailable",
                "Omitted extension binding metadata needs only a supported omission reason.");
    }

    private static void ValidateHttpGet(HarnessHttpGetDeclaration http, HarnessSymbolOccurrence source,
        HarnessLocation evidence, IndexFile file, ref long total, CancellationToken token)
    {
        var nameSpan = evidence.RawSpan!.Value;
        Require(DeclaredThrough(nameSpan.End),
            "HttpGet name evidence must belong to its saved member declaration.");
        Require(Enum.IsDefined(http.State), "Unknown HttpGet declaration state.");
        if (http.State == HarnessHttpGetDeclarationState.Saved)
        {
            Require(http.OmissionReason is null && http.TemplateSpan is not null,
                "Saved HttpGet metadata needs its complete template and literal span only.");
            Text(http.Template!, "HttpGet template", HarnessHttpGetDeclaration.MaximumTemplateUtf16);
            Require(!ContainsControlCharacters(http.Template), "HttpGet template cannot contain control characters.");
            var literal = http.TemplateSpan!.Value;
            Require(literal.Length is > 0 and <= HarnessHttpGetDeclaration.MaximumLiteralSpanUtf16
                && literal.Start >= nameSpan.End && Within(literal, file),
                "HttpGet literal range must follow its attribute name within the original UTF-16 source.");
            Require(DeclaredThrough(literal.End),
                "HttpGet literal evidence must belong to its saved member declaration.");
            Require(Interlocked.Add(ref total, http.Template!.Length) <= HarnessHttpGetDeclaration.MaximumSnapshotTemplateUtf16,
                "HttpGet templates exceed the snapshot text budget.");
        }
        else
            Require(http.Template is null && http.TemplateSpan is null
                && http.OmissionReason is "no-template" or "nonliteral-template" or "metadata-budget" or "semantic-unavailable",
                "Omitted HttpGet metadata needs only a supported omission reason.");

        bool DeclaredThrough(int end)
        {
            return Covers(source.Location) || source.Declarations?.Any(Covers) == true;

            bool Covers(HarnessLocation? location)
            {
                token.ThrowIfCancellationRequested();
                return location is { RawSpan: { } range } && range.Start <= nameSpan.Start && range.End >= end
                    && location.SourceId == evidence.SourceId && location.SourceVersion == evidence.SourceVersion
                    && location.ContentHash == evidence.ContentHash;
            }
        }
    }

    private static bool Within(HarnessRawSpan span, IndexFile file) => span.Start >= 0 && span.Length >= 0
        && (long)span.Start + span.Length <= (file.Utf16Length ?? int.MaxValue);

    private static bool IsSymbol(NodeKind kind)
        => kind is NodeKind.Namespace or NodeKind.Type or NodeKind.Member or NodeKind.Route or NodeKind.ExternalSymbol;

    private static Dictionary<string, T> Unique<T>(IReadOnlyList<T> values, Func<T, string> key, string label, CancellationToken token) where T : class
    {
        Count(values, label);
        var result = new Dictionary<string, T>(values.Count, StringComparer.Ordinal);
        var identityLabel = label + " ID";
        foreach (var value in Checked(values,token))
        {
            if (value is null) throw InvalidSnapshot(label + " cannot be null.");
            var id = key(value); Identifier(id, identityLabel);
            if (!result.TryAdd(id, value)) throw InvalidSnapshot(label + " IDs must be unique.");
        }
        return result;
    }

    private static IEnumerable<T> Checked<T>(IEnumerable<T> values, CancellationToken token)
    {
        foreach (var value in values)
        {
            token.ThrowIfCancellationRequested();
            yield return value;
        }
    }

    private static void Count<T>(IReadOnlyList<T> values, string label)
    {
        if (values == null || values.Count > MaximumCollectionItems) throw InvalidSnapshot(label + " must be present and bounded.");
    }

    private static void HashId(string id, string prefix)
        => Require(id.Length == prefix.Length + 65 && id.StartsWith(prefix, StringComparison.Ordinal) && id[prefix.Length] == '_'
            && !id.AsSpan(prefix.Length + 1).ContainsAnyExcept(Hex), "Non-canonical harness identity.");

    private static void OptionalIdentifier(string? value, string label, int limit)
    {
        if (value is not null) Identifier(value, label, limit);
    }

    private static void Identifier(string value, string label, int limit = 2048)
    {
        if (value is { Length: > 0 } && value.Length <= limit && value[0] != ' ' && value[^1] != ' ' &&
            PrintableAscii(value)) return;
        Text(value, label, limit);
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || ContainsControlCharacters(value.AsSpan()))
            throw InvalidSnapshot(label + " must be nonempty and owner-normalized.");
    }

    private static bool PrintableAscii(string value) => !value.AsSpan().ContainsAnyExceptInRange(' ', '~');

    internal static bool ContainsControlCharacters(ReadOnlySpan<char> value)
        => value.ContainsAnyInRange('\0', '\u001f') || value.ContainsAnyInRange('\u007f', '\u009f');

    private static void Text([NotNull] string? value, string label, int limit = MaximumSearchFieldUtf16)
    {
        if (value is null || value.Length > limit || value.Contains('\0'))
            throw InvalidSnapshot(label + " must be present and bounded without NUL.");
        if (!Utf16.IsValid(value))
            throw InvalidSnapshot(label + " contains invalid UTF-16.");
    }

    internal static IndexStoreException InvalidSnapshot(string message, Exception? inner = null)
        => new("INDEX_INVALID_SNAPSHOT", message, inner);

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw InvalidSnapshot(message);
    }
}

internal sealed record IndexValidationLookups(Dictionary<string, HarnessNode> Nodes,
    Dictionary<string, IndexFile> Files, Dictionary<string, IndexFile> FilesByPath,
    Dictionary<string, IndexSearchText> Search, Dictionary<string, string> StoredBodies);
