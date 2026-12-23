import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {
  assemblyPath,
  checkSyntamarkLock,
  exactVersion,
  hash,
  pin,
  readArchive,
  syntamark
} from '../../scripts/check-release.js';

const read = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));

export async function verifyConsumerArtifacts(file) {
  const assets = read(file);
  const { restore, frameworks } = assets.project;
  assert.equal(
    restore.restoreLockProperties?.restoreLockedMode,
    true,
    'Restore with --locked-mode'
  );
  assert.ok(Object.hasOwn(restore.sources, pin.source), 'NuGet.org source missing');
  checkSyntamarkLock(read(path.join(path.dirname(restore.projectPath), 'packages.lock.json')));

  const reference = syntamark(frameworks[pin.targetFramework].dependencies, 'Syntamark');
  assert.equal(reference.target, 'Package');
  assert.equal(reference.version, exactVersion, 'Restored Syntamark constraint');
  const library = syntamark(assets.libraries);
  assert.equal(library.type, 'package');
  assert.equal(library.path, 'syntamark/' + pin.componentVersion, 'Restored package path');
  assert.equal(library.sha512, pin.contentHash, 'Restored package hash');
  assert.ok(assets.targets[pin.targetFramework], 'Restored framework missing');
  for (const target of Object.values(assets.targets)) {
    const runtime = syntamark(target);
    assert.equal(runtime.type, 'package');
    assert.deepEqual(Object.keys(runtime.compile), [assemblyPath], 'Restored compile target');
    assert.deepEqual(Object.keys(runtime.runtime), [assemblyPath], 'Restored runtime target');
    assert.deepEqual(runtime.dependencies ?? {}, {}, 'Restored Syntamark dependencies');
  }

  assert.ok(Object.hasOwn(assets.packageFolders, restore.packagesPath), 'Restored package folder');
  const directory = path.join(restore.packagesPath, library.path);
  const metadata = read(path.join(directory, '.nupkg.metadata'));
  assert.equal(metadata.source, pin.source, 'Unexpected Syntamark source');
  assert.equal(metadata.contentHash, pin.contentHash, 'NuGet cache hash');
  const archive = path.join(directory, `syntamark.${pin.componentVersion}.nupkg`);
  const bytes = fs.readFileSync(archive);
  assert.equal(bytes.length, pin.byteLength, 'Syntamark package length');
  const sha256 = hash(bytes);
  assert.equal(sha256, pin.sha256, 'Syntamark package SHA256');
  assert.equal(
    fs.readFileSync(archive + '.sha512', 'utf8').trim(),
    createHash('sha512').update(bytes).digest('base64'),
    'NuGet archive SHA512'
  );
  const entries = await readArchive(
    archive,
    (name) => name === assemblyPath || name === 'Syntamark.nuspec'
  );
  assert.ok(
    entries['Syntamark.nuspec'].includes(`commit="${pin.sourceCommit}"`),
    'Syntamark source commit'
  );
  assert.equal(
    hash(entries[assemblyPath]),
    pin.assemblySha256,
    'Packaged Syntamark assembly SHA256'
  );
  const assemblySha256 = hash(fs.readFileSync(path.join(directory, assemblyPath)));
  assert.equal(assemblySha256, pin.assemblySha256, 'Restored Syntamark assembly SHA256');
  return {
    state: 'ARTIFACT_GATE_PASS',
    packageId: pin.packageId,
    componentVersion: pin.componentVersion,
    source: metadata.source,
    contentHash: metadata.contentHash,
    byteLength: bytes.length,
    sha256,
    assemblySha256
  };
}

if (import.meta.main) {
  assert.equal(
    process.argv.length,
    3,
    'Usage: node eng/markdown/Verify-ConsumerArtifacts.mjs <project.assets.json>'
  );
  console.log(JSON.stringify(await verifyConsumerArtifacts(process.argv[2])));
}
