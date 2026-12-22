const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const {
  analyzerTargetFramework,
  readArchive,
  checkCli,
  checkDefinitions
} = require('./check-release');
const root = path.resolve(__dirname, '..');
const bin = path.join(root, 'analyzer', 'bin');
const output = path.join(bin, 'cli');

async function main() {
  const definition = checkDefinitions();
  const prefix = 'tools/' + analyzerTargetFramework() + '/any/';
  execFileSync(
    'dotnet',
    ['pack', 'analyzer/src/SharpDeps.Cli', '-c', 'Release', '-p:RestoreLockedMode=true', '-o', bin],
    {
      cwd: root,
      stdio: 'inherit',
      windowsHide: true
    }
  );
  const file = path.join(bin, 'SharpDeps.' + definition.version + '.nupkg');
  await checkCli(file, definition.version, definition);
  const any = path.join(bin, 'SharpDeps.any.' + definition.version + '.nupkg');
  const entries = await readArchive(any, (name) => name.startsWith(prefix) && !name.endsWith('/'));
  fs.rmSync(output, { recursive: true, force: true });
  for (const [name, bytes] of Object.entries(entries)) {
    const destination = path.resolve(output, name.slice(prefix.length));
    if (!destination.startsWith(output + path.sep)) throw new Error('Invalid CLI payload path');
    fs.mkdirSync(path.dirname(destination), { recursive: true });
    fs.writeFileSync(destination, bytes, { flag: 'wx' });
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
