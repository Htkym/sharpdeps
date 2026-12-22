[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $CliPackage,
    [Parameter(Mandatory)] [string] $Vsix,
    [string] $AssetsFile = 'analyzer/src/SharpDeps.Analysis.Markdown/obj/project.assets.json'
)

$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../../../..' -Resolve
$restored = node (Join-Path $root 'eng/markdown/Verify-ConsumerArtifacts.mjs') $AssetsFile
if ($LASTEXITCODE -ne 0) { throw 'Locked Syntamark artifact verification failed.' }
$identity = node (Join-Path $root 'scripts/check-release.js') --cli-package $CliPackage --vsix $Vsix
if ($LASTEXITCODE -ne 0) { throw 'SharpDeps package verification failed.' }

$report = $identity | ConvertFrom-Json -AsHashtable
$report.restored = $restored | ConvertFrom-Json -AsHashtable
if ($report.restored.state -cne 'ARTIFACT_GATE_PASS' -or
    $report.restored.assemblySha256 -cne $report.cli.syntamark.assemblySha256 -or
    $report.restored.assemblySha256 -cne $report.vsix.syntamark.assemblySha256) {
    throw 'Restored, CLI and VSIX Syntamark assemblies differ.'
}
$report | ConvertTo-Json -Depth 8
