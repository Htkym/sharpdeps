namespace SharpDeps.Analysis.Contracts;

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

public static class ReportJsonl
{
    private static readonly EvidenceJsonContext JsonlContext = new(new JsonSerializerOptions(EvidenceJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static async Task<EvidenceIndex> WriteEvidenceAsync(Stream destination, string fileName,
        IEnumerable<EvidenceRecord> records, CancellationToken cancellationToken)
    {
        var entries = await WriteGroupsAsync(destination, records.GroupBy(record => record.RelationId, StringComparer.Ordinal),
            JsonlContext.EvidenceRecord, static (id, start, count) => new EvidenceIndexEntry(id, start, count),
            cancellationToken).ConfigureAwait(false);
        return new EvidenceIndex("ndjson", fileName, destination.Position, entries);
    }

    public static async Task<DeclarationIndex?> WriteDeclarationsAsync(Stream destination, string fileName,
        IEnumerable<DeclarationRecord> records, CancellationToken cancellationToken)
    {
        var entries = await WriteGroupsAsync(destination, records.GroupBy(record => record.TypeId, StringComparer.Ordinal),
            JsonlContext.DeclarationRecord, static (id, start, count) => new DeclarationIndexEntry(id, start, count),
            cancellationToken).ConfigureAwait(false);
        return entries.Count == 0 ? null : new DeclarationIndex("ndjson", fileName, destination.Position, entries);
    }

    private static async Task<List<TEntry>> WriteGroupsAsync<TRecord, TEntry>(Stream destination,
        IEnumerable<IGrouping<string, TRecord>> groups, JsonTypeInfo<TRecord> typeInfo,
        Func<string, long, int, TEntry> entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<TEntry>();
        using var deferredFlush = new DeferredFlushStream(destination);
        foreach (var group in groups)
        {
            var start = destination.Position;
            await JsonSerializer.SerializeAsyncEnumerable(deferredFlush, group.ToAsyncEnumerable(), typeInfo,
                topLevelValues: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            entries.Add(entry(group.Key, start, group.Count()));
        }
        return entries;
    }

    private sealed class DeferredFlushStream(Stream destination) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => destination.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken)
            => cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public override void Write(byte[] buffer, int offset, int count) => destination.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => destination.WriteAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    public static async Task<AnalysisSnapshot> PublishAsync(string directory, AnalysisSnapshot snapshot,
        IEnumerable<EvidenceRecord> evidence, IEnumerable<DeclarationRecord> declarations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var generation = Guid.NewGuid().ToString("N");
        var evidenceName = $"evidence-{generation}.ndjson";
        var declarationsName = $"declarations-{generation}.ndjson";
        var evidencePath = Path.Combine(directory, evidenceName);
        var declarationsPath = Path.Combine(directory, declarationsName);
        var stagingReport = Path.Combine(directory, $"report-{generation}.tmp");
        var published = false;
        try
        {
            EvidenceIndex evidenceIndex;
            await using (var stream = Create(evidencePath))
                evidenceIndex = await WriteEvidenceAsync(stream, evidenceName, evidence, cancellationToken).ConfigureAwait(false);

            DeclarationIndex? declarationIndex;
            await using (var stream = Create(declarationsPath))
                declarationIndex = await WriteDeclarationsAsync(stream, declarationsName, declarations, cancellationToken).ConfigureAwait(false);
            if (declarationIndex is null) File.Delete(declarationsPath);

            var report = snapshot with { EvidenceIndex = evidenceIndex, DeclarationIndex = declarationIndex };
            await using (var stream = Create(stagingReport))
                await JsonSerializer.SerializeAsync(stream, report, CodeMapJsonContext.Default.AnalysisSnapshot, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagingReport, Path.Combine(directory, "report-v3.json"), overwrite: true);
            published = true;
            return report;
        }
        finally
        {
            if (!published)
            {
                TryDelete(stagingReport);
                TryDelete(declarationsPath);
                TryDelete(evidencePath);
            }
        }
    }

    private static FileStream Create(string path)
        => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
