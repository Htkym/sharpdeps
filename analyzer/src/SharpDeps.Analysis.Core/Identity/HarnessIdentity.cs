namespace SharpDeps.Analysis.Core.Identity;

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpDeps.Analysis.Contracts.Harness;

/// <summary>Harness identities are separate from the unchanged report-v2 Identity rules.</summary>
public static class HarnessIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string WorkspaceId(Guid workspaceUuid)
    {
        if (workspaceUuid == Guid.Empty) throw new ArgumentException("A persisted workspace UUID is required.", nameof(workspaceUuid));
        return "hw_" + workspaceUuid.ToString("N");
    }

    // Path-based seed; verified moves must retain the persisted ID/alias.
    public static string ProjectId(Guid workspaceUuid, string relativeProjectPath)
        => Hash("hpr", WorkspaceId(workspaceUuid), RelativeProjectPath(relativeProjectPath));

    // Caller supplies the Roslyn-normalized full signature and persisted project scope.
    // File path, line, TFM and analysis fingerprint deliberately are not inputs.
    public static string LogicalSymbolId(Guid workspaceUuid, string projectId, string symbolKind, string canonicalSignature)
        => LogicalSymbolId(WorkspaceId(workspaceUuid), projectId, symbolKind, canonicalSignature);

    internal static string LogicalSymbolId(string workspaceId, string projectId, string symbolKind, string canonicalSignature)
        => Hash("hsym", workspaceId, RequireId(projectId, "hpr"),
            Required(symbolKind), Required(canonicalSignature));

    // Selection identity is separate from the semantic analysis fingerprint.
    public static string VariantId(Guid workspaceUuid, string projectId, string targetFramework,
        string configuration, string? platform = null, string? runtimeIdentifier = null)
        => Hash("hvar", WorkspaceId(workspaceUuid), RequireId(projectId, "hpr"),
            Required(targetFramework).ToLowerInvariant(), Required(configuration).ToLowerInvariant(),
            OptionalSelection(platform), OptionalSelection(runtimeIdentifier));

    public static string SymbolOccurrenceId(Guid workspaceUuid, string logicalSymbolId, string variantId)
        => SymbolOccurrenceId(WorkspaceId(workspaceUuid), logicalSymbolId, variantId);

    internal static string SymbolOccurrenceId(string workspaceId, string logicalSymbolId, string variantId)
        => Hash("hocc", workspaceId, RequireId(logicalSymbolId, "hsym"), RequireId(variantId, "hvar"));

    // External symbols belong to an assembly identity, never to a guessed project/package.
    public static string ExternalSymbolId(Guid workspaceUuid, string assemblyIdentity, string symbolKind, string canonicalSignature)
        => Hash("hsym", WorkspaceId(workspaceUuid), "external", Required(assemblyIdentity),
            Required(symbolKind), Required(canonicalSignature));

    public static string EdgeId(Guid workspaceUuid, string sourceOccurrenceId, string targetOccurrenceId,
        string kind, string sourceId, string contentHash, HarnessRawSpan? span, string producer)
        => EdgeId(WorkspaceId(workspaceUuid), RequireId(sourceOccurrenceId, "hocc"),
            RequireId(targetOccurrenceId, "hocc"), kind, sourceId, contentHash, span, producer);

    internal static string EdgeId(string workspaceId, string sourceOccurrenceId, string targetOccurrenceId,
        string kind, string sourceId, string contentHash, HarnessRawSpan? span, string producer)
        => Hash("hedg", workspaceId, sourceOccurrenceId, targetOccurrenceId, Required(kind), Required(producer), Required(sourceId), contentHash,
            span?.Start.ToString(System.Globalization.CultureInfo.InvariantCulture),
            span?.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // UUID allocation and persistence belong to the trusted storage owner, not this pure helper.
    public static string DocumentId(Guid workspaceUuid, Guid documentUuid)
    {
        if (documentUuid == Guid.Empty) throw new ArgumentException("A durable document UUID is required.", nameof(documentUuid));
        return Hash("hdoc", WorkspaceId(workspaceUuid), documentUuid.ToString("N"));
    }

    public static string SectionId(Guid workspaceUuid, string documentId, string durableSectionToken)
        => Hash("hsec", WorkspaceId(workspaceUuid), RequireId(documentId, "hdoc"), Required(durableSectionToken));

    private static string RelativeProjectPath(string value)
    {
        value = Required(value).Replace('\\', '/');
        if (value.StartsWith('/') || value.Contains(':')) throw new ArgumentException("Use a workspace-relative project seed.");
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToArray();
        if (segments.Length == 0 || segments.Any(s => s == "..")) throw new ArgumentException("Project seed cannot contain parent traversal.");
        return string.Join('/', segments); // Ordinal case is retained; filesystem aliases require explicit validation.
    }

    private static string? OptionalSelection(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string Required(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        value = value.Trim();
        if (value.Length == 0) throw new ArgumentException("An identity input cannot be empty.");
        return value;
    }

    private static string RequireId(string value, string prefix)
    {
        value = Required(value);
        if (value.Length != prefix.Length + 65 || !value.StartsWith(prefix, StringComparison.Ordinal) || value[prefix.Length] != '_'
            || value.AsSpan(prefix.Length + 1).ContainsAnyExcept("0123456789abcdef"))
            throw new ArgumentException("Expected a harness " + prefix + " identity.");
        return value;
    }

    private static string Hash(string prefix, params ReadOnlySpan<string?> fields)
        => HashFields(prefix, HarnessGraphContract.IdentityVersion, prefix, fields);

    internal static string HashFields(string prefix, string domain, string first, params ReadOnlySpan<string?> fields)
    {
        var capacity = checked(18 + StrictUtf8.GetByteCount(domain) + StrictUtf8.GetByteCount(first));
        foreach (var field in fields)
            capacity = checked(capacity + (field is null ? 1 : 9 + (field.Length < 256
                ? StrictUtf8.GetMaxByteCount(field.Length) : StrictUtf8.GetByteCount(field))));
        Span<byte> buffer = capacity <= 2048 ? stackalloc byte[capacity] : new byte[capacity];
        var remaining = Append(buffer, domain);
        remaining = Append(remaining, first);
        foreach (var field in fields) remaining = Append(remaining, field);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer[..(capacity - remaining.Length)], hash);
        return Identity.FormatId(prefix, hash);

        static Span<byte> Append(Span<byte> output, string? field)
        {
            output[0] = field is null ? (byte)0 : (byte)1;
            if (field is null) return output[1..];
            var size = StrictUtf8.GetBytes(field, output[9..]);
            BinaryPrimitives.WriteUInt64BigEndian(output[1..], (ulong)size);
            return output[(9 + size)..];
        }
    }
}

internal static class MarkdownIdentity
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string OccurrenceId(string documentId, string scope, string source, string? version,
        string? contentHash, string parser, string options, string kind, string key)
        => HarnessIdentity.HashFields("hmdf", "sharpdeps-markdown-projection/1", documentId, scope, source,
            version, contentHash, parser, options, kind, key);

    internal static string ResolverId(params ReadOnlySpan<string> parts)
    {
        var size = 0;
        foreach (var part in parts)
            size = checked(size + 11 + StrictUtf8.GetByteCount(part));
        Span<byte> buffer = size <= 2048 ? stackalloc byte[size] : new byte[size];
        var position = 0;
        foreach (var part in parts)
        {
            if (!part.Length.TryFormat(buffer[position..], out var length, provider: CultureInfo.InvariantCulture)) throw new InvalidOperationException();
            position += length;
            buffer[position++] = (byte)':';
            position += StrictUtf8.GetBytes(part, buffer[position..]);
        }
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer[..position], hash);
        return Identity.FormatId("hmdf", hash);
    }
}
