const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { spawnSync } = require('node:child_process');
const { performance } = require('node:perf_hooks');
const { createHash } = require('node:crypto');
const repo = path.resolve(__dirname, '..');
const root = path.join(repo, '.local', 'perf-index');
const fixture = path.join(root, 'medium');
const host = path.join(repo, 'analyzer/bin/cli/SharpDeps.Cli.dll');
const evidencePath = path.join(repo, '.local/verification/saved-map-performance.json');
fs.mkdirSync(path.dirname(evidencePath), { recursive: true });
const projects = 30,
  filesPerProject = 100;
fs.mkdirSync(fixture, { recursive: true });
const projectName = (p) => `P${String(p).padStart(2, '0')}`;
for (let p = 0; p < projects; p++) {
  const name = projectName(p),
    dir = path.join(fixture, name);
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(
    path.join(dir, `${name}.csproj`),
    `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><EnableNETAnalyzers>false</EnableNETAnalyzers></PropertyGroup>${p ? `<ItemGroup><ProjectReference Include="../${projectName(p - 1)}/${projectName(p - 1)}.csproj" /></ItemGroup>` : ''}</Project>`
  );
  for (let t = 0; t < filesPerProject; t++) {
    const lines = [`namespace ${name};`, `public class C${t} {`];
    for (let n = 1; n <= 24; n++)
      lines.push(`public ${projectName(Math.max(0, p - 1))}.C${(t + n) % 100} F${n};`);
    for (let n = 1; n <= 3; n++)
      lines.push(`public C${(t + n * 7) % 100} M${n}(C${(t + n * 7) % 100} value) => value;`);
    if (p === 0 && t === 0) for (let n = 0; n < 100; n++) lines.push(`public C1 Repeated${n};`);
    lines.push(
      `public System.Collections.Generic.List<C${(t + 37) % 100}> Items;`,
      `public object Make() => new C${(t + 53) % 100}();`,
      '}'
    );
    fs.writeFileSync(path.join(dir, `C${t}.cs`), lines.join('\n'));
  }
}
const solution = path.join(fixture, 'Medium.slnx');
fs.writeFileSync(
  solution,
  `<Solution>${Array.from({ length: projects }, (_, p) => `<Project Path="${projectName(p)}/${projectName(p)}.csproj"/>`).join('')}</Solution>`
);
const manifest = {
  projects,
  csharpFiles: projects * filesPerProject,
  writtenReferencesPerFile: 34,
  extraRepeatedReferences: 100,
  expectedTypesAtLeast: 3000,
  structure:
    'Project chain; 24 cross-project fields, 3 local signature methods, generic List and constructor per file. Intra-project SCCs and external types included.'
};
fs.writeFileSync(path.join(root, 'manifest.json'), JSON.stringify(manifest, null, 2));
const restore = spawnSync('dotnet', ['restore', solution], { encoding: 'utf8', timeout: 180000 });
fs.writeFileSync(path.join(root, 'restore.log'), restore.stdout + restore.stderr);
if (restore.status !== 0) throw new Error('Fixture restore failed.');
function measure(...args) {
  const start = performance.now();
  const result = spawnSync('dotnet', [host, ...args, '--root', fixture, '--json'], {
    timeout: 300000,
    windowsHide: true,
    maxBuffer: 256 * 1024 * 1024
  });
  const ms = performance.now() - start;
  if (result.status !== 0)
    throw (
      result.error ?? new Error(result.stderr.toString() || result.stdout.toString().slice(0, 1024))
    );
  const bytes = result.stdout.length;
  const data = JSON.parse(result.stdout.toString('utf8'));
  return { ms, bytes, data };
}
const runs = [];
for (let trial = 0; trial < 3; trial++) {
  const sync = measure('sync', '--full', '--trusted', '--quiet', '--target', solution);
  const { ms, bytes, data } = measure('relations', '--map');
  const types = data.nodes.filter((node) => node.kind === 'Type').length;
  if (
    data.generation !== sync.data.epoch ||
    types < manifest.expectedTypesAtLeast ||
    data.variants.length !== projects ||
    data.edges.length !== sync.data.edges
  )
    throw new Error('Incomplete or mismatched index generation.');
  runs.push({ syncMs: sync.ms, mapMs: ms, mapBytes: bytes, types, ...sync.data });
}
const report = {
  checkedAt: new Date().toISOString(),
  hostSha256: createHash('sha256').update(fs.readFileSync(host)).digest('hex'),
  environment: {
    platform: process.platform,
    arch: process.arch,
    cpu: os.cpus()[0].model,
    logicalProcessors: os.cpus().length,
    memoryBytes: os.totalmem(),
    sdk: spawnSync('dotnet', ['--version'], { encoding: 'utf8' }).stdout.trim()
  },
  fixture: manifest,
  runs
};
fs.writeFileSync(evidencePath, JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify(report, null, 2));
