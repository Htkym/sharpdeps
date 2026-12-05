import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { fileURLToPath } from 'node:url';

// Read-only artifact gate; no restore, copy, packing, publishing or executing source.
const args = process.argv.slice(2);
if (args.length !== 3 && args.length !== 4)
  throw new Error(
    'Usage: node eng/markdown/Verify-ConsumerArtifacts.mjs <pair-manifest.json> <feed> <project.assets.json> [pin.json]'
  );
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const read = (p) => JSON.parse(fs.readFileSync(p, 'utf8'));
const pin = read(args[3] ?? path.join(root, 'docs/contracts/markdown-runtime-pin.json'));
const pair = read(args[0]);
const hash = (b) => createHash('sha256').update(b).digest('hex');
for (const key of [
  'componentVersion',
  'sourceCommit',
  'canonicalSourceHash',
  'parserVersion',
  'contractVersion',
  'profileId'
])
  if (pair[key] !== pin[key]) throw new Error('Pair metadata mismatch: ' + key);
if (!same(pair.sourceRepository, pin.sourceRepository))
  throw new Error('Pair source repository identity mismatch');
if (!same(pair.dependencies, pin.dependencies))
  throw new Error('Pair dependency identity mismatch');
function same(a, b) {
  if (a === b) return true;
  if (
    !a ||
    !b ||
    typeof a !== 'object' ||
    typeof b !== 'object' ||
    Array.isArray(a) !== Array.isArray(b)
  )
    return false;
  const keys = Object.keys(a).sort();
  return (
    keys.length === Object.keys(b).length &&
    keys.every((k) => Object.hasOwn(b, k) && same(a[k], b[k]))
  );
}
const checked = [];
for (const kind of ['runtime', 'source']) {
  const expected = pin.artifacts[kind];
  if (!same(pair.artifacts[kind], expected))
    throw new Error('Pair artifact record mismatch: ' + kind);
  if (path.basename(expected.fileName) !== expected.fileName)
    throw new Error('Invalid package filename');
  const bytes = fs.readFileSync(path.join(args[1], expected.fileName));
  if (bytes.length !== expected.byteLength || hash(bytes) !== expected.sha256)
    throw new Error('Immutable package bytes mismatch: ' + kind);
  checked.push({ kind, sha256: hash(bytes), bytes: bytes.length });
}
const assets = read(args[2]);
const runtimeId = pin.artifacts.runtime.packageId;
const runtimeKey = runtimeId + '/' + pin.componentVersion;
if (!assets.libraries[runtimeKey]) throw new Error('Restored runtime exact version missing');
const runtimeVersions = Object.keys(assets.libraries).filter((k) => k.startsWith(runtimeId + '/'));
if (runtimeVersions.length !== 1) throw new Error('Ambiguous restored package version');
const dependencyVersions = {};
for (const dependency of pin.dependencies) {
  const key = dependency.packageId + '/' + dependency.version;
  const versions = Object.keys(assets.libraries).filter((k) =>
    k.startsWith(dependency.packageId + '/')
  );
  if (!assets.libraries[key] || versions.length !== 1)
    throw new Error(
      'Restored dependency exact version missing or ambiguous: ' + dependency.packageId
    );
  dependencyVersions[dependency.packageId] = dependency.version;
}
const tfm = 'net11.0';
const assemblyEntry = `lib/${tfm}/Syntamark.dll`;
const runtimeTargets = Object.entries(assets.targets).flatMap(([name, target]) =>
  name.split('/')[0] === tfm && target[runtimeKey] ? [target[runtimeKey]] : []
);
if (runtimeTargets.length === 0) throw new Error('Restored runtime target missing');
for (const target of runtimeTargets) {
  if (!Object.hasOwn(target.runtime ?? {}, assemblyEntry))
    throw new Error('Restored runtime assembly target mismatch');
  const dependencies = target.dependencies ?? {};
  if (!same(Object.keys(dependencies).sort(), Object.keys(dependencyVersions).sort()))
    throw new Error('Restored runtime dependency set differs from the pinned contract');
}
const relative = assets.libraries[runtimeKey].path;
if (relative !== 'syntamark/' + pin.componentVersion)
  throw new Error('Unexpected restored package path');
let restored;
for (const folder of Object.keys(assets.packageFolders)) {
  const file = path.join(folder, relative, 'syntamark.' + pin.componentVersion + '.nupkg');
  if (!fs.existsSync(file)) continue;
  const bytes = fs.readFileSync(file);
  const assemblySha256 = hash(fs.readFileSync(path.join(folder, relative, assemblyEntry)));
  if (
    bytes.length !== pin.artifacts.runtime.byteLength ||
    hash(bytes) !== pin.artifacts.runtime.sha256 ||
    assemblySha256 !== pin.artifacts.runtime.assemblySha256[tfm]
  )
    throw new Error('Restored package/assembly hash mismatch');
  restored = { path: file, sha256: hash(bytes), assemblySha256 };
  break;
}
if (!restored) throw new Error('Restored runtime package bytes unavailable');
{
  const sourceId = pin.artifacts.source.packageId;
  const sourceKey = sourceId + '/' + pin.componentVersion;
  if (
    !assets.libraries[sourceKey] ||
    Object.keys(assets.libraries).filter((k) => k.startsWith(sourceId + '/')).length !== 1
  )
    throw new Error('Restored source exact version missing or ambiguous');
  const sourcePath = assets.libraries[sourceKey].path;
  if (sourcePath !== 'syntamark.source/' + pin.componentVersion)
    throw new Error('Unexpected restored source package path');
  let verified = false;
  for (const folder of Object.keys(assets.packageFolders)) {
    const file = path.join(
      folder,
      sourcePath,
      'syntamark.source.' + pin.componentVersion + '.nupkg'
    );
    if (!fs.existsSync(file)) continue;
    const bytes = fs.readFileSync(file);
    if (
      bytes.length !== pin.artifacts.source.byteLength ||
      hash(bytes) !== pin.artifacts.source.sha256
    )
      throw new Error('Restored source package hash mismatch');
    verified = true;
    break;
  }
  if (!verified) throw new Error('Restored source package bytes unavailable');
}
process.stdout.write(
  JSON.stringify({
    task: 'SD2-03',
    state: 'ARTIFACT_GATE_PASS',
    checked,
    restored,
    dependencyVersions,
    yamlVersion: dependencyVersions.YamlDotNet ?? null
  }) + '\n'
);
