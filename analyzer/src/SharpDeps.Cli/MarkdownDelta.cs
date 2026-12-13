namespace SharpDeps.Cli;

using SharpDeps.Analysis.Markdown;
using SharpDeps.Index;

public static partial class CliIndexer
{
    internal static async Task<CliIndexBuild> BuildMarkdownDeltaAsync(CliIndexOptions options,
        IndexReader reader, MarkdownPreparedCache.Candidate candidate, CancellationToken token)
    {
        var snapshot = Task.Run(() => reader.ForUpdate(true, token), token);
        var build = BuildForPublicationAsync(options, null, token, null, preparedCache: candidate, pendingSnapshot: snapshot);
        await Task.WhenAll(snapshot, build);
        return await build;
    }
}
