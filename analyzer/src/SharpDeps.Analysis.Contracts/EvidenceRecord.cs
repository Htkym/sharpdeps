namespace SharpDeps.Analysis.Contracts;

public sealed record SourceDocument(
    string Id,
    string RelativePath,
    string Origin,
    string ContentHash,
    long? ByteLength,
    string? MappedFromDocumentId);

public sealed record PhysicalSpan(
    int Start,
    int Length,
    int StartLine,
    int StartCharacter,
    int EndLine,
    int EndCharacter);

public sealed record MappedLocation(string RelativePath, int Line, int Character);

public sealed record EvidenceRecord(
    string Id,
    string RelationId,
    string SourceEntityId,
    string TargetEntityId,
    string? SourceTypeId,
    string? SourceMemberId,
    string? TargetTypeId,
    string? TargetMemberId,
    string Kind,
    string Origin,
    string DocumentId,
    PhysicalSpan? PhysicalSpan,
    MappedLocation? MappedLocation,
    string SourceContentHash,
    string Confidence,
    bool PublicSurface,
    string? Snippet);
