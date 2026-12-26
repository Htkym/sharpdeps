namespace SharpDeps.Cli.Tests;

using Microsoft.CodeAnalysis;

public sealed partial class IncrementalSyncTests
{
    [Fact]
    public async Task IdleTrimReleasesSyntaxTreesAndKeepsWarmProjectMetadata()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        await PublishInitialAsync(writer, token);
        using var session = new CliSemanticSession();
        session.Prepare(options, token);
        using var reader = OpenReader(token);
        var epoch = reader.Generation;
        var snapshot = reader.Snapshot(token);
        var projects = snapshot.Projects;
        var app = projects.Single(p => p.Name == "App");
        var headers = projects.SelectMany(p => session.Headers(epoch, p, token)).ToArray();
        var recipes = headers.ToDictionary(h => h.Recipe.Key, h => h.Recipe);
        var bodies = snapshot.StoredGeneratedBodies.ToDictionary(b => snapshot.Files.Single(f => f.SourceId == b.SourceId).ContentHash,
            b => b.Body);
        var saved = headers.ToDictionary(h => h.Recipe.Key, h => h.Generated.Select(g =>
            g with { Text = bodies[g.ContentHash] }).ToArray());
        Assert.Empty(session.Headers(reader, "Missing.csproj", token));
        var owner = Assert.Single(session.Headers(reader, app.Path, token)).Recipe.Key;
        Compilation Read() => session.CompileDeclarations(epoch, recipes, owner, key => saved[key], token);
        var first = Read();
        var metadata = first.References.OfType<PortableExecutableReference>().First();
        Assert.NotNull(first.GetTypeByMetadataName("App"));
        File.WriteAllText(AppSourcePath, "class Updated {}");
        session.Adopt(++epoch, "markdown-delta");
        Assert.Same(first, Read());
        session.TrimCompilations();
        var next = Read();
        Assert.NotNull(next.GetTypeByMetadataName("Updated"));
        Assert.Same(metadata, next.References.OfType<PortableExecutableReference>().First());
        Assert.Same(headers.Single(h => h.Recipe.Key == owner), Assert.Single(session.Headers(epoch, app, token)));
        session.Acquire(epoch + 1);
        session.Adopt(++epoch, "tier1a-local");
        Assert.NotSame(metadata, Read().References.OfType<PortableExecutableReference>().First());
    }

    [Fact]
    public async Task ForegroundSyncSeesAnEditDuringWatchStartupEvenWithTheOriginalStamp()
    {
        using var writer = await RestoreAndOpenWriterAsync();
        var first = await PublishInitialAsync(writer, token);
        using var queries = new IndexToolSession(options.IndexPath);
        var status = System.Text.Json.JsonSerializer.SerializeToElement(new { workspaceUuid = options.WorkspaceUuid });
        _ = queries.Query(Root, "status", status, token: token);
        await using var owner = new CliCoordinator(writer, queries: queries);
        var request = new TaskCompletionSource<Task<CoordinatorReply>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = new CoordinatorUpdate(options, false);
        owner.RequestAccepted = id =>
        {
            if (id != "watch" || request.Task.IsCompleted) return;
            var stamp = File.GetLastWriteTimeUtc(GuidePath);
            File.WriteAllText(GuidePath, File.ReadAllText(GuidePath).Replace("# Guide", "# Topic"));
            File.SetLastWriteTimeUtc(GuidePath, stamp);
            request.SetResult(owner.UpdateAsync(update, "foreground", token));
        };
        owner.StartWatch(update, TimeSpan.FromHours(1));
        var reply = await request.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(60), token);
        Assert.Null(reply.ErrorCode);
        using var reader = OpenReader(token);
        Assert.Equal(first.Snapshot.Graph.Generation + 1, reader.Generation);
        Assert.NotEmpty(reader.Search("Topic", token: token));
    }
}
