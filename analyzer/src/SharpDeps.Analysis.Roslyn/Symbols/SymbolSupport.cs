namespace SharpDeps.Analysis.Roslyn.Symbols;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Contracts;
using SharpDeps.Analysis.Core.Identity;
using SharpDeps.Analysis.Core.Text;

/// <summary>
/// A generated document cannot be registered under one stable identity. The code
/// distinguishes an unidentified generator from an ambiguous identity (and from the
/// remaining registration conflicts) so a caller can report the cause, not just a
/// bare failure. It stays an <see cref="InvalidOperationException"/> so existing
/// callers keep treating it as an unsupported generated input.
/// </summary>
public sealed class GeneratedDocumentRegistrationException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>The generator identity was empty, so the document cannot be keyed.</summary>
    public const string GeneratorUnidentified = "semantic.generatedDocumentGeneratorUnidentified";

    /// <summary>One workspace tree was claimed by two different generated identities.</summary>
    public const string IdentityAmbiguous = "semantic.generatedDocumentIdentityAmbiguous";

    /// <summary>One identity was reported with two different bodies.</summary>
    public const string BodyConflict = "semantic.generatedDocumentBodyConflict";

    /// <summary>Two distinct identities produced the same virtual path.</summary>
    public const string PathCollision = "semantic.generatedDocumentPathCollision";

    /// <summary>The diagnostic code naming the cause.</summary>
    public string Code { get; } = code;
}

public sealed partial class SourceDocumentRegistry(string rootId, string rootDirectory, string? packageRootId = null)
{
    private readonly string _rootId = rootId;
    private readonly string _rootDirectory = rootDirectory;
    private readonly string _packageRootId = packageRootId ?? rootId;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SourceDocument> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _generatedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SourceDocument> _generatedByIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceDocument> _generatedByTree = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<SourceDocument> Documents => _byPath.Values
        .Concat(_generatedByIdentity.Values)
        .Concat(_packageByIdentity.Values)
        .OrderBy(document => document.RelativePath, StringComparer.Ordinal)
        .ToArray();

    public SourceDocument Register(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (_byPath.TryGetValue(normalized, out var existing)) return existing;

        byte[] bytes;
        try
        {
            using var stream = WorkspaceFile.OpenRead(normalized);
            bytes = WorkspaceFile.Read(stream, stream.Length);
        }
        catch
        {
            bytes = [];
        }

        var hash = bytes.Length == 0 ? "unavailable" : Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (normalized.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
            _razor[normalized] = SourceText.From(new MemoryStream(bytes));
        return RegisterCaptured(normalized, hash, bytes.LongLength);
    }

    internal SourceDocument RegisterCaptured(string normalized, string hash, long length)
    {
        if (_byPath.TryGetValue(normalized, out var existing)) return existing;
        var relativePath = Identity.NormalizeRelativePath(Path.GetRelativePath(_rootDirectory, normalized));
        var id = Identity.DocumentId(_rootId, relativePath, "userSource");
        var document = new SourceDocument(id, relativePath, "userSource", length == 0 ? "unavailable" : hash, length, null);
        _byPath[normalized] = document;
        return document;
    }

    /// <summary>Retains #line coordinates without replacing physical evidence positions.</summary>
    public MappedLocation? MappedLocationFor(SyntaxNode syntax)
        => MappedLocationFor(syntax, syntax.SyntaxTree.GetLineSpan(syntax.Span));

    internal MappedLocation? MappedLocationFor(SyntaxNode syntax, FileLinePositionSpan physical)
    {
        var mapped = syntax.SyntaxTree.GetMappedLineSpan(syntax.Span);
        if (!mapped.IsValid || (!mapped.HasMappedPath && mapped.StartLinePosition == physical.StartLinePosition)) return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(syntax.SyntaxTree.FilePath)) ?? _rootDirectory;
        string fullPath;
        try { fullPath = Path.GetFullPath(mapped.Path, directory); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        return new MappedLocation(Identity.NormalizeRelativePath(Path.GetRelativePath(_rootDirectory, fullPath)),
            mapped.StartLinePosition.Line, mapped.StartLinePosition.Character);
    }

    /// <summary>
    /// Registers a source-generated document under a stable identity: project variant,
    /// generator identity and hint name. The relative path is virtual:
    /// the workspace's obj path never reaches the report, and the generated content is
    /// read from the analysis result, not from the user's repository.
    /// A document whose generator could not be identified is refused: an empty
    /// identity would let two generators that share a hint and a body merge.
    /// </summary>
    /// <param name="fullPath">
    /// The workspace path of the generated document, used only to match compilation
    /// trees of the same variant to this document; null means the document is only
    /// listed in the manifest. It never decides identity, so the same hint emitted
    /// for several variants or by several generators stays a separate document, and
    /// two different bodies under one identity fail loudly instead of merging.
    /// </param>
    public SourceDocument RegisterGenerated(
        string variantKey,
        string projectName,
        string generatorIdentity,
        string hintName,
        string? fullPath,
        string contentHash,
        long byteLength)
    {
        ArgumentNullException.ThrowIfNull(variantKey);
        ArgumentNullException.ThrowIfNull(projectName);
        ArgumentNullException.ThrowIfNull(generatorIdentity);
        ArgumentNullException.ThrowIfNull(hintName);
        if (string.IsNullOrWhiteSpace(generatorIdentity))
            throw new GeneratedDocumentRegistrationException(
                GeneratedDocumentRegistrationException.GeneratorUnidentified,
                $"The generator of the generated document '{hintName}' in '{projectName}' could not be identified"
                + (fullPath is null ? string.Empty : $" from its generated file path '{fullPath}'")
                + "; refusing to index it.");
        var identityKey = string.Join('\u001f', variantKey, projectName, generatorIdentity, hintName);
        if (_generatedByIdentity.TryGetValue(identityKey, out var existing))
        {
            if (existing.ContentHash != contentHash || existing.ByteLength != byteLength)
                throw new GeneratedDocumentRegistrationException(
                    GeneratedDocumentRegistrationException.BodyConflict,
                    $"The generated document '{hintName}' in '{projectName}' was reported with two different bodies under one identity; refusing to merge them.");
            return existing;
        }

        // One workspace tree belongs to one generated identity. A second identity
        // claiming the same tree is ambiguous, so it fails instead of overwriting.
        var treeKey = string.IsNullOrEmpty(fullPath) ? null : TreeKey(variantKey, fullPath);
        if (treeKey is not null && _generatedByTree.TryGetValue(treeKey, out var priorTree))
            throw new GeneratedDocumentRegistrationException(
                GeneratedDocumentRegistrationException.IdentityAmbiguous,
                $"The generated tree '{fullPath}' was reported for two different generated identities "
                + $"('{priorTree.RelativePath}' and '{projectName}/{generatorIdentity}/{hintName}'); refusing to merge them.");

        var path = GeneratedPath(projectName, variantKey, generatorIdentity, hintName, identityKey);
        if (!_generatedPaths.Add(path))
            throw new GeneratedDocumentRegistrationException(GeneratedDocumentRegistrationException.PathCollision,
                $"Generated document path '{path}' collides for distinct identities.");
        var document = new SourceDocument(Identity.DocumentId(_rootId, path, "generatedSource"),
            path, "generatedSource", contentHash, byteLength, null);
        _generatedByIdentity.Add(identityKey, document);
        if (treeKey != null) _generatedByTree.Add(treeKey, document);
        return document;
    }

    /// <summary>
    /// Resolves the document a compilation tree belongs to: the pre-registered
    /// generated document of this variant when the tree is one of its generated
    /// trees, otherwise the physical file. Null when the tree has no path.
    /// </summary>
    public SourceDocument? ResolveTreeDocument(string variantKey, SyntaxTree tree)
    {
        if (string.IsNullOrEmpty(tree.FilePath)) return null;

        var key = TreeKey(variantKey, tree.FilePath);
        return _generatedByTree.TryGetValue(key, out var generated) ? generated
            : _packageByTree.TryGetValue(key, out var package) ? package : Register(tree.FilePath);
    }

    /// <summary>True when the tree is a pre-registered generated tree of this variant.</summary>
    public bool IsGeneratedTree(string variantKey, SyntaxTree tree)
        => !string.IsNullOrEmpty(tree.FilePath)
            && _generatedByTree.ContainsKey(TreeKey(variantKey, tree.FilePath));

    private static string TreeKey(string variantKey, string fullPath)
        => variantKey + "\u001f" + Path.GetFullPath(fullPath);

    private static string GeneratedPath(string project, string variant, string generator, string hint, string identity)
    {
        var suffix = SafeSegment(variant[(variant.IndexOf('|') + 1)..]).Trim('_');
        var path = string.Join('/', new[] { "generated", SanitizeSegment(project), suffix.Length == 0 ? "variant" : suffix }
            .Concat(generator.Split('/').Select(SanitizeSegment)).Append(SanitizeHint(hint)));
        var discriminator = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 4));
        return path.Insert(path.Length - Path.GetExtension(path).Length, "-" + discriminator);
    }

    private static string SafeSegment(string text) => new(text.Select(c =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());

    private static string SanitizeSegment(string value)
    {
        var cleaned = value.Replace('\\', '_').Replace('/', '_').Trim();
        return cleaned.Length == 0 ? "project" : cleaned;
    }

    private static string SanitizeHint(string hintName)
    {
        var segments = hintName
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment is not "." and not "..")
            .ToArray();
        var relative = string.Join('/', segments);
        return relative.Length == 0 ? "document.cs" : relative;
    }
}
