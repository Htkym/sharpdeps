#requires -Version 7.0
[CmdletBinding()]
param([string]$Package)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $env:HARNESS_EVIDENCE_DIR) { throw 'HARNESS_EVIDENCE_DIR is required.' }
$evidence = (Get-Item -LiteralPath $env:HARNESS_EVIDENCE_DIR).FullName
$receipt = Join-Path $evidence 'mcp-stdio'
if (Test-Path -LiteralPath $receipt) { throw "MCP receipt already exists: $receipt" }

function Invoke-Checked([string]$Application, [string[]]$Arguments) {
    & $Application @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Application exited $LASTEXITCODE." }
}

function Read-ZipEntry($Zip, [string]$Name) {
    $matches = @($Zip.Entries | Where-Object FullName -CEQ $Name)
    if ($matches.Count -ne 1 -or $matches[0].Length -gt 16MB) { throw "Missing, duplicate or oversized MCP archive entry: $Name." }
    $reader = [IO.StreamReader]::new($matches[0].Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Send-Rpc([Diagnostics.Process]$Server, [string]$Method, [hashtable]$Parameters, [int]$Id = 0) {
    $request = @{jsonrpc = '2.0'; method = $Method}
    if ($Id) { $request.id = $Id }
    if ($null -ne $Parameters) { $request.params = $Parameters }
    $Server.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 15 -Compress))
    $Server.StandardInput.Flush()
}

function Read-Rpc([Diagnostics.Process]$Server) {
    $line = $Server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(120)).GetAwaiter().GetResult()
    if (-not $line -or $line.Length -gt 1MB) { throw 'Missing or oversized response on MCP stdout.' }
    $reply = ConvertFrom-Json -InputObject $line -AsHashtable
    if ($reply.jsonrpc -cne '2.0' -or -not $reply.Contains('id')) { throw "Unexpected MCP output: $line" }
    $reply
}

function Get-Result([Diagnostics.Process]$Server, [int]$Id) {
    $reply = Read-Rpc $Server
    if ($reply.id -ne $Id -or -not $reply.Contains('result') -or $reply.result.isError) {
        throw "MCP request $Id did not succeed: $($reply | ConvertTo-Json -Depth 12 -Compress)"
    }
    $reply.result
}

function New-Parameters([hashtable]$Body) {
    if ($modern) {
        $Body._meta = @{
            'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
            'io.modelcontextprotocol/clientInfo' = @{name = 'sd060-stdio-check'; version = '1'}
            'io.modelcontextprotocol/clientCapabilities' = @{}
        }
    }
    $Body
}

function Assert-Mutation($Result, [string]$Command) {
    $payload = $Result.structuredContent
    if ($payload.apiVersion -ne '1' -or $payload.command -cne $Command -or -not $payload.Contains('errors') -or @($payload.errors).Count) {
        throw "MCP did not perform packaged $Command."
    }
}

function Test-WriterLeaseHeld([string]$Path) {
    try {
        $lease = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $lease.Dispose()
        return $false
    } catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xffff) -notin @(11, 32, 35)) { throw }
        return $true
    }
}

function Read-OwnerDescriptor([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
    $reader = [IO.StreamReader]::new($stream)
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Invoke-Lifecycle([bool]$Modern, [string]$Workspace, [string]$Executable) {
    [void](New-Item -ItemType Directory -Path $Workspace)
    Set-Content -LiteralPath (Join-Path $Workspace 'global.json') -Encoding utf8 -Value '{"sdk":{"version":"11.0.100","rollForward":"disable"}}'
    Set-Content -LiteralPath (Join-Path $Workspace 'App.csproj') -Encoding utf8 -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
    $source = Join-Path $Workspace 'Fixture.cs'
    Set-Content -LiteralPath $source -Encoding utf8 -Value 'public sealed class BeforeMutation { }'
    Push-Location -LiteralPath $Workspace
    try { Invoke-Checked dotnet @('restore', 'App.csproj') | Out-Host } finally { Pop-Location }

    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $Workspace
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.Environment['DOTNET_NOLOGO'] = '1'
    foreach ($argument in @('--root', $Workspace, '--trusted', '--allow-mutations')) { $start.ArgumentList.Add($argument) }
    $server = [Diagnostics.Process]::Start($start)
    $stderr = $server.StandardError.ReadToEndAsync()
    try {
        $identity = @{name = 'sd060-stdio-check'; version = '1'}
        if ($Modern) {
            Send-Rpc $server 'server/discover' (New-Parameters @{}) 1
            $discover = Get-Result $server 1
            if ('2026-07-28' -cnotin $discover.supportedVersions -or -not $discover.capabilities.Contains('tools')) {
                throw 'Modern discovery did not advertise the 2026-07-28 tools lifecycle.'
            }
            $protocol = '2026-07-28'
        } else {
            Send-Rpc $server 'initialize' @{protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = $identity} 1
            $initialize = Get-Result $server 1
            if ($initialize.protocolVersion -cne '2025-11-25' -or $initialize.serverInfo.name -cne 'sharpdeps') {
                throw 'Legacy initialize did not negotiate 2025-11-25.'
            }
            Send-Rpc $server 'notifications/initialized' $null
            $protocol = '2025-11-25'
        }

        Send-Rpc $server 'tools/list' (New-Parameters @{}) 2
        $toolNames = @((Get-Result $server 2).tools | ForEach-Object name)
        foreach ($required in @('find_symbols', 'read_symbols', 'relations', 'index', 'update')) {
            if ($required -cnotin $toolNames) { throw "Packaged MCP tool $required is missing." }
        }
        $selection = @{target = 'App.csproj'; configuration = 'Release'; targetFramework = 'net11.0'; projects = @('App.csproj')}
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'index'; arguments = $selection}) 3
        Assert-Mutation (Get-Result $server 3) 'index'

        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'explore'; arguments = @{
            query = 'BeforeMutation'; responseMode = 'detail'; format = 'audit'; maxMilliseconds = 10000 }}) 4
        $before = (Get-Result $server 4).content.text -join [Environment]::NewLine
        if ($before -cnotmatch 'public sealed class BeforeMutation' -or $before -cnotmatch 'Fixture\.cs') {
            throw 'Packaged MCP search failed to return the indexed declaration and its source.'
        }

        Add-Content -LiteralPath $source -Encoding utf8 -Value 'public sealed class AfterMutation { }'
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'update'; arguments = $selection}) 5
        Assert-Mutation (Get-Result $server 5) 'update'
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'explore'; arguments = @{
            query = 'AfterMutation'; responseMode = 'detail'; format = 'audit'; maxMilliseconds = 10000 }}) 6
        $after = (Get-Result $server 6).content.text -join [Environment]::NewLine
        if ($after -cnotmatch 'public sealed class AfterMutation' -or $after -cnotmatch 'Fixture\.cs') {
            throw 'Packaged MCP update did not make the new declaration searchable.'
        }

        $owner = Join-Path $Workspace '.sharpdeps/index.sqlite.owner.json'
        $leasePath = Join-Path $Workspace '.sharpdeps/index.sqlite.writer.lock'
        $priorOwner = Read-OwnerDescriptor $owner
        if (Test-WriterLeaseHeld $leasePath) { throw 'Prior packaged update still owns the index.' }
        $pending = Join-Path $Workspace 'Pending.cs'
        $declarations = for ($i = 0; $i -lt 20000; $i++) { "public sealed class PendingMutation$i { }" }
        Set-Content -LiteralPath $pending -Encoding utf8 -Value $declarations
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'update'; arguments = $selection}) 7
        $when = [Diagnostics.Stopwatch]::StartNew()
        while ((Read-OwnerDescriptor $owner) -ceq $priorOwner -and -not $server.HasExited -and $when.Elapsed.TotalSeconds -lt 15) {
            Start-Sleep -Milliseconds 20
        }
        if ((Read-OwnerDescriptor $owner) -ceq $priorOwner -or -not (Test-WriterLeaseHeld $leasePath)) {
            throw 'Never observed the pending update acquire the writer lease.'
        }
        Send-Rpc $server 'notifications/cancelled' (New-Parameters @{requestId = 7; reason = 'Pinned package acceptance'})
        Send-Rpc $server 'tools/list' (New-Parameters @{}) 8
        $cancellationReply = $null
        $live = Read-Rpc $server
        if ($live.id -eq 7) {
            $cancellationReply = $live
            $live = Read-Rpc $server
        }
        if ($live.id -ne 8 -or -not $live.result.tools) { throw 'MCP did not remain responsive after cancellation.' }
        while ((Test-WriterLeaseHeld $leasePath) -and -not $server.HasExited -and $when.Elapsed.TotalSeconds -lt 30) {
            Start-Sleep -Milliseconds 40
        }
        if (Test-WriterLeaseHeld $leasePath) { throw 'Cancelled update did not release the writer lease.' }

        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'explore'; arguments = @{
            query = 'PendingMutation0'; responseMode = 'detail'; format = 'audit'; maxMilliseconds = 10000 }}) 9
        $saved = Read-Rpc $server
        if ($saved.id -eq 7) {
            if ($cancellationReply) { throw 'Duplicate MCP cancellation response.' }
            $cancellationReply = $saved
            $saved = Read-Rpc $server
        }
        if ($saved.id -ne 9 -or $saved.error -or -not $saved.Contains('result')) {
            throw 'The cancelled request left search unavailable.'
        }
        $pendingVisible = -not $saved.result.isError
        $pendingText = $saved.result.content.text -join [Environment]::NewLine
        if ($pendingVisible -and $pendingText -cnotmatch 'public sealed class PendingMutation0\b' -or
            -not $pendingVisible -and $pendingText -cnotmatch 'SYMBOL_NOT_FOUND') {
            throw 'The cancelled request left unreadable pending source state.'
        }
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'explore'; arguments = @{
            query = 'PendingMutation19999'; responseMode = 'detail'; format = 'audit'; maxMilliseconds = 10000 }}) 11
        $last = Read-Rpc $server
        if ($last.id -eq 7) {
            if ($cancellationReply) { throw 'Duplicate MCP cancellation response.' }
            $cancellationReply = $last
            $last = Read-Rpc $server
        }
        if ($last.id -ne 11 -or $last.error -or -not $last.Contains('result')) {
            throw 'Search for the last pending declaration failed.'
        }
        $lastText = $last.result.content.text -join [Environment]::NewLine
        if ($pendingVisible -and ($last.result.isError -or $lastText -cnotmatch 'public sealed class PendingMutation19999\b') -or
            -not $pendingVisible -and (-not $last.result.isError -or $lastText -cnotmatch 'SYMBOL_NOT_FOUND')) {
            throw 'The pending batch was only partially visible after cancellation.'
        }
        Send-Rpc $server 'tools/call' (New-Parameters @{name = 'explore'; arguments = @{
            query = 'AfterMutation'; responseMode = 'detail'; format = 'audit'; maxMilliseconds = 10000 }}) 10
        $prior = (Get-Result $server 10).content.text -join [Environment]::NewLine
        if ($prior -cnotmatch 'public sealed class AfterMutation') { throw 'The last successful generation was lost after cancellation.' }

        $server.StandardInput.Close()
        $trailing = $server.StandardOutput.ReadToEndAsync()
        if (-not $server.WaitForExit(15000) -or $server.ExitCode -ne 0) { throw 'Packaged MCP did not close successfully on stdin EOF.' }
        foreach ($line in ($trailing.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -split '\r?\n')) {
            if ([string]::IsNullOrWhiteSpace($line)) { continue }
            $late = ConvertFrom-Json -InputObject $line -AsHashtable
            if ($late.jsonrpc -cne '2.0' -or $late.id -ne 7 -or $cancellationReply) { throw 'Unexpected trailing MCP stdout.' }
            $cancellationReply = $late
        }
        if ($cancellationReply -and ($Modern -or ($cancellationReply.error.code -ne -32800 -and
                    $cancellationReply.result.structuredContent.errors.code -cnotcontains 'CANCELLED'))) {
            throw 'Cancelled MCP request returned an unexpected response.'
        }
        [void]$stderr.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        [ordered]@{
            protocol = $protocol; tools = $toolNames; indexedSource = 'Fixture.cs'
            cancellation = if ($cancellationReply) { 'cancelled-response' } else { 'response-suppressed' }
            pendingWriterObserved = $true; priorIndexReadable = $true; pendingSourceVisible = $pendingVisible
            gracefulExit = $true
        }
    }
    finally {
        if (-not $server.HasExited) { $server.Kill($true); [void]$server.WaitForExit(10000) }
        $server.Dispose()
    }
}

$candidate = (Invoke-Checked git @('rev-parse', 'HEAD')).Trim()
if ($env:HARNESS_CANDIDATE -and $candidate -cne $env:HARNESS_CANDIDATE) { throw 'Checkout HEAD differs from the candidate.' }
if (@(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all')).Count) { throw 'Checkout must start clean.' }
$scratch = [IO.Directory]::CreateTempSubdirectory('mcp-')
$stage = $scratch.FullName
try {
    [xml]$project = Get-Content -LiteralPath 'analyzer/src/SharpDeps.Mcp/SharpDeps.Mcp.csproj' -Raw
    $version = $project.SelectSingleNode('//Version').InnerText
    if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Expected the exact stable base version of the MCP package.' }
    $file = "SharpDeps.Mcp.$version.nupkg"
    if (-not $Package) {
        Invoke-Checked dotnet @('pack', 'analyzer/src/SharpDeps.Mcp/SharpDeps.Mcp.csproj', '-c', 'Release',
            '--artifacts-path', (Join-Path $stage 'build'), '-o', $stage)
        $Package = Join-Path $stage $file
    }
    $artifact = Get-Item -LiteralPath $Package
    if ($artifact.Name -cne $file) { throw "Expected $file." }
    $archiveHash = (Get-FileHash -LiteralPath $artifact.FullName).Hash.ToLowerInvariant()
    $zip = [IO.Compression.ZipFile]::OpenRead($artifact.FullName)
    try {
        $deps = Read-ZipEntry $zip 'tools/net11.0/any/SharpDeps.Mcp.deps.json' | ConvertFrom-Json -AsHashtable
        if (-not $deps.libraries.Contains('ModelContextProtocol.Core/2.4.0')) { throw 'Packaged MCP must resolve ModelContextProtocol.Core/2.4.0.' }
        foreach ($required in @('SharpDeps.Mcp.dll', 'SharpDeps.Cli.dll', 'ModelContextProtocol.Core.dll')) {
            if (@($zip.Entries | Where-Object FullName -CEQ "tools/net11.0/any/$required").Count -ne 1) {
                throw "Packaged MCP does not include net11.0 $required."
            }
        }
    } finally { $zip.Dispose() }

    $feed = Join-Path $stage 'feed'
    $config = Join-Path $stage 'NuGet.Config'
    $install = Join-Path $stage 'tools'
    [void](New-Item -ItemType Directory -Path $feed)
    Copy-Item -LiteralPath $artifact.FullName -Destination (Join-Path $feed $file)
    Set-Content -LiteralPath $config -Encoding utf8 -Value '<configuration><packageSources><clear/><add key="candidate" value="feed"/></packageSources></configuration>'
    $originalPackages = $env:NUGET_PACKAGES
    try {
        $env:NUGET_PACKAGES = Join-Path $stage 'isolated-packages'
        Invoke-Checked dotnet @('tool', 'install', 'SharpDeps.Mcp', '--version', $version, '--configfile', $config, '--tool-path', $install)
    } finally { $env:NUGET_PACKAGES = $originalPackages }

    $executable = Join-Path $install $(if ($IsWindows) { 'sharpdeps-mcp.exe' } else { 'sharpdeps-mcp' })
    $paths = @(
        Invoke-Lifecycle $true (Join-Path $stage 'modern') $executable
        Invoke-Lifecycle $false (Join-Path $stage 'legacy') $executable
    )
    if ($archiveHash -cne (Get-FileHash -LiteralPath $artifact.FullName).Hash.ToLowerInvariant() -or
        (Invoke-Checked git @('rev-parse', 'HEAD')).Trim() -cne $candidate -or
        @(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all')).Count) {
        throw 'Source or packaged MCP archive changed during acceptance.'
    }

    [ordered]@{
        schema = 'sharpdeps-mcp-stdio/1'; candidate = $candidate; package = $file
        sha256 = $archiveHash; sdkDependency = '2.4.0'; paths = $paths
    } | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $receipt -Encoding utf8
}
finally {
    $resolved = (Get-Item -LiteralPath $stage).FullName
    if ($resolved -cne $scratch.FullName -or -not $scratch.Name.StartsWith('mcp-', [StringComparison]::Ordinal) -or
        (Get-Item -LiteralPath $stage).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to remove a path outside the MCP scratch directory.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
