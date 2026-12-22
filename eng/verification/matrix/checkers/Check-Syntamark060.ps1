[CmdletBinding()]
param(
    [string] $CliPackage,
    [string] $McpPackage
)

$ErrorActionPreference = 'Stop'
. (Join-Path $env:HARNESS_REFERENCE_DIR 'Feature-CheckCommon.ps1')
$scratch = Start-FeatureCheck 'syntamark'
if ([bool]$CliPackage -ne [bool]$McpPackage) {
    throw 'Provide both final package paths or let the checker pack both products.'
}
$archives = @{}
if ($CliPackage) {
    $archives['SharpDeps.Cli'] = (Resolve-Path -LiteralPath $CliPackage).Path
    $archives['SharpDeps.Mcp'] = (Resolve-Path -LiteralPath $McpPackage).Path
}

function Get-ArchiveAssemblyHashes([string] $Path, [string] $RequiredEntry) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entries = @($archive.Entries | Where-Object Name -IEQ 'Syntamark.dll')
        if (@($entries | Where-Object FullName -CEQ $RequiredEntry).Count -ne 1) {
            throw "Missing or duplicate $RequiredEntry in $Path."
        }
        foreach ($entry in $entries) {
            $stream = $entry.Open()
            try {
                @{ entry = $entry.FullName; sha256 = (Get-FileHash -Algorithm SHA256 -InputStream $stream).Hash.ToLowerInvariant() }
            }
            finally {
                $stream.Dispose()
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

$release = 'https://github.com/Htkym/syntamark/releases/tag/v3.0.0'
$pairSha = '8514abb4b460158ae4de127dcb78c0493057e34a8915f6ce883ef38e6c09fe84'
$sourceCommit = '41d47084b7bf20dccafce107601fecc272a04ca6'
$oldParserVersion = '1/42136e5e42d027dc15b4487b4fe381b21bcaf47ab1d30fb954ec21fbff25560f'
$feed = (Resolve-Path -LiteralPath 'eng/markdown/feed').Path
$pairPath = Join-Path $feed 'pair-manifest-3.0.0.json'
if ((Get-Sha256 $pairPath) -cne $pairSha) { throw "The pair bytes must match the official v3.0.0 release at $release." }
$pair = Read-JsonFile $pairPath
$pinPath = 'docs/contracts/markdown-runtime-pin.json'
$pin = Read-JsonFile $pinPath
if ($pair.componentVersion -cne '3.0.0' -or $pair.sourceCommit -cne $sourceCommit -or
    $pair.contractVersion -cne '2.0' -or -not $pair.parserVersion -or $pair.parserVersion -ceq $oldParserVersion -or
    $pin.parserVersion -cne $pair.parserVersion -or $pin.contractVersion -cne '2.0') {
    throw 'The component, source, runtime pin, or external parser contract is inconsistent.'
}
$assemblySha = $pair.artifacts.runtime.assemblySha256['net11.0']
if ($assemblySha -cnotmatch '^[0-9a-f]{64}$' -or $pin.artifacts.runtime.assemblySha256['net11.0'] -cne $assemblySha) {
    throw 'The runtime pin differs from the official net11.0 assembly hash.'
}

$packages = @(foreach ($kind in 'runtime', 'source') {
    $package = $pair.artifacts[$kind]
    $id = if ($kind -eq 'runtime') { 'Syntamark' } else { 'Syntamark.Source' }
    if ($package.packageId -cne $id -or $package.componentVersion -cne '3.0.0' -or
        $package.fileName -cne "$id.3.0.0.nupkg") {
        throw "The official manifest does not describe the expected $id package."
    }
    $file = Join-Path $feed $package.fileName
    if ((Get-Sha256 $file) -cne $package.sha256 -or (Get-Item -LiteralPath $file).Length -ne $package.byteLength) {
        throw "The local package differs from the official archive: $id."
    }
    if ($kind -eq 'runtime') {
        $entry = 'lib/net11.0/Syntamark.dll'
        $entries = @(Get-ArchiveAssemblyHashes $file $entry)
        if (($entries | Where-Object entry -CEQ $entry).sha256 -cne $assemblySha) {
            throw 'The net11.0 assembly in the runtime nupkg differs from the official hash.'
        }
    }
    @{ id = $id; file = $package.fileName; sha256 = $package.sha256; byteLength = $package.byteLength }
})

$normal = Join-Path $scratch 'normal'
$session = Join-Path $scratch 'session'
$artifactProperties = @('-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$normal/artifacts")
$previousNuGet = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = Join-Path $scratch 'packages'
    $normalMarkdown = @(Test-DotNetCases 'SharpDeps.Markdown.Tests' $normal 'markdown' @(
        'FormalSelectionBindsBothPackagesAndTheLoadedRuntimeToTheReleasePin',
        'ActualRuntimeFactsMatchTheLithoRuntimeAndSourceConsumerGolden',
        'RejectsPreviousVersionStamp'))
    $normalCli = @(Test-DotNetCases 'SharpDeps.Cli.Tests' $normal 'cli' @(
        'RealIndexingPublishesTheOriginalBareGenericInputAndPreservesThePinnedGeneration'))
    $sessionMarkdown = @(Test-DotNetCases 'SharpDeps.Markdown.Tests' $session 'markdown-sessions' @(
        'SupportedEditsUndoAndUnsupportedTransitionsMatchColdFactsSyntaxIdentityAndProjection',
        'RejectsPreviousVersionStamp') @('-p:SharpDepsUseMarkdownSessions=true'))
    $sessionCli = @(Test-DotNetCases 'SharpDeps.Cli.Tests' $session 'cli-sessions' @(
        'OwnerSessionsCacheCatalogRefreshAndPublicationRejectionMatchTheSavedColdOracle') @('-p:SharpDepsUseMarkdownSessions=true'))

    Invoke-Checked node @('--test', 'eng/markdown/Verify-ConsumerArtifacts.Tests.mjs') | Out-Host
    $markdown = 'analyzer/src/SharpDeps.Analysis.Markdown/SharpDeps.Analysis.Markdown.csproj'
    $assets = Invoke-Checked dotnet (@('msbuild', $markdown, '-getProperty:ProjectAssetsFile') + $artifactProperties)
    $artifactGate = (Invoke-Checked node @('eng/markdown/Verify-ConsumerArtifacts.mjs',
        $pairPath, $feed, $assets, $pinPath)) -join [Environment]::NewLine | ConvertFrom-Json -AsHashtable
    if ($artifactGate.state -cne 'ARTIFACT_GATE_PASS' -or $artifactGate.restored.assemblySha256 -cne $assemblySha) {
        throw 'The repository gate did not verify the restored net11.0 artifact.'
    }

    $productVersion = (Read-JsonFile 'package.json').version
    $products = @(foreach ($id in 'SharpDeps.Cli', 'SharpDeps.Mcp') {
        $archive = $archives[$id]
        if (-not $archive) {
            $project = "analyzer/src/$id/$id.csproj"
            $packageDir = Join-Path $scratch 'product-packages'
            Invoke-Checked dotnet (@('pack', $project, '-c', 'Release', '-o', $packageDir, '-m:1') + $artifactProperties) | Out-Host
            $archive = Join-Path $packageDir "$id.$productVersion.nupkg"
        }
        if ([IO.Path]::GetFileName($archive) -cne "$id.$productVersion.nupkg") {
            throw "The $id archive filename does not match the candidate product version."
        }
        $hashes = @(Get-ArchiveAssemblyHashes $archive 'tools/net11.0/any/Syntamark.dll')
        if (@($hashes | Where-Object sha256 -CNE $assemblySha).Count -ne 0) {
            throw "Packaged Syntamark in $id does not match the official net11.0 DLL."
        }
        @{ id = $id; archive = "$id.$productVersion.nupkg"; archiveSha256 = Get-Sha256 $archive; assemblies = $hashes }
    })
}
finally {
    $env:NUGET_PACKAGES = $previousNuGet
}

Complete-FeatureCheck 'syntamark' @{
    release = $release
    tag = 'v3.0.0'
    sourceCommit = $sourceCommit
    pairManifestSha256 = $pairSha
    parserVersion = $pair.parserVersion
    priorParserVersion = $oldParserVersion
    contractVersion = $pair.contractVersion
    net11AssemblySha256 = $assemblySha
    upstreamPackages = $packages
    productPackages = $products
    normalMarkdownTests = $normalMarkdown
    normalCliTests = $normalCli
    sessionMarkdownTests = $sessionMarkdown
    sessionCliTests = $sessionCli
}
