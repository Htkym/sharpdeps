namespace SharpDeps.Analysis.Core.Identity;

using System.Security.Cryptography;
using System.Text;

public static class Identity
{
    /// <summary>Field separator that cannot appear in a path, a symbol name, or a doc id.</summary>
    private const char UnitSeparator = '\u001f';

    private const int HashLength = 16;

    private static string Hash(string prefix, params ReadOnlySpan<string> parts)
    {
        var capacity = 0;
        foreach (var part in parts)
        {
            var value = part.AsSpan();
            capacity = checked(capacity + 1 + (value.Length < 256
                ? Encoding.UTF8.GetMaxByteCount(value.Length) : Encoding.UTF8.GetByteCount(value)));
        }
        Span<byte> buffer = capacity <= 2048 ? stackalloc byte[capacity] : new byte[capacity];
        var length = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (i != 0) buffer[length++] = (byte)UnitSeparator;
            length += Encoding.UTF8.GetBytes(parts[i].AsSpan(), buffer[length..]);
        }
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer[..length], digest);
        return FormatId(prefix, digest[..(HashLength / 2)]);
    }

    internal static string FormatId(string prefix, ReadOnlySpan<byte> digest)
    {
        Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
        if (!Convert.TryToHexStringLower(digest, hex, out var length)) throw new ArgumentOutOfRangeException(nameof(digest));
        return string.Concat(prefix.AsSpan(), "_", hex[..length]);
    }

    public static string NormalizeRelativePath(string relativePath)
        => relativePath.Replace('\\', '/').TrimEnd('/');

    /// <summary>Stable key for a type declaration; documentation id first, structural key second.</summary>
    public static string TypeKey(
        string? documentationId,
        string? namespaceName,
        IReadOnlyList<string>? containingTypes,
        string name,
        int arity = 0)
    {
        if (!string.IsNullOrWhiteSpace(documentationId))
        {
            return "doc:" + documentationId.Trim();
        }

        var chain = new List<string>(containingTypes ?? []);
        chain.Add(name);
        return $"sig:{namespaceName ?? string.Empty}|{string.Join('.', chain)}`{arity}";
    }

    public static string MemberKey(
        string? documentationId,
        string containingTypeKey,
        string name,
        IReadOnlyList<string>? parameterTypes = null)
    {
        if (!string.IsNullOrWhiteSpace(documentationId))
        {
            return "doc:" + documentationId.Trim();
        }

        var parameters = string.Join(",", (parameterTypes ?? []).Select(type => type.Trim()));
        return $"sig:{containingTypeKey}|{name}({parameters})";
    }

    public static string WorkspaceRootId(string rootPath)
        => Hash("wrk", "root", NormalizeRelativePath(rootPath));

    public static string ProjectLogicalId(string rootId, string projectRelativePath)
        => Hash("prj", rootId, NormalizeRelativePath(projectRelativePath));

    public static string ProjectVariantId(
        string logicalId,
        string targetFramework,
        string configuration,
        string? platform)
        => Hash(
            "var",
            logicalId,
            targetFramework.Trim().ToLowerInvariant(),
            configuration.Trim().ToLowerInvariant(),
            (platform ?? string.Empty).Trim().ToLowerInvariant());

    public static string NamespaceId(string variantId, string namespaceName)
        => Hash("ns", variantId, namespaceName.Trim());

    public static string TypeId(string variantId, string key) => Hash("ty", variantId, key);

    public static string MemberId(string variantId, string key) => Hash("mb", variantId, key);

    public static string ExternalTypeId(string assemblyIdentity, string key)
        => Hash("ty", "ext", assemblyIdentity.Trim(), key);

    public static string DocumentId(string rootId, string relativePath, string origin)
        => Hash("doc", rootId, NormalizeRelativePath(relativePath), origin);

    public static string RelationId(string basis, string sourceEntityId, string targetEntityId, string profileHash)
        => Hash("rel", basis, sourceEntityId, targetEntityId, profileHash);

    public static string EvidenceId(string relationId, string kind, string documentId, string spanKey)
        => Hash("ev", relationId, kind, documentId, spanKey);

    /// <summary>Hash of the inputs that affect analysis results; 16 hex characters, no prefix.</summary>
    public static string ProfileHash(string configuration, string? platform, IEnumerable<(string ProjectLogicalId, string TargetFramework)> variants)
    {
        var parts = new List<string>
        {
            configuration.Trim().ToLowerInvariant(),
            (platform ?? string.Empty).Trim().ToLowerInvariant()
        };
        parts.AddRange(variants
            .Select(variant => $"{variant.ProjectLogicalId}={variant.TargetFramework.Trim().ToLowerInvariant()}")
            .OrderBy(part => part, StringComparer.Ordinal));
        return Hash("prf", [.. parts])[4..];
    }
}
