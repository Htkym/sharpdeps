// Candidate identity checks are local reads. --tag additionally gates stable publication.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const root = path.resolve(__dirname, '..');
const stable = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const toolRuntimeIdentifiers = ['win-x64', 'any'];
const expectedToolRids = toolRuntimeIdentifiers.join(';');
const mcpExtraManagedFiles = [
  'SharpDeps.Cli.dll',
  'SharpDeps.Cli.runtimeconfig.json',
  'SharpDeps.Cli.deps.json',
  'ModelContextProtocol.Core.dll'
];
const hash = (bytes) => crypto.createHash('sha256').update(bytes).digest('hex');
const read = (name) => fs.readFileSync(path.join(root, name), 'utf8');
const escapeRegExp = (text) => text.replaceAll(/[.*+?^${}()|[\]\\]/g, '\\$&');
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

function checkDefinitions(tag) {
  const manifest = JSON.parse(read('package.json'));
  const lock = JSON.parse(read('package-lock.json'));
  const cli = read('analyzer/src/SharpDeps.Cli/SharpDeps.Cli.csproj');
  const mcp = read('analyzer/src/SharpDeps.Mcp/SharpDeps.Mcp.csproj');
  const cliNative = read('analyzer/src/SharpDeps.Cli.Native/SharpDeps.Cli.Native.csproj');
  const mcpNative = read('analyzer/src/SharpDeps.Mcp.Native/SharpDeps.Mcp.Native.csproj');
  const nativeTargets = read('analyzer/NativeTool.targets');
  assert.match(manifest.version, stable, 'VSIX version must be a stable-shaped candidate base');
  assert.equal(lock.version, manifest.version, 'Lock version');
  assert.equal(lock.packages[''].version, manifest.version, 'Lock root version');
  assert.equal(xmlValue(cli, 'PackageId'), 'SharpDeps.Cli');
  assert.equal(xmlValue(cli, 'Version'), manifest.version, 'CLI/VSIX candidate base');
  assert.equal(xmlValue(cli, 'ToolCommandName'), 'sharpdeps');
  assert.equal(xmlValue(cli, 'ToolPackageRuntimeIdentifiers'), expectedToolRids, 'CLI tool RIDs');
  assert.equal(xmlValue(mcp, 'PackageId'), 'SharpDeps.Mcp');
  assert.equal(xmlValue(mcp, 'Version'), manifest.version, 'MCP/CLI candidate base');
  assert.equal(xmlValue(mcp, 'ToolCommandName'), 'sharpdeps-mcp');
  assert.equal(xmlValue(mcp, 'ToolPackageRuntimeIdentifiers'), expectedToolRids, 'MCP tool RIDs');
  assert.equal(xmlValue(cliNative, 'ToolPackageId'), 'SharpDeps.Cli');
  assert.equal(xmlValue(cliNative, 'Version'), manifest.version, 'Native CLI candidate base');
  assert.equal(xmlValue(cliNative, 'ToolCommandName'), 'sharpdeps');
  assert.equal(xmlValue(cliNative, 'AssemblyName'), 'sharpdeps');
  assert.equal(xmlValue(mcpNative, 'ToolPackageId'), 'SharpDeps.Mcp');
  assert.equal(xmlValue(mcpNative, 'Version'), manifest.version, 'Native MCP candidate base');
  assert.equal(xmlValue(mcpNative, 'ToolCommandName'), 'sharpdeps-mcp');
  assert.equal(xmlValue(mcpNative, 'AssemblyName'), 'sharpdeps-mcp');
  assert.equal(
    xmlValue(nativeTargets, 'ToolPackageRuntimeIdentifiers'),
    expectedToolRids,
    'Native tool RIDs'
  );
  const pin = JSON.parse(read('docs/contracts/markdown-runtime-pin.json'));
  const markdown = read(
    'analyzer/src/SharpDeps.Analysis.Markdown/SharpDeps.Analysis.Markdown.csproj'
  );
  assert.ok(markdown.includes(`Include="Syntamark" VersionOverride="[${pin.componentVersion}]"`));
  for (const [kind, id] of [
    ['runtime', 'Syntamark'],
    ['source', 'Syntamark.Source']
  ]) {
    const artifact = pin.artifacts[kind];
    assert.equal(artifact.packageId, id);
    assert.equal(artifact.componentVersion, pin.componentVersion, 'Selected pair versions');
    assert.equal(artifact.fileName, `${id}.${pin.componentVersion}.nupkg`);
    const bytes = fs.readFileSync(path.join(root, 'eng/markdown/feed', artifact.fileName));
    assert.equal(bytes.length, artifact.byteLength, `${kind} bytes`);
    assert.equal(hash(bytes), artifact.sha256, `${kind} SHA256`);
  }
  if (tag !== undefined) {
    assert.equal(tag, `v${manifest.version}`, 'Tag must match the candidate base');
    assert.match(
      pin.componentVersion,
      stable,
      'Stable publication requires a stable Syntamark runtime/source pair'
    );
  }
  return {
    version: manifest.version,
    extensionId: `${manifest.publisher}.${manifest.name}`,
    releaseTag: `v${manifest.version}`,
    vsixFileName: `${manifest.name}-${manifest.version}.vsix`,
    cliPackageId: 'SharpDeps.Cli',
    mcpPackageId: 'SharpDeps.Mcp',
    toolRuntimeIdentifiers,
    pairVersion: pin.componentVersion,
    stablePublicationAllowed: stable.test(pin.componentVersion),
    manifest,
    pin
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

function checkSyntamarkPayload(entries, managedPrefix, packageId, definition, framework) {
  const deps = JSON.parse(entries[managedPrefix + `${packageId}.deps.json`].toString('utf8'));
  assert.ok(
    deps.libraries[`Syntamark/${definition.pairVersion}`],
    `${packageId} selected runtime dependency`
  );
  const assemblySha256 = definition.pin.artifacts.runtime.assemblySha256;
  assert.equal(
    hash(entries[managedPrefix + 'Syntamark.dll']),
    typeof assemblySha256 === 'string' ? assemblySha256 : assemblySha256[framework],
    `${packageId} fixed runtime bytes`
  );
}

async function checkVsix(file, definition = checkDefinitions()) {
  const entries = await readArchive(file, (name) =>
    ['extension/package.json', 'extension.vsixmanifest'].includes(name)
  );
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
  return { ...artifactIdentity(file), version: manifest.version };
}

async function checkToolPointer(file, version, definition, packageId, command) {
  version = assertToolVersion(version, definition);
  const settingsPath = 'tools/any/any/DotnetToolSettings.xml';
  const entries = await readArchive(
    file,
    (name) =>
      name === 'icon.png' ||
      name === 'README.md' ||
      name === '.mcp/server.json' ||
      name === settingsPath ||
      /^[^/]+\.nuspec$/.test(name)
  );
  const spec = checkCommonToolMetadata(entries, file, packageId, version, definition);
  assert.match(spec, /<packageType\s+name="DotnetTool"/);
  if (packageId === definition.mcpPackageId) {
    assert.match(spec, /<packageType\s+name="McpServer"/);
    assert.ok(entries['.mcp/server.json'], 'Missing NuGet MCP server manifest');
    const server = JSON.parse(entries['.mcp/server.json'].toString('utf8'));
    assert.equal(server.version, version, 'MCP server version');
    const nuget = server.packages.find(
      (item) => item.registryType === 'nuget' && item.identifier === packageId
    );
    assert.equal(nuget?.version, version, 'MCP package reference');
  } else {
    assert.equal(entries['.mcp/server.json'], undefined, 'CLI package must not carry MCP manifest');
  }
  assert.ok(entries[settingsPath], `${packageId} ${settingsPath}`);
  const settings = entries[settingsPath].toString('utf8');
  assert.match(settings, new RegExp(`<Command\\s+Name="${escapeRegExp(command)}"\\s*\\/>`));
  for (const rid of toolRuntimeIdentifiers) {
    assert.match(
      settings,
      new RegExp(
        `<RuntimeIdentifierPackage\\s+RuntimeIdentifier="${escapeRegExp(rid)}"\\s+Id="${escapeRegExp(`${packageId}.${rid}`)}"\\s*\\/>`
      )
    );
  }
  return { ...artifactIdentity(file), version };
}

async function checkToolAny(file, version, definition, packageId, command, extraRequired) {
  version = assertToolVersion(version, definition);
  const ridPackageId = `${packageId}.any`;
  const framework = analyzerTargetFramework();
  const prefix = `tools/${framework}/any/`;
  const required = [
    'DotnetToolSettings.xml',
    `${packageId}.dll`,
    `${packageId}.runtimeconfig.json`,
    `${packageId}.deps.json`,
    'Syntamark.dll',
    ...extraRequired
  ];
  const entries = await readArchive(
    file,
    (name) =>
      name === 'icon.png' ||
      name === 'README.md' ||
      name === '.mcp/server.json' ||
      /^[^/]+\.nuspec$/.test(name) ||
      required.some((item) => name === prefix + item)
  );
  const spec = checkCommonToolMetadata(entries, file, ridPackageId, version, definition);
  assert.match(spec, /<packageType\s+name="DotnetToolRidPackage"/);
  assert.equal(entries['.mcp/server.json'], undefined, `${ridPackageId} must not carry manifest`);
  for (const name of required) assert.ok(entries[prefix + name], `${ridPackageId} ${name}`);
  assert.match(
    entries[prefix + 'DotnetToolSettings.xml'].toString('utf8'),
    new RegExp(
      `<Command Name="${escapeRegExp(command)}" EntryPoint="${escapeRegExp(`${packageId}.dll`)}" Runner="dotnet"\\s*\\/>`
    )
  );
  checkSyntamarkPayload(entries, prefix, packageId, definition, framework);
  return { ...artifactIdentity(file), version };
}

async function checkToolNative(file, version, definition, packageId, command, extraRequired) {
  version = assertToolVersion(version, definition);
  const ridPackageId = `${packageId}.win-x64`;
  const framework = analyzerTargetFramework();
  const prefix = 'tools/any/win-x64/';
  const managedPrefix = `${prefix}managed/`;
  const rootRequired = ['DotnetToolSettings.xml', `${command}.exe`, 'e_sqlite3.dll'];
  const managedRequired = [
    `${packageId}.dll`,
    `${packageId}.runtimeconfig.json`,
    `${packageId}.deps.json`,
    'Syntamark.dll',
    'e_sqlite3.dll',
    ...extraRequired
  ];
  const wantedPaths = new Set([
    ...rootRequired.map((item) => prefix + item),
    ...managedRequired.map((item) => managedPrefix + item)
  ]);
  const entries = await readArchive(
    file,
    (name) =>
      name === 'icon.png' ||
      name === 'README.md' ||
      name === '.mcp/server.json' ||
      /^[^/]+\.nuspec$/.test(name) ||
      wantedPaths.has(name)
  );
  const spec = checkCommonToolMetadata(entries, file, ridPackageId, version, definition);
  assert.match(spec, /<packageType\s+name="DotnetToolRidPackage"/);
  assert.equal(entries['.mcp/server.json'], undefined, `${ridPackageId} must not carry manifest`);
  for (const fullPath of wantedPaths) {
    assert.ok(entries[fullPath]?.length, `${ridPackageId} ${fullPath}`);
  }
  assert.match(
    entries[prefix + 'DotnetToolSettings.xml'].toString('utf8'),
    new RegExp(
      `<Command Name="${escapeRegExp(command)}" EntryPoint="${escapeRegExp(`${command}.exe`)}" Runner="executable"\\s*\\/>`
    )
  );
  checkSyntamarkPayload(entries, managedPrefix, packageId, definition, framework);
  return { ...artifactIdentity(file), version };
}

async function checkCli(file, version, definition = checkDefinitions()) {
  return checkToolPointer(file, version, definition, definition.cliPackageId, 'sharpdeps');
}

async function checkCliAny(file, version, definition = checkDefinitions()) {
  return checkToolAny(file, version, definition, definition.cliPackageId, 'sharpdeps', []);
}

async function checkCliNative(file, version, definition = checkDefinitions()) {
  return checkToolNative(file, version, definition, definition.cliPackageId, 'sharpdeps', []);
}

async function checkMcp(file, version, definition = checkDefinitions()) {
  return checkToolPointer(file, version, definition, definition.mcpPackageId, 'sharpdeps-mcp');
}

async function checkMcpAny(file, version, definition = checkDefinitions()) {
  return checkToolAny(
    file,
    version,
    definition,
    definition.mcpPackageId,
    'sharpdeps-mcp',
    mcpExtraManagedFiles
  );
}

async function checkMcpNative(file, version, definition = checkDefinitions()) {
  return checkToolNative(
    file,
    version,
    definition,
    definition.mcpPackageId,
    'sharpdeps-mcp',
    mcpExtraManagedFiles
  );
}

async function main() {
  const options = {};
  const names = [
    '--tag',
    '--vsix',
    '--cli-package',
    '--cli-any-package',
    '--cli-native-package',
    '--cli-version',
    '--mcp-package',
    '--mcp-any-package',
    '--mcp-native-package',
    '--mcp-version',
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
  assert.ok(
    !options['--cli-version'] ||
      options['--cli-package'] ||
      options['--cli-any-package'] ||
      options['--cli-native-package'],
    '--cli-version requires a CLI package option'
  );
  assert.ok(
    !options['--mcp-version'] ||
      options['--mcp-package'] ||
      options['--mcp-any-package'] ||
      options['--mcp-native-package'],
    '--mcp-version requires an MCP package option'
  );
  const definition = checkDefinitions(options['--tag']);
  assert.equal(Boolean(options['--sealed-package']), Boolean(options['--published-package']));
  const { manifest, pin, ...report } = definition;
  void manifest;
  void pin;
  if (options['--vsix']) report.vsix = await checkVsix(options['--vsix'], definition);
  if (options['--cli-package'])
    report.cli = await checkCli(options['--cli-package'], options['--cli-version'], definition);
  if (options['--cli-any-package'])
    report.cliAny = await checkCliAny(
      options['--cli-any-package'],
      options['--cli-version'],
      definition
    );
  if (options['--cli-native-package'])
    report.cliNative = await checkCliNative(
      options['--cli-native-package'],
      options['--cli-version'],
      definition
    );
  if (options['--mcp-package'])
    report.mcp = await checkMcp(options['--mcp-package'], options['--mcp-version'], definition);
  if (options['--mcp-any-package'])
    report.mcpAny = await checkMcpAny(
      options['--mcp-any-package'],
      options['--mcp-version'],
      definition
    );
  if (options['--mcp-native-package'])
    report.mcpNative = await checkMcpNative(
      options['--mcp-native-package'],
      options['--mcp-version'],
      definition
    );
  if (options['--sealed-package']) {
    await checkPublishedTool(options['--sealed-package'], options['--published-package']);
    report.publishedToolMatches = true;
  }
  console.log(JSON.stringify(report, null, 2));
}

module.exports = {
  analyzerTargetFramework,
  checkDefinitions,
  checkVsix,
  checkCli,
  checkCliAny,
  checkCliNative,
  checkMcp,
  checkMcpAny,
  checkMcpNative,
  checkPublishedTool
};
if (require.main === module)
  main().catch((error) => {
    console.error(error.message);
    process.exitCode = 1;
  });
