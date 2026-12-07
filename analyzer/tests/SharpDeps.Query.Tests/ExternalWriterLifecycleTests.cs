namespace SharpDeps.Query.Tests;

using System.Diagnostics;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SharpDeps.Index;
using Xunit;

[Collection("SharpDeps lifecycle diagnostics")]
public sealed class ExternalWriterLifecycleTests
{
    [Fact]
    public void WriterIdentityAcceptsDifferentReporterTimestamps()
    {
        var launchId = Guid.Parse("170535b3-405b-4e72-9df1-f17a51147c6f");
        const string parentStart = "2026-11-14T18:30:15.3048290Z";
        const string writerStart = "2026-11-14T18:30:15.3039915Z";
        var identity = new WriterIdentity(123, launchId, parentStart);
        var response = JsonSerializer.SerializeToElement(new { pid = 123, launchId, start = writerStart });

        identity.Verify(response, parentStart);
        identity.Verify(response, parentStart);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-timestamp")]
    public void WriterIdentityRejectsInvalidInitialTimestamp(string? writerStart)
    {
        var launchId = Guid.Parse("170535b3-405b-4e72-9df1-f17a51147c6f");
        const string parentStart = "2026-11-14T18:30:15.3048290Z";
        var identity = new WriterIdentity(123, launchId, parentStart);
        var response = JsonSerializer.SerializeToElement(new { pid = 123, launchId, start = writerStart });

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => identity.Verify(response, parentStart));
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("launchId")]
    [InlineData("parentStart")]
    [InlineData("writerStart")]
    [InlineData("missingWriterStart")]
    public void WriterIdentityRejectsChangedIdentity(string changed)
    {
        var launchId = Guid.Parse("170535b3-405b-4e72-9df1-f17a51147c6f");
        const string parentStart = "2026-11-14T18:30:15.3048290Z";
        const string writerStart = "2026-11-14T18:30:15.3039915Z";
        var identity = new WriterIdentity(123, launchId, parentStart);
        identity.Verify(JsonSerializer.SerializeToElement(new { pid = 123, launchId, start = writerStart }), parentStart);
        var response = JsonSerializer.SerializeToElement(new
        {
            pid = changed == "pid" ? 124 : 123,
            launchId = changed == "launchId" ? Guid.Empty : launchId,
            start = changed == "missingWriterStart" ? null : changed == "writerStart" ? parentStart : writerStart
        });

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => identity.Verify(response,
            changed == "parentStart" ? writerStart : parentStart));
    }

    [Fact]
    public async Task SeparateWriterKeepsActiveGenerationCoherentAndIdleHostReleasesWal()
    {
        // Deliberately fail rather than silently skip when the separately built probe is absent.
        var dll = RequiredFile("SHARPDEPS_LIFECYCLE_WRITER_DLL",
            Path.Combine(AppContext.BaseDirectory, "LifecycleWriterProbe", "SharpDeps.Lifecycle.WriterProbe.dll"));
        // The coordinated verification launcher pins DOTNET_HOST_PATH; PATH fallback supports ordinary CI.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is null
            ? "dotnet" : RequiredFile("DOTNET_HOST_PATH");
        var configuredEvidence = Environment.GetEnvironmentVariable("SHARPDEPS_LIFECYCLE_EVIDENCE_DIR");
        if (configuredEvidence is not null && !Path.IsPathFullyQualified(configuredEvidence))
            throw new InvalidOperationException("SHARPDEPS_LIFECYCLE_EVIDENCE_DIR must be absolute.");
        var evidenceBase = Path.GetFullPath(configuredEvidence ?? Path.Combine(
            OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), "sharpdeps-lifecycle"));
        RejectLinks(evidenceBase);
        Directory.CreateDirectory(evidenceBase);
        var workspace = Guid.NewGuid();
        var evidence = Path.Combine(evidenceBase, "wal-" + workspace.ToString("N"));
        Directory.CreateDirectory(evidence);
        var root = Path.Combine(evidence, "writer-" + workspace.ToString("N"));
        Directory.CreateDirectory(root);
        // Parent deadline bounds child synchronous publication/checkpoint work through response waits.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var receipts = new List<object>();
        IndexReader? lease = null;
        Child? child = null;
        var passed = false;
        Exception? failure = null;
        try
        {
            child = new Child(dotnet, dll, root, workspace, receipts);
            child.Initialize(); // The finally block owns the process before any fallible post-start setup.
            var ready = await child.Receive("ready", deadline.Token);
            Assert.Equal(1, ready.GetProperty("generation").GetInt32());
            Assert.NotEqual(Environment.ProcessId, child.Id);
            lease = IndexReader.Open(Path.Combine(root,".sharpdeps","index.sqlite"),workspace,deadline.Token);
            AssertGeneration(lease, 1, "Before", "After");
            var published = await child.Command("publish", deadline.Token);
            Assert.Equal(2, published.GetProperty("generation").GetInt32());
            AssertGeneration(lease, 1, "Before", "After");
            var active = await child.Command("active", deadline.Token);
            Assert.Equal(1, active.GetProperty("busy").GetInt64());
            Assert.True(active.GetProperty("log").GetInt64() > 0, "Active checkpoint must observe nonzero WAL frames.");
            var done = active.GetProperty("checkpointed").GetInt64();
            Assert.InRange(done, 0L, active.GetProperty("log").GetInt64());
            lease.Dispose();
            lease = null;
            var idle = await child.Command("idle", deadline.Token);
            Assert.Equal(0,idle.GetProperty("busy").GetInt64());
            lease = IndexReader.Open(Path.Combine(root,".sharpdeps","index.sqlite"),workspace,deadline.Token);
            AssertGeneration(lease,2,"After","Before");
            lease.Dispose();
            lease = null;
            await child.Command("stop", deadline.Token);
            await child.Finish(deadline.Token);
            passed = true;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            try { lease?.Dispose(); }
            catch (Exception error) { passed = false; failure ??= error; }
            if (child is not null)
            {
                try { await child.DisposeAsync(); }
                catch (Exception error) { passed = false; failure ??= error; }
            }
            if (passed && configuredEvidence is null)
            {
                try { DeleteOwnedTinyRoot(root, evidence, workspace); }
                catch (Exception error) { passed = false; failure ??= error; }
            }
            // Always retain failures and all explicit-output evidence. JSON can be paired with TRX by test name/run ID.
            var receipt = new
            {
                test = nameof(SeparateWriterKeepsActiveGenerationCoherentAndIdleHostReleasesWal),
                runId = workspace, utc = DateTimeOffset.UtcNow, passed, failure = failure?.ToString(),
                root, dll, dotnet, parentPid = Environment.ProcessId,
                commands = receipts, stderr = child?.ErrorText, trailingStdout = child?.TrailingText,
                forcedCleanup = child?.ForcedCleanup ?? false,
                nodeCountPerGeneration = 2, generations = 2
            };
            RejectLinks(evidence);
            using (var output = new FileStream(Path.Combine(evidence, "receipt.json"), FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(output, receipt, new JsonSerializerOptions { WriteIndented = true });
            if (!passed && failure is not null && child?.ForcedCleanup == true)
                Assert.Fail("Lifecycle row failed; forced child cleanup is not normal drain. Evidence: " + evidence + "\n" + failure);
            if (!passed && failure is not null)
                Assert.Fail("Lifecycle row failed. Evidence: " + evidence + "\n" + failure);
        }
    }

    private static void AssertGeneration(IndexReader reader, int generation, string present, string absent)
    {
        Assert.Equal(generation,reader.Snapshot().Graph.Generation);
        Assert.Contains(reader.Search(present),hit => hit.NodeId == "file-App");
        Assert.Empty(reader.Search(absent));
    }

    private static string RequiredFile(string variable, string? fallback = null)
    {
        var value = Environment.GetEnvironmentVariable(variable) ?? fallback;
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) || !File.Exists(value))
            throw new InvalidOperationException(variable + " must name an existing absolute file. Build and configure the lifecycle helper before this test.");
        RejectLinks(value);
        return Path.GetFullPath(value);
    }

    private static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Lifecycle paths cannot contain reparse points: " + current);
    }

    private static void DeleteOwnedTinyRoot(string root, string evidence, Guid workspace)
    {
        if (Path.GetFullPath(root) != Path.Combine(Path.GetFullPath(evidence), "writer-" + workspace.ToString("N")))
            throw new IOException("Cleanup root does not match the exact owned fixture.");
        RejectLinks(root);
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        long bytes = 0;
        while (pending.TryPop(out var directory))
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (++count > 128 || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cleanup rejected unexpected fixture entries.");
                if (item is DirectoryInfo) pending.Push(item.FullName);
                else if (item is FileInfo file && (bytes += file.Length) > 16 * 1024 * 1024)
                    throw new IOException("Cleanup rejected an unexpectedly large fixture.");
            }
        Directory.Delete(root, recursive: true);
    }

    private sealed class WriterIdentity(int pid, Guid launchId, string parentStart)
    {
        private string? writerStart;

        internal void Verify(JsonElement response, string observedParentStart)
        {
            Assert.Equal(pid, response.GetProperty("pid").GetInt32());
            Assert.Equal(launchId, response.GetProperty("launchId").GetGuid());
            // Independent Process instances can reconstruct different wall-clock start times on Unix.
            // Correlate the owned launch by nonce/PID; require each reporter to remain exact on its own.
            Assert.Equal(parentStart, observedParentStart);
            var reportedStart = response.GetProperty("start").GetString();
            Assert.False(string.IsNullOrWhiteSpace(reportedStart));
            Assert.True(response.GetProperty("start").TryGetDateTime(out var timestamp) && timestamp.Kind == DateTimeKind.Utc);
            Assert.Equal(writerStart ?? reportedStart, reportedStart);
            writerStart = reportedStart;
        }
    }

    private sealed class Child : IAsyncDisposable
    {
        private readonly Process process;
        private readonly List<object> receipts;
        private readonly CancellationTokenSource io = new();
        private Task stderr = Task.CompletedTask;
        private Task? trailing;
        private readonly PrefixCapture stderrCapture = new();
        private readonly PrefixCapture trailingCapture = new();
        private readonly Guid launchId = Guid.NewGuid();
        private WriterIdentity? identity;
        private bool finished;
        private int responseCharacters;
        internal int Id => process.Id;
        internal bool ForcedCleanup { get; private set; }
        internal string ErrorText => stderrCapture.Text;
        internal string TrailingText => trailingCapture.Text;

        internal Child(string dotnet, string dll, string root, Guid workspace, List<object> receipts)
        {
            this.receipts = receipts;
            var info = new ProcessStartInfo(dotnet)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.ArgumentList.Add(dll);
            info.ArgumentList.Add(root);
            info.ArgumentList.Add(workspace.ToString("N"));
            info.ArgumentList.Add(launchId.ToString("N"));
            // Last constructor operation: callers own the returned child before Initialize can fail.
            process = Process.Start(info) ?? throw new InvalidOperationException("Writer did not start.");
        }

        internal void Initialize()
        {
            stderr = ReadToEndBounded(process.StandardError, stderrCapture, io.Token);
            var parentStart = process.StartTime.ToUniversalTime().ToString("O");
            receipts.Add(new { direction = "launch", pid = Id, launchId, parentStart, utc = DateTimeOffset.UtcNow });
            identity = new WriterIdentity(Id, launchId, parentStart);
        }

        internal async Task<JsonElement> Command(string command, CancellationToken token)
        {
            receipts.Add(new { direction = "request", command, utc = DateTimeOffset.UtcNow });
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { command }).AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            return await Receive(command, token);
        }

        internal async Task<JsonElement> Receive(string command, CancellationToken token)
        {
            using var responseDeadline = CancellationTokenSource.CreateLinkedTokenSource(token, io.Token);
            responseDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            var line = new StringBuilder();
            var character = new char[1];
            var complete = false;
            string? parentStart = null;
            try
            {
                parentStart = process.StartTime.ToUniversalTime().ToString("O");
                while (true)
                {
                    if (stderr.IsFaulted) await stderr;
                    if (await process.StandardOutput.ReadAsync(character.AsMemory(), responseDeadline.Token) == 0)
                        throw new EndOfStreamException("Writer stdout ended before " + command);
                    if (++responseCharacters > 16 * 1024 || line.Length > 4096)
                        throw new InvalidDataException("Writer output exceeded the capture bound.");
                    if (character[0] == '\n') { complete = true; break; }
                    line.Append(character[0]);
                }
            }
            finally
            {
                receipts.Add(new { direction = "response", expected = command, parentStart, raw = line.ToString(), complete, utc = DateTimeOffset.UtcNow });
            }
            using var document = JsonDocument.Parse(line.ToString());
            var result = document.RootElement.Clone();
            Assert.Equal(command, result.GetProperty("command").GetString());
            Assert.NotNull(identity);
            Assert.NotNull(parentStart);
            identity.Verify(result, parentStart);
            return result;
        }

        internal async Task Finish(CancellationToken token)
        {
            process.StandardInput.Close();
            trailing = ReadToEndBounded(process.StandardOutput, trailingCapture, io.Token);
            await process.WaitForExitAsync(token);
            await trailing.WaitAsync(token);
            Assert.Empty(TrailingText);
            await stderr.WaitAsync(token);
            Assert.Empty(ErrorText);
            Assert.Equal(0, process.ExitCode);
            finished = true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                // Receive has returned or thrown before disposal, so no competing stdout reader remains.
                trailing ??= ReadToEndBounded(process.StandardOutput, trailingCapture, io.Token);
                if (!finished)
                {
                    // Kill only the exact Process handle started here, never PID scans or unrelated processes.
                    if (!process.HasExited)
                    {
                        ForcedCleanup = true;
                        process.Kill();
                    }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                await stderr.WaitAsync(TimeSpan.FromSeconds(5));
                if (trailing is not null) await trailing.WaitAsync(TimeSpan.FromSeconds(5));
                if (!finished) throw new InvalidOperationException("Writer did not complete the normal stop/stdio drain protocol.");
            }
            finally
            {
                io.Cancel();
                process.Dispose();
                // Observe both pumps even when either one faults; prefixes are independent of Task success.
                try { await stderr.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (Exception error) { receipts.Add(new { stream = "stderr", drainError = error.ToString() }); }
                if (trailing is not null)
                {
                    try { await trailing.WaitAsync(TimeSpan.FromSeconds(1)); }
                    catch (Exception error) { receipts.Add(new { stream = "trailing-stdout", drainError = error.ToString() }); }
                }
                io.Dispose();
            }
        }

        private static async Task ReadToEndBounded(TextReader reader, PrefixCapture output, CancellationToken token)
        {
            var buffer = new char[512];
            int length;
            while ((length = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
            {
                output.Append(buffer, length);
            }
        }

        private sealed class PrefixCapture
        {
            private readonly StringBuilder prefix = new();
            internal string Text { get { lock (prefix) return prefix.ToString(); } }
            internal void Append(char[] buffer, int length)
            {
                lock (prefix)
                {
                    var retained = Math.Min(length, 8192 - prefix.Length);
                    prefix.Append(buffer, 0, retained);
                    if (retained != length) throw new InvalidDataException("Writer stream exceeded 8192 characters; prefix retained.");
                }
            }
        }
    }
}
