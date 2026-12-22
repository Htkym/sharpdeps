const fs = require('node:fs');
const path = require('node:path');
const { analyzerTargetFramework, readArchive, checkToolLaunch } = require('./check-release');
const output = path.resolve(__dirname, '..', 'analyzer', 'bin', 'cli');

async function stage(any) {
  const prefix = 'tools/' + analyzerTargetFramework() + '/any/';
  const entries = await readArchive(any, (name) => name.startsWith(prefix) && !name.endsWith('/'));
  fs.rmSync(output, { recursive: true, force: true });
  for (const [name, bytes] of Object.entries(entries)) {
    const destination = path.resolve(output, name.slice(prefix.length));
    if (!destination.startsWith(output + path.sep)) throw new Error('Invalid CLI payload path');
    fs.mkdirSync(path.dirname(destination), { recursive: true });
    fs.writeFileSync(destination, bytes, { flag: 'wx' });
  }
}

checkToolLaunch(process.env.SHARPDEPS_CLI_PACKAGE, stage).catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
