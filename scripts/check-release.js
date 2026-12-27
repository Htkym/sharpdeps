// Candidate identity checks are local reads. --tag additionally gates stable publication.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const pin = require('../docs/contracts/markdown-runtime-pin.json');
const root = path.resolve(__dirname, '..');
const stable = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const os = require('node:os');
const { execFileSync } = require('node:child_process');
const hash = (bytes) => crypto.createHash('sha256').update(bytes).digest('hex');
const read = (name) => fs.readFileSync(path.join(root, name), 'utf8');
const xmlValue = (xml, name) => {
  const matches = [...xml.matchAll(new RegExp(`<${name}>([^<]+)</${name}>`, 'g'))];
  assert.equal(matches.length, 1, `Expected one ${name}`);
  return matches[0][1];
};

function analyzerTargetFramework() {
  const framework = xmlValue(read('analyzer/Directory.Build.props'), 'TargetFramework');
  assert.match(framework, /^net\d+\.\d+$/);
  return framework;
}

const packageKey = `Syntamark/${pin.componentVersion}`;
const exactVersion = `[${pin.componentVersion}, ${pin.componentVersion}]`;
const assemblyPath = `lib/${pin.targetFramework}/Syntamark.dll`;

function syntamark(entries, key = packageKey) {
  const ids = Object.keys(entries).filter((name) => /^Syntamark(?:[./]|$)/i.test(name));
  assert.deepEqual(ids, [key], 'Expected only ' + key);
  return entries[key];
}

function checkSyntamarkLock(lock) {
  const dependency = syntamark(lock.dependencies[pin.targetFramework], 'Syntamark');
  assert.equal(dependency.type, 'Direct', 'Syntamark lock type');
  assert.equal(dependency.requested, exactVersion, 'Syntamark lock constraint');
  assert.equal(dependency.resolved, pin.componentVersion, 'Syntamark lock version');
  assert.equal(dependency.contentHash, pin.contentHash, 'Syntamark lock hash');
  assert.deepEqual(dependency.dependencies ?? {}, {}, 'Syntamark lock dependencies');
}

function checkDefinitions(tag) {
  const manifest = JSON.parse(read('package.json'));
  const lock = JSON.parse(read('package-lock.json'));
  const cli = read('analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj');
  assert.match(manifest.version, stable, 'VSIX version must be a stable-shaped candidate base');
  assert.equal(lock.version, manifest.version, 'Lock version');
  assert.equal(lock.packages[''].version, manifest.version, 'Lock root version');
  assert.equal(xmlValue(cli, 'PackageId'), 'SharpDeps');
  assert.equal(xmlValue(cli, 'Version'), manifest.version, 'CLI/VSIX candidate base');
  assert.equal(xmlValue(cli, 'ToolCommandName'), 'sharpdeps');
  assert.equal(xmlValue(cli, 'PackAsTool'), 'true');
  const directory = 'analyzer/src/SharpDeps.Analysis.Markdown';
  const markdown = read(directory + '/SharpDeps.Analysis.Markdown.csproj');
  assert.ok(markdown.includes('<PackageReference Include="Syntamark" />'));
  assert.ok(
    read('analyzer/Directory.Packages.props').includes(
      `<PackageVersion Include="Syntamark" Version="[${pin.componentVersion}]" />`
    )
  );
  assert.doesNotMatch(markdown, /Syntamark\.Source/i);
  assert.equal(pin.packageId, 'Syntamark');
  assert.equal(pin.targetFramework, analyzerTargetFramework());
  assert.equal(pin.source, 'https://api.nuget.org/v3/index.json');
  checkSyntamarkLock(JSON.parse(read(directory + '/packages.lock.json')));
  if (tag !== undefined) {
    assert.equal(tag, `v${manifest.version}`, 'Tag must match the candidate base');
    assert.match(
      pin.componentVersion,
      stable,
      'Stable publication requires a stable Syntamark version'
    );
  }
  return {
    version: manifest.version,
    extensionId: `${manifest.publisher}.${manifest.name}`,
    releaseTag: `v${manifest.version}`,
    vsixFileName: `${manifest.name}-${manifest.version}.vsix`,
    cliPackageId: 'SharpDeps',
    syntamarkVersion: pin.componentVersion,
    stablePublicationAllowed: stable.test(pin.componentVersion),
    manifest
  };
}

async function readArchive(file, wanted, hashOnly = false) {
  return new Promise((resolve, reject) => {
    require('yauzl').open(file, { lazyEntries: true }, (error, zip) => {
      if (error) return reject(error);
      const entries = Object.create(null);
      let total = 0;
      zip.on('error', reject);
      zip.on('entry', (entry) => {
        if (!wanted(entry.fileName)) return zip.readEntry();
        total += entry.uncompressedSize;
        if (
          Object.hasOwn(entries, entry.fileName) ||
          entry.uncompressedSize > (hashOnly ? 64 : 32) * 1024 * 1024 ||
          total > 1024 * 1024 * 1024
        ) {
          zip.close();
          return reject(new Error(`Duplicate or oversized metadata/payload: ${entry.fileName}`));
        }
        zip.openReadStream(entry, (streamError, stream) => {
          if (streamError) return reject(streamError);
          const chunks = [];
          const digest = hashOnly ? crypto.createHash('sha256') : undefined;
          stream.on('error', reject);
          stream.on('data', (chunk) => (digest ? digest.update(chunk) : chunks.push(chunk)));
          stream.on('end', () => {
            entries[entry.fileName] = digest ? digest.digest('hex') : Buffer.concat(chunks);
            zip.readEntry();
          });
        });
      });
      zip.on('end', () => resolve(entries));
      zip.readEntry();
    });
  });
}

async function checkPublishedTool(sealed, published) {
  const wanted = (name) => !name.endsWith('/');
  const expected = await readArchive(sealed, wanted, true);
  const actual = await readArchive(published, wanted, true);
  assert.ok(Object.keys(expected).length, 'A sealed package must not be empty');
  // NuGet.org adds this repository-signature entry to uploaded unsigned archives.
  if (!Object.hasOwn(expected, '.signature.p7s')) delete actual['.signature.p7s'];
  assert.deepEqual(actual, expected, 'Published package differs from the sealed tool');
}

function artifactIdentity(file) {
  const bytes = fs.readFileSync(file);
  assert.ok(bytes.length <= 30_000_000, `Distribution exceeds 30 MB: ${file}`);
  return { file: path.basename(file), bytes: bytes.length, sha256: hash(bytes) };
}

function assertToolVersion(version, definition) {
  const resolved = version ?? definition.version;
  assert.ok(
    resolved === definition.version ||
      resolved.startsWith(`${definition.version}-ci.`) ||
      resolved.startsWith(`${definition.version}-rc.`),
    'Tool candidate version must use the declared base'
  );
  return resolved;
}

function checkCommonToolMetadata(entries, file, expectedPackageId, version, definition) {
  const specs = Object.keys(entries).filter((name) => name.endsWith('.nuspec'));
  assert.equal(specs.length, 1, `${expectedPackageId} nuspec`);
  const spec = entries[specs[0]].toString('utf8');
  assert.equal(xmlValue(spec, 'id'), expectedPackageId);
  assert.equal(xmlValue(spec, 'version'), version);
  assert.equal(xmlValue(spec, 'icon'), 'icon.png', `${expectedPackageId} icon metadata`);
  assert.equal(xmlValue(spec, 'readme'), 'README.md', `${expectedPackageId} readme metadata`);
  assert.ok(entries['README.md']?.length, `${expectedPackageId} user README payload`);
  assert.ok(entries['icon.png'], `${expectedPackageId} icon payload`);
  assert.deepEqual(
    entries['icon.png'],
    fs.readFileSync(path.join(root, definition.manifest.icon)),
    `${expectedPackageId} icon must match the extension source bytes`
  );
  assert.equal(path.basename(file), `${expectedPackageId}.${version}.nupkg`);
  return spec;
}

const isSyntamarkPayload = (name) =>
  /(^|\/)Syntamark\.(?:dll$|Source(?:[./]|$)|.*\.nupkg$)/i.test(name);

function checkSyntamarkPayload(entries, prefix) {
  const files = Object.keys(entries).filter(isSyntamarkPayload);
  assert.deepEqual(files, [prefix + 'Syntamark.dll'], 'Syntamark payload');
  const assemblySha256 = hash(entries[files[0]]);
  assert.equal(assemblySha256, pin.assemblySha256, 'Syntamark assembly SHA256');
  const deps = JSON.parse(entries[prefix + 'SharpDeps.Cli.deps.json']);
  const library = syntamark(deps.libraries);
  assert.equal(library.type, 'package', 'Syntamark dependency type');
  assert.equal(library.sha512, 'sha512-' + pin.contentHash, 'Syntamark dependency hash');
  const targets = deps.targets[deps.runtimeTarget.name];
  const target = syntamark(targets);
  const markdown = Object.keys(targets).filter((key) =>
    key.startsWith('SharpDeps.Analysis.Markdown/')
  );
  assert.equal(markdown.length, 1, 'Markdown analyzer dependency');
  assert.ok(
    entries[prefix + 'SharpDeps.Analysis.Markdown.dll']?.length,
    'Markdown analyzer assembly'
  );
  assert.equal(
    syntamark(targets[markdown[0]].dependencies, 'Syntamark'),
    pin.componentVersion,
    'Markdown runtime binding'
  );
  assert.deepEqual(Object.keys(target.runtime), [assemblyPath], 'Syntamark runtime');
  assert.deepEqual(target.dependencies ?? {}, {}, 'Syntamark dependencies');
  return { package: packageKey, assemblySha256 };
}

function checkNotices(entries, prefix = '') {
  const name = 'THIRD-PARTY-NOTICES.md';
  assert.deepEqual(entries[prefix + name], fs.readFileSync(path.join(root, name)), name);
}

async function checkVsix(file, definition = checkDefinitions()) {
  const prefix = 'extension/analyzer/bin/cli/';
  const entries = await readArchive(
    file,
    (name) =>
      [
        'extension/package.json',
        'extension.vsixmanifest',
        'extension/THIRD-PARTY-NOTICES.md',
        prefix + 'SharpDeps.Analysis.Markdown.dll',
        prefix + 'SharpDeps.Cli.deps.json'
      ].includes(name) || isSyntamarkPayload(name)
  );
  checkNotices(entries, 'extension/');
  const manifest = JSON.parse(entries['extension/package.json'].toString('utf8'));
  for (const key of ['name', 'publisher', 'version'])
    assert.equal(manifest[key], definition.manifest[key], `VSIX ${key}`);
  const identity = entries['extension.vsixmanifest'].toString('utf8').match(/<Identity\s+[^>]*\/>/);
  assert.ok(identity, 'VSIX Identity');
  for (const [key, value] of Object.entries({
    Id: manifest.name,
    Publisher: manifest.publisher,
    Version: manifest.version
  })) {
    assert.ok(identity[0].includes(`${key}="${value}"`), `VSIX Identity ${key}`);
  }
  return {
    ...artifactIdentity(file),
    version: manifest.version,
    syntamark: checkSyntamarkPayload(entries, prefix)
  };
}

const nativeRuntimes = ['win-x64', 'linux-x64'];
const runtimes = [...nativeRuntimes, 'linux-musl-x64', 'any'];

function toolsInFeed(file, version, definition) {
  return [
    file,
    ...runtimes.map((rid) =>
      path.join(path.dirname(file), `${definition.cliPackageId}.${rid}.${version}.nupkg`)
    )
  ];
}

async function checkCli(file, version, definition = checkDefinitions()) {
  version = assertToolVersion(version, definition);
  const paths = toolsInFeed(file, version, definition);
  const artifacts = paths.map(artifactIdentity);
  const bytes = artifacts.reduce((total, item) => total + item.bytes, 0);
  assert.ok(bytes <= 30_000_000, `Tool distribution exceeds 30 MB: ${bytes}`);
  const metadata = (name) =>
    ['icon.png', 'README.md', 'THIRD-PARTY-NOTICES.md', '.mcp/server.json'].includes(name) ||
    /^[^/]+\.nuspec$/.test(name);
  const settings = 'tools/any/any/DotnetToolSettings.xml';
  const entries = await readArchive(
    file,
    (name) => metadata(name) || name === settings || isSyntamarkPayload(name)
  );
  const spec = checkCommonToolMetadata(entries, file, definition.cliPackageId, version, definition);
  assert.match(spec, /<packageType\s+name="DotnetTool"/);
  assert.match(spec, /<packageType\s+name="McpServer"/);
  assert.ok(entries['.mcp/server.json'], 'Missing NuGet MCP server manifest');
  checkNotices(entries);
  assert.deepEqual(Object.keys(entries).filter(isSyntamarkPayload), []);
  const routing = entries[settings].toString('utf8');
  assert.match(routing, /<Command Name="sharpdeps"\s*\/>/);
  assert.deepEqual(
    [
      ...routing.matchAll(
        /<RuntimeIdentifierPackage RuntimeIdentifier="([^"]+)" Id="([^"]+)"\s*\/>/g
      )
    ]
      .map(([, rid, id]) => [rid, id])
      .sort(),
    runtimes.map((rid) => [rid, `${definition.cliPackageId}.${rid}`]).sort()
  );
  const server = JSON.parse(entries['.mcp/server.json'].toString('utf8'));
  assert.equal(server.version, version);
  const pkg = server.packages.find((item) => item.registryType === 'nuget');
  assert.equal(pkg?.identifier, definition.cliPackageId);
  assert.equal(pkg.version, version);
  assert.equal(pkg.runtimeHint, 'dnx');
  assert.equal(pkg.transport.type, 'stdio');
  assert.deepEqual(
    pkg.packageArguments.map(({ type, value }) => [type, value]),
    ['mcp', '--root', '{workspace_root}'].map((value) => ['positional', value])
  );
  assert.equal(pkg.packageArguments[2].variables.workspace_root.isRequired, true);
  const packages = [];
  const sqliteHashes = new Map();
  for (const [i, rid] of runtimes.entries()) {
    const prefix = `tools/${analyzerTargetFramework()}/${rid}/`;
    const win = rid === 'win-x64';
    const shim = `shims/${rid}/sharpdeps${win ? '.exe' : ''}`;
    const host = win ? 'nethost.dll' : 'libnethost.so';
    const sqlite =
      rid === 'any'
        ? ['x64', 'arm64'].flatMap((arch) => [
            `runtimes/win-${arch}/native/e_sqlite3.dll`,
            `runtimes/linux-${arch}/native/libe_sqlite3.so`,
            `runtimes/linux-musl-${arch}/native/libe_sqlite3.so`,
            `runtimes/osx-${arch}/native/libe_sqlite3.dylib`
          ])
        : [win ? 'e_sqlite3.dll' : 'libe_sqlite3.so'];
    const required = [
      'DotnetToolSettings.xml',
      'SharpDeps.Cli.dll',
      'SharpDeps.Cli.runtimeconfig.json',
      'SharpDeps.Cli.deps.json',
      'SharpDeps.Mcp.dll',
      'SharpDeps.Index.dll',
      'SharpDeps.Analysis.Markdown.dll',
      'Syntamark.dll',
      ...sqlite
    ];
    const runtime = paths[i + 1];
    const files = await readArchive(
      runtime,
      (name) =>
        metadata(name) ||
        isSyntamarkPayload(name) ||
        name.includes('/shims/') ||
        name.startsWith('licenses/dotnet/') ||
        name === prefix + host ||
        required.some((item) => name === prefix + item)
    );
    const id = `${definition.cliPackageId}.${rid}`;
    assert.match(
      checkCommonToolMetadata(files, runtime, id, version, definition),
      /<packageType\s+name="DotnetToolRidPackage"/
    );
    assert.deepEqual(files['.mcp/server.json'], entries['.mcp/server.json']);
    checkNotices(files);
    for (const name of required) assert.ok(files[prefix + name]?.length, prefix + name);
    assert.match(
      files[prefix + 'DotnetToolSettings.xml'].toString('utf8'),
      /<Command Name="sharpdeps" EntryPoint="SharpDeps\.Cli\.dll" Runner="dotnet"\s*\/>/
    );
    if (rid === 'any') {
      for (const [name, expected] of sqliteHashes)
        assert.equal(hash(files[prefix + name]), expected, `Wrong SQLite binary for ${name}`);
    } else {
      sqliteHashes.set(`runtimes/${rid}/native/${sqlite[0]}`, hash(files[prefix + sqlite[0]]));
    }
    const native = files[prefix + shim];
    assert.deepEqual(
      Object.keys(files).filter((name) => name.includes('/shims/')),
      native ? [prefix + shim] : []
    );
    assert.equal(Boolean(files[prefix + host]), Boolean(native), `${rid} host library`);
    if (native) {
      assert.ok(nativeRuntimes.includes(rid), `Unexpected native launcher for ${rid}`);
      assert.ok(files['licenses/dotnet/LICENSE.TXT']?.length);
      assert.ok(files['licenses/dotnet/THIRD-PARTY-NOTICES.TXT']?.length);
      assert.equal(native.readUInt16LE(), win ? 0x5a4d : 0x457f);
    }
    packages.push({
      rid,
      ...artifacts[i + 1],
      syntamark: checkSyntamarkPayload(files, prefix),
      launcher: native && hash(native)
    });
  }
  return {
    ...artifacts[0],
    version,
    distributionBytes: bytes,
    packages,
    syntamark: packages[0].syntamark
  };
}

async function withTool(file, version, verify) {
  const scratch = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), 'sharpdeps-tool-')));
  const run = (argv) =>
    execFileSync('dotnet', argv, { cwd: root, timeout: 240000, windowsHide: true });
  try {
    const feed = path.join(scratch, 'feed');
    fs.mkdirSync(feed);
    const definition = checkDefinitions();
    version = assertToolVersion(version, definition);
    if (file) {
      for (const part of toolsInFeed(file, version, definition))
        fs.copyFileSync(part, path.join(feed, path.basename(part)));
    } else
      run([
        'pack',
        'analyzer/src/SharpDeps.Cli',
        '-c',
        'Release',
        '-p:RestoreLockedMode=true',
        `-p:Version=${version}`,
        '-o',
        feed
      ]);
    const packages = fs.readdirSync(feed).filter((name) => name.endsWith('.nupkg'));
    assert.equal(packages.length, runtimes.length + 1);
    const identity = await checkCli(
      path.join(feed, `${definition.cliPackageId}.${version}.nupkg`),
      version,
      definition
    );
    const tool = path.join(scratch, 'tool');
    run([
      'tool',
      'install',
      'SharpDeps',
      '--tool-path',
      tool,
      '--version',
      identity.version,
      '--source',
      feed,
      '--no-cache'
    ]);
    const executable = path.join(
      tool,
      process.platform === 'win32' ? 'sharpdeps.exe' : 'sharpdeps'
    );
    if (process.platform === 'win32') {
      const bytes = fs.readFileSync(executable);
      assert.equal(bytes.readUInt16LE(), 0x5a4d);
      assert.equal(bytes.readUInt32LE(bytes.readUInt32LE(0x3c)), 0x4550);
      assert.ok(!fs.existsSync(path.join(tool, 'sharpdeps.cmd')));
    }
    const files = fs
      .readdirSync(tool, { recursive: true })
      .map((name) => path.join(tool, name))
      .filter((name) => fs.statSync(name).isFile());
    assert.ok(
      files.some(
        (name) => name.endsWith('.nupkg') && hash(fs.readFileSync(name)) === identity.sha256
      ),
      'Wrong package installed'
    );
    const platform =
      process.platform === 'win32'
        ? 'win'
        : process.platform === 'linux' && !process.report.getReport().header.glibcVersionRuntime
          ? 'linux-musl'
          : process.platform;
    const runtime =
      identity.packages.find((pack) => pack.rid === `${platform}-${process.arch}`) ??
      identity.packages.find((pack) => pack.rid === 'any');
    assert.ok(
      files.some(
        (name) => name.endsWith('.nupkg') && hash(fs.readFileSync(name)) === runtime.sha256
      ),
      'Wrong runtime package installed'
    );
    if (runtime.launcher) assert.equal(hash(fs.readFileSync(executable)), runtime.launcher);
    const installedBytes = files.reduce((total, name) => total + fs.statSync(name).size, 0);
    assert.ok(installedBytes <= 40_000_000, `SharpDeps installed payload: ${installedBytes} bytes`);
    const portable = path.join(feed, identity.packages.find((pkg) => pkg.rid === 'any').file);
    return { ...identity, installedBytes, ...(await verify(executable, scratch, portable)) };
  } finally {
    assert.equal(path.dirname(scratch), fs.realpathSync(os.tmpdir()));
    fs.rmSync(scratch, { recursive: true, force: true });
  }
}

async function checkToolLaunch(file, stage) {
  return withTool(file, undefined, async (executable, _, portable) => {
    const stdout = execFileSync(executable, ['help', '--json'], {
      encoding: 'utf8',
      windowsHide: true,
      timeout: 15000
    });
    assert.match(JSON.parse(stdout).usage, /sharpdeps mcp/);
    await stage?.(portable);
    return { launch: 'ok' };
  });
}

async function payloadHashes(file, prefix) {
  const entries = await readArchive(
    file,
    (name) => name.startsWith(prefix) && !name.endsWith('/'),
    true
  );
  return Object.fromEntries(
    Object.entries(entries).map(([name, digest]) => [name.slice(prefix.length), digest])
  );
}

async function main() {
  const options = {};
  const names = [
    '--tag',
    '--vsix',
    '--cli-package',
    '--cli-version',
    '--sealed-package',
    '--published-package'
  ];
  for (let i = 2; i < process.argv.length; i += 2) {
    const name = process.argv[i];
    assert.ok(
      names.includes(name) && process.argv[i + 1] && !Object.hasOwn(options, name),
      `Invalid option ${name}`
    );
    options[name] = process.argv[i + 1];
  }
  assert.ok(!options['--cli-version'] || options['--cli-package']);
  const definition = checkDefinitions(options['--tag']);
  assert.equal(Boolean(options['--sealed-package']), Boolean(options['--published-package']));
  const { manifest, ...report } = definition;
  void manifest;
  if (options['--vsix']) report.vsix = await checkVsix(options['--vsix'], definition);
  if (options['--cli-package']) {
    report.cli = await checkCli(options['--cli-package'], options['--cli-version'], definition);
    if (options['--tag']) {
      for (const pkg of report.cli.packages) {
        if (nativeRuntimes.includes(pkg.rid))
          assert.ok(pkg.launcher, `Missing native launcher for ${pkg.rid}`);
      }
    }
  }
  if (report.vsix && report.cli) {
    const portable = report.cli.packages.find((pkg) => pkg.rid === 'any');
    const file = path.join(path.dirname(options['--cli-package']), portable.file);
    const payload = await payloadHashes(file, `tools/${analyzerTargetFramework()}/any/`);
    assert.deepEqual(
      await payloadHashes(options['--vsix'], 'extension/analyzer/bin/cli/'),
      payload
    );
    report.vsix.matchingCliFiles = Object.keys(payload).length;
  }
  if (process.argv.length === 2) report.cli = await checkToolLaunch();
  if (options['--sealed-package']) {
    await checkPublishedTool(options['--sealed-package'], options['--published-package']);
    report.publishedToolMatches = true;
  }
  console.log(JSON.stringify(report, null, 2));
}

module.exports = {
  pin,
  hash,
  exactVersion,
  assemblyPath,
  syntamark,
  checkSyntamarkLock,
  checkSyntamarkPayload,
  readArchive,
  analyzerTargetFramework,
  checkDefinitions,
  checkVsix,
  checkCli,
  withTool,
  checkToolLaunch,
  checkPublishedTool
};
if (require.main === module)
  main().catch((error) => {
    console.error(error.message);
    process.exitCode = 1;
  });
