import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { assemblyPath, checkSyntamarkPayload, pin } from '../../scripts/check-release.js';
import { verifyConsumerArtifacts } from './Verify-ConsumerArtifacts.mjs';

const source =
  process.env.SHARPDEPS_MARKDOWN_ASSETS ??
  path.resolve(
    import.meta.dirname,
    '../../analyzer/src/SharpDeps.Analysis.Markdown/obj/project.assets.json'
  );
const key = 'Syntamark/' + pin.componentVersion;
const read = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));
const write = (file, data) => fs.writeFileSync(file, JSON.stringify(data));

function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sharpdeps-artifact-gate-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const assets = read(source);
  const { restore } = assets.project;
  const lock = read(path.join(path.dirname(restore.projectPath), 'packages.lock.json'));
  const relative = 'syntamark/' + pin.componentVersion;
  const directory = path.join(root, relative);
  fs.cpSync(path.join(restore.packagesPath, relative), directory, { recursive: true });
  restore.projectPath = path.join(root, 'Consumer.csproj');
  restore.packagesPath = root;
  assets.packageFolders = { [root]: {} };
  return {
    assets,
    directory,
    dependency: lock.dependencies[pin.targetFramework].Syntamark,
    target: assets.targets[pin.targetFramework][key],
    run() {
      const file = path.join(root, 'project.assets.json');
      write(file, assets);
      write(path.join(root, 'packages.lock.json'), lock);
      return verifyConsumerArtifacts(file);
    }
  };
}

test('the real locked NuGet restore matches the signed package and extracted assembly', async () => {
  const result = await verifyConsumerArtifacts(source);
  assert.equal(result.source, 'https://api.nuget.org/v3/index.json');
  assert.equal(result.state, 'ARTIFACT_GATE_PASS');
});

test('an unlocked restore or stale direct lock cannot pass with valid package bytes', async (t) => {
  const f = fixture(t);
  f.assets.project.restore.restoreLockProperties.restoreLockedMode = false;
  await assert.rejects(f.run(), /--locked-mode/);
  f.assets.project.restore.restoreLockProperties.restoreLockedMode = true;
  f.dependency.contentHash = 'stale';
  await assert.rejects(f.run(), /lock hash/);
});

test('the old Source package and ambiguous runtime versions are rejected', async (t) => {
  const f = fixture(t);
  for (const other of ['syntamark.source/3.0.0', 'Syntamark/3.0.0']) {
    f.assets.libraries[other] = {};
    await assert.rejects(f.run(), /Expected only Syntamark/);
    delete f.assets.libraries[other];
  }
});

test('an alternate source cannot supply a same-version package', async (t) => {
  const f = fixture(t);
  const file = path.join(f.directory, '.nupkg.metadata');
  write(file, { ...read(file), source: 'file:///local-feed' });
  await assert.rejects(f.run(), /Unexpected Syntamark source/);
});

test('runtime targets must match the framework and remain dependency-free', async (t) => {
  const f = fixture(t);
  f.target.dependencies = { YamlDotNet: '18.1.0' };
  await assert.rejects(f.run(), /Restored Syntamark dependencies/);
  delete f.target.dependencies;
  f.target.runtime = { 'lib/net10.0/Syntamark.dll': {} };
  await assert.rejects(f.run(), /Restored runtime target/);
  f.assets.targets = {};
  await assert.rejects(f.run(), /Restored framework missing/);
});

test('both restored DLL and signed package bytes are checked', async (t) => {
  const f = fixture(t);
  fs.writeFileSync(path.join(f.directory, assemblyPath), 'wrong DLL');
  await assert.rejects(f.run(), /Restored Syntamark assembly SHA256/);
  const archive = path.join(f.directory, 'syntamark.' + pin.componentVersion + '.nupkg');
  const bytes = fs.readFileSync(archive);
  bytes[0] ^= 1;
  fs.writeFileSync(archive, bytes);
  await assert.rejects(f.run(), /package SHA256/);
});

test('the packaged CLI and VSIX must ship exactly the declared Syntamark runtime', (t) => {
  const f = fixture(t);
  const binding = { Syntamark: pin.componentVersion };
  const deps = {
    libraries: { [key]: { type: 'package', sha512: 'sha512-' + pin.contentHash } },
    runtimeTarget: { name: 'app' },
    targets: {
      app: {
        [key]: { runtime: f.target.runtime },
        'SharpDeps.Analysis.Markdown/1.0.0': { dependencies: binding }
      }
    }
  };
  const prefix = 'extension/analyzer/bin/cli/';
  const entries = {
    [prefix + 'SharpDeps.Analysis.Markdown.dll']: Buffer.from('analyzer'),
    [prefix + 'SharpDeps.Cli.deps.json']: Buffer.from(JSON.stringify(deps)),
    [prefix + 'Syntamark.dll']: fs.readFileSync(path.join(f.directory, assemblyPath))
  };
  checkSyntamarkPayload(entries, prefix);
  const other = Buffer.from('wrong DLL');
  assert.throws(
    () => checkSyntamarkPayload({ ...entries, 'extra/Syntamark.dll': other }, prefix),
    /Syntamark payload/
  );
  assert.throws(
    () => checkSyntamarkPayload({ ...entries, [prefix + 'Syntamark.dll']: other }, prefix),
    /assembly SHA256/
  );
  binding.Syntamark = '3.0.0';
  entries[prefix + 'SharpDeps.Cli.deps.json'] = Buffer.from(JSON.stringify(deps));
  assert.throws(() => checkSyntamarkPayload(entries, prefix), /Markdown runtime binding/);
  binding.Syntamark = pin.componentVersion;
  deps.libraries[key].sha512 = 'stale';
  entries[prefix + 'SharpDeps.Cli.deps.json'] = Buffer.from(JSON.stringify(deps));
  assert.throws(() => checkSyntamarkPayload(entries, prefix), /dependency hash/);
});
