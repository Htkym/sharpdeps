#requires -Version 7.0
[CmdletBinding()]
param([string]$ArtifactsDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }
if (-not $env:HARNESS_EVIDENCE_DIR) { throw 'HARNESS_EVIDENCE_DIR is required.' }
$evidence = (Get-Item -LiteralPath $env:HARNESS_EVIDENCE_DIR).FullName
$receipt = Join-Path $evidence 'release-identity'
if (Test-Path -LiteralPath $receipt) { throw "Release receipt already exists: $receipt" }

function Invoke-Checked([string]$Application, [string[]]$Arguments) {
    & $Application @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Application exited $LASTEXITCODE." }
}

function Read-Json([string]$Path) {
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
}

function Assert-Version([string]$Name, $Entry, [string]$Actual) {
    if (-not $Entry -or $Entry.version -cne $Actual -or
        $Entry.source -cnotmatch '^https://[^/\s]+/.+' -or -not $Actual) {
        throw "Dependency ledger does not identify the resolved version and official source for $Name ($Actual)."
    }
}

$candidate = (Invoke-Checked git @('rev-parse', 'HEAD')).Trim()
if ($env:HARNESS_CANDIDATE -and $candidate -cne $env:HARNESS_CANDIDATE) { throw 'Checkout HEAD differs from the candidate.' }
if (@(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all')).Count) { throw 'Checkout must start clean.' }

$package = Read-Json 'package.json'
$lock = Read-Json 'package-lock.json'
if ($package.version -cne '0.6.0' -or $lock.version -cne '0.6.0' -or $lock.packages[''].version -cne '0.6.0') {
    throw 'Extension and both lock versions must be 0.6.0.'
}
$ledger = Read-Json 'docs/development/dependency-ledger-0.6.0.json'
if ($ledger.schema -cne 'sharpdeps-dependency-ledger/1') { throw 'Unexpected dependency ledger schema.' }

$sets = @('dependencies', 'devDependencies', 'optionalDependencies')
$direct = @(
    foreach ($set in $sets) {
        if ($package[$set]) {
            foreach ($name in $package[$set].Keys) {
                if ($package[$set][$name] -cne $lock.packages[''][$set][$name]) {
                    throw "npm dependency $name differs between package.json and package-lock.json."
                }
                $name
            }
        }
    }
) | Sort-Object -Unique
if (@($direct).Count -eq 0 -or @($ledger.npm.Keys).Count -ne @($direct).Count) { throw 'npm ledger must cover all direct dependencies.' }
foreach ($name in $direct) { Assert-Version $name $ledger.npm[$name] $lock.packages["node_modules/$name"].version }

[xml]$central = Get-Content -LiteralPath 'analyzer/Directory.Packages.props' -Raw
$packages = @($central.SelectNodes('//PackageVersion'))
$centralPins = @{}
foreach ($pin in $packages) {
    $name = $pin.GetAttribute('Include')
    $version = $pin.GetAttribute('Version')
    if (-not $version) { $version = [string]$pin.Version }
    $centralPins[$name] = $version.Trim('[', ']')
    Assert-Version $name $ledger.dotnet[$name] $centralPins[$name]
}
$markdown = Read-Json 'docs/contracts/markdown-runtime-pin.json'
foreach ($name in @('Syntamark', 'Syntamark.Source')) { Assert-Version $name $ledger.dotnet[$name] $markdown.componentVersion }
$sdk = Read-Json 'global.json'
Assert-Version 'dotnet-sdk' $ledger.tools['dotnet-sdk'] $sdk.sdk.version
$expected = @{
    'dotnet-runtime' = '11.0.0'; 'dotnet-target-sdk10' = '10.0.404'; node = '26.14.0'
    npm = '12.2.3'; vscode = '1.149.0'; python = '3.15.2'; codegraph = '1.6.7'; 'newtonsoft-fixture' = '13.0.4'
}
foreach ($name in $expected.Keys) { Assert-Version $name $ledger.tools[$name] $expected[$name] }

$actionLock = Get-Content -LiteralPath '.github/workflows/actions.lock' -Raw
$actions = @(
    Get-ChildItem -LiteralPath '.github/workflows' -Filter '*.yml' -File | ForEach-Object {
        $workflow = Get-Content -LiteralPath $_.FullName -Raw
        [regex]::Matches($workflow, '(?m)^\s*(?:-\s*)?uses:\s*[''"]?([A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[^\s#''"]+)') |
            ForEach-Object { $_.Groups[1].Value }
    }
) | Sort-Object -Unique
if (@($actions).Count -eq 0 -or @($ledger.actions.Keys).Count -ne @($actions).Count) { throw 'Action ledger must cover all workflow action references.' }
foreach ($name in $actions) {
    $section = [regex]::Match($actionLock, "(?m)^ {4}['""]?" + [regex]::Escape($name) + "['""]?:\s*\r?\n(?<data>(?: {8}[^\r\n]*\r?\n)+)")
    $commit = [regex]::Match($section.Groups['data'].Value, 'sha1-([a-f0-9]{40})').Groups[1].Value
    if (-not $commit -or $ledger.actions[$name].commit -cne $commit -or
        $ledger.actions[$name].source -cnotmatch '^https://[^/\s]+/.+') {
        throw "Action ledger lacks the locked commit and official source for $name."
    }
}

$created = -not $ArtifactsDirectory
$stage = Join-Path $evidence ('release-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $stage)
try {
    $restored = Join-Path $stage 'resolved'
    Invoke-Checked dotnet @('restore', 'analyzer/SharpDeps.Analyzer.slnx',
        '-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$restored")
    $assets = @(Get-ChildItem -LiteralPath $restored -Recurse -File -Filter 'project.assets.json')
    if (-not $assets.Count) { throw 'Analyzer restore did not produce resolved NuGet assets.' }
    $resolvedPins = @{}
    foreach ($asset in $assets) {
        $nuget = Read-Json $asset.FullName
        foreach ($library in $nuget.libraries.Keys) {
            if ($nuget.libraries[$library].type -cne 'package') { continue }
            $name, $version = $library.Split('/', 2)
            if (-not $centralPins.ContainsKey($name)) { continue }
            if ($version -cne $centralPins[$name]) { throw "NuGet resolved $library outside the recorded central version." }
            $resolvedPins[$name] = $version
        }
    }
    foreach ($name in $centralPins.Keys) {
        if (-not $resolvedPins.ContainsKey($name)) { throw "No restored analyzer project used the ledger pin for $name." }
    }

    if ($created) {
        $ArtifactsDirectory = Join-Path $stage 'packages'
        [void](New-Item -ItemType Directory -Path $ArtifactsDirectory)
        if (-not (Test-Path -LiteralPath 'node_modules/@vscode/vsce')) { Invoke-Checked $npm @('ci') }
        Invoke-Checked $npm @('run', 'check:vsix')
        Copy-Item -LiteralPath 'sharpdeps-check.vsix' -Destination (Join-Path $ArtifactsDirectory 'sharpdeps-check.vsix')
        foreach ($tool in @('Cli', 'Mcp')) {
            Invoke-Checked dotnet @('pack', "analyzer/src/SharpDeps.$tool/SharpDeps.$tool.csproj", '-c', 'Release',
                '--artifacts-path', (Join-Path $ArtifactsDirectory $tool), '-o', $ArtifactsDirectory)
        }
    }
    $vsix = Join-Path $ArtifactsDirectory 'sharpdeps-check.vsix'
    $cli = Join-Path $ArtifactsDirectory 'SharpDeps.Cli.0.6.0.nupkg'
    $mcp = Join-Path $ArtifactsDirectory 'SharpDeps.Mcp.0.6.0.nupkg'
    $result = (Invoke-Checked node @('scripts/check-release.js', '--vsix', $vsix, '--cli-package', $cli,
        '--mcp-package', $mcp)) -join [Environment]::NewLine | ConvertFrom-Json -AsHashtable
    if ($result.version -cne '0.6.0') { throw 'Repository release check did not report 0.6.0.' }
    foreach ($entry in @{vsix = $vsix; cli = $cli; mcp = $mcp}.GetEnumerator()) {
        $sha256 = (Get-FileHash -LiteralPath $entry.Value -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($result[$entry.Key].version -cne '0.6.0' -or $result[$entry.Key].sha256 -cne $sha256) {
            throw "Release check did not verify the exact $($entry.Key) archive at 0.6.0."
        }
    }

    $later = (Invoke-Checked git @('rev-parse', 'HEAD')).Trim()
    if ($later -cne $candidate -or @(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all')).Count) {
        throw 'Release check changed the candidate checkout.'
    }
    [ordered]@{
        schema = 'sharpdeps-release-identity/1'; candidate = $candidate
        release = $result; dependencyLedgerSha256 = (Get-FileHash -LiteralPath 'docs/development/dependency-ledger-0.6.0.json').Hash.ToLowerInvariant()
        npmDirect = @($direct).Count; dotnetResolved = $resolvedPins; dotnetAssets = $assets.Count; actions = @($actions).Count
    } | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $receipt -Encoding utf8
}
finally {
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Get-Item -LiteralPath $stage).FullName
        if ([IO.Path]::GetDirectoryName($resolved) -cne $evidence -or [IO.Path]::GetFileName($resolved) -cnotmatch '^release-[a-f0-9]{32}$') {
            throw 'Refusing to remove a path outside the release evidence scratch directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}


