namespace SharpDeps.Analysis.Roslyn.Symbols;

/// <summary>A fail-closed package binding or registration failure, without local cache paths.</summary>
public sealed class PackageDocumentRegistrationException(string code, string message) : InvalidOperationException(message)
{
    public const string ProvenanceUnidentified = "semantic.packageDocumentProvenanceUnidentified";
    public const string IdentityAmbiguous = "semantic.packageDocumentIdentityAmbiguous";
    public const string BodyConflict = "semantic.packageDocumentBodyConflict";
    public const string PathCollision = "semantic.packageDocumentPathCollision";
    public string Code { get; } = code;
}

public sealed partial class SourceDocumentRegistry
{
    /// <summary>Registers an already verified package input. Only stableVariantIdentity decides persistent identity;
    /// variantKey and fullPath are transient compilation lookup keys, never hashed into the document ID.</summary>
    public SourceDocument RegisterPackage(string variantKey, string projectName, string stableVariantIdentity,
        string packageId, string version, string packageRelativePath, string fullPath, string contentHash, long byteLength)
    {
        var label = $"{packageId}/{version}/{packageRelativePath}";
        if (string.IsNullOrWhiteSpace(stableVariantIdentity) || string.IsNullOrWhiteSpace(packageId)
            || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(packageRelativePath))
            throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.ProvenanceUnidentified,
                $"Package '{label}' at RegisterPackage has no identified provenance.");
        var normalizedId = packageId.ToLowerInvariant();
        var identityKey = string.Join('\u001f', stableVariantIdentity, normalizedId, version, packageRelativePath);
        var treeKey = TreeKey(variantKey, fullPath);
        _packages.Identities.TryGetValue(identityKey, out var existing);
        if (_packages.Trees.TryGetValue(treeKey, out var prior) && prior != existing)
            throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.IdentityAmbiguous,
                $"Package '{label}' at RegisterPackage claims a tree already bound to another package identity.");
        if (existing is not null)
        {
            if (existing.ContentHash != contentHash || existing.ByteLength != byteLength)
                throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.BodyConflict,
                    $"Package '{label}' at RegisterPackage has conflicting bodies for one identity.");
            _packages.Trees[treeKey] = existing;
            return existing;
        }
        static string Segment(string text)
        {
            var value = SafeSegment(text);
            return value is "" or "." or ".." ? "document" : value;
        }
        var discriminator = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identityKey)));
        var path = string.Join('/', new[] { "package", Segment(projectName), Segment(stableVariantIdentity),
            Segment(normalizedId), Segment(version), discriminator }
            .Concat(packageRelativePath.Split('/').Select(Segment)));
        return _packages.Add(identityKey, treeKey, path, contentHash, byteLength)
            ?? throw new PackageDocumentRegistrationException(PackageDocumentRegistrationException.PathCollision,
                $"Package '{label}' at RegisterPackage collides with another virtual path.");
    }

    public bool IsPackageTree(string variantKey, SyntaxTree tree)
        => _packages.Contains(variantKey, tree);
}
