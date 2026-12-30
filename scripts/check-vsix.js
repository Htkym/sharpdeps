const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const { checkVsix } = require('./check-release');

const repoRoot = path.resolve(__dirname, '..');
const vsce = require.resolve('@vscode/vsce/vsce');

function runVsce(args) {
  const result = spawnSync(process.execPath, [vsce, ...args], {
    cwd: repoRoot,
    encoding: 'utf8',
    windowsHide: true
  });
  if (result.status !== 0) {
    console.error(result.stdout);
    console.error(result.stderr);
    throw new Error(`vsce ${args.join(' ')} failed with ${result.status}`);
  }

  return result.stdout;
}

const REQUIRED = [
  'out/extension.js',
  'media/app/entry.js',
  'media/workers/elkLayout.worker.js',
  'media/styles/shell.css',
  'media/styles/graph.css',
  'analyzer/bin/cli/SharpDeps.Cli.dll',
  'analyzer/bin/cli/SharpDeps.Cli.runtimeconfig.json',
  'analyzer/bin/cli/SharpDeps.Cli.deps.json',
  'analyzer/bin/cli/SharpDeps.Mcp.dll',
  'analyzer/bin/cli/SharpDeps.Analysis.Markdown.dll',
  'analyzer/bin/cli/SharpDeps.Index.dll',
  'analyzer/bin/cli/Microsoft.Data.Sqlite.dll',
  'analyzer/bin/cli/SQLitePCLRaw.core.dll',
  'analyzer/bin/cli/SQLitePCLRaw.batteries_v2.dll',
  'analyzer/bin/cli/SQLitePCLRaw.provider.e_sqlite3.dll',
  'analyzer/bin/cli/Syntamark.dll',
  ...['x64', 'arm64'].flatMap((arch) => [
    'analyzer/bin/cli/runtimes/win-' + arch + '/native/e_sqlite3.dll',
    'analyzer/bin/cli/runtimes/linux-' + arch + '/native/libe_sqlite3.so',
    'analyzer/bin/cli/runtimes/linux-musl-' + arch + '/native/libe_sqlite3.so',
    'analyzer/bin/cli/runtimes/osx-' + arch + '/native/libe_sqlite3.dylib'
  ]),
  'resources/ELK-LICENSE.md',
  'resources/APACHE-2.0-LICENSE.txt',
  'resources/icon.png',
  'LICENSE.txt', // VSCE adds .txt to an extensionless LICENSE in the archive.
  'package.json',
  'readme.md',
  'README.ja.md',
  'docs/guide.md',
  'docs/guide.ja.md',
  'docs/mcp.md',
  'docs/mcp.ja.md',
  'docs/changes.md',
  'docs/changes.ja.md',
  'docs/multihop-comparison-results.md',
  'docs/multihop-comparison-results.json',
  'docs/forced-verification-results.md',
  'docs/context-reuse.md',
  'docs/metrics.md',
  'docs/process-observation.md',
  ...['overview', 'evidence', 'spacing', 'table'].flatMap((name) =>
    ['en', 'ja'].map((language) => `images/${name}-${language}.png`)
  ),
  'changelog.md',
  'THIRD-PARTY-NOTICES.md'
];

const FORBIDDEN = [
  'src/',
  'tests/',
  'schemas/',
  'docs/releasing.md',
  'docs/development/',
  'docs/contracts/',
  'eng/',
  'docs/implementation/',
  'docs/adr/',
  '.local/',
  'node_modules/',
  'analyzer/src/',
  'analyzer/tests/',
  'eng/oracles/',
  'media/viewer.js',
  'media/viewer.css',
  'media/graph/prototype.js',
  'out/extension.js.map',
  'media/app/entry.js.map',
  'media/workers/elkLayout.worker.js.map',
  'analyzer/bin/quick/',
  'analyzer/bin/semantic/',
  'analyzer/bin/query/',
  'analyzer/bin/cli/SharpDeps.Query.dll',
  'analyzer/bin/cli/SharpDeps.Analysis.Quick.dll'
];

async function main() {
  const packed = runVsce(['package', '--out', 'sharpdeps-check.vsix']);
  void packed;
  const vsixPath = path.join(repoRoot, 'sharpdeps-check.vsix');
  // Inspect the ZIP actually produced, including files with no recognised extension.
  const entries = await new Promise((resolve, reject) => {
    require('yauzl').open(vsixPath, { lazyEntries: true }, (error, zip) => {
      if (error) return reject(error);
      const names = [];
      zip.on('error', reject);
      zip.on('entry', (entry) => {
        names.push(entry.fileName.replace(/^extension\//, ''));
        zip.readEntry();
      });
      zip.on('end', () => resolve(names));
      zip.readEntry();
    });
  });
  const missing = REQUIRED.filter((entry) => !entries.includes(entry));
  const leaked = [
    ...FORBIDDEN.filter((entry) =>
      entries.some((name) => (entry.endsWith('/') ? name.startsWith(entry) : name === entry))
    )
  ];

  const identity = await checkVsix(vsixPath);
  const report = {
    version: identity.version,
    syntamark: identity.syntamark,
    checkedAt: new Date().toISOString(),
    vsix: path.basename(vsixPath),
    bytes: fs.statSync(vsixPath).size,
    sha256: require('node:crypto')
      .createHash('sha256')
      .update(fs.readFileSync(vsixPath))
      .digest('hex'),
    packagedEntries: entries.length,
    required: REQUIRED.map((entry) => ({ entry, present: entries.includes(entry) })),
    forbidden: FORBIDDEN.map((entry) => ({ entry, present: leaked.includes(entry) })),
    ok: missing.length === 0 && leaked.length === 0 && fs.statSync(vsixPath).size <= 30_000_000
  };

  const evidenceDirectory = path.join(repoRoot, '.local', 'verification');
  fs.mkdirSync(evidenceDirectory, { recursive: true });
  fs.writeFileSync(
    path.join(evidenceDirectory, 'sd-029-vsix.json'),
    `${JSON.stringify(report, null, 2)}\n`,
    'utf8'
  );

  console.log(`VSIX ${report.vsix}: ${report.bytes} bytes, ${report.packagedEntries} entries`);
  if (missing.length > 0) {
    console.error(`Missing from the VSIX: ${missing.join(', ')}`);
  }

  if (leaked.length > 0) {
    console.error(`Should not be packaged: ${leaked.join(', ')}`);
  }

  if (!report.ok) {
    process.exit(1);
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
