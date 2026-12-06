const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { setTimeout: delay } = require('node:timers/promises');

function filesIn(directory) {
  return fs.existsSync(directory) ? fs.readdirSync(directory, { recursive: true }) : [];
}

exports.run = async function () {
  const vscode = require('vscode');
  const { chromium, expect } = require('@playwright/test');
  const scenario = process.env.SHARPDEPTS_MATRIX_VSCODE_CASE;
  const profile = process.env.SHARPDEPTS_E2E_PROFILE;
  const root = vscode.workspace.workspaceFolders[0].uri;
  const extension = vscode.extensions.getExtension('htkym.sharpdeps');
  const results = [];
  const record = (name, detail) => results.push({ name, ok: true, detail });
  const list = (program, option) => execFileSync(program, [option], { encoding: 'utf8' }).trim();
  let browser;
  try {
    assert(extension);
    assert.equal(extension.packageJSON.version, '0.6.0');
    assert.equal(path.dirname(extension.extensionPath), path.join(profile, 'extensions'));
    assert.equal(vscode.version, '1.149.0');
    await extension.activate();
    record('installed extension', extension.extensionPath);
    const api = extension.exports;
    const config = vscode.workspace.getConfiguration('sharpdeps');
    const set = (key, value) => config.update(key, value, vscode.ConfigurationTarget.Global);
    const target = vscode.Uri.joinPath(root, 'Fixture.csproj');
    if (scenario === 'quick') {
      const installer = vscode.extensions.getExtension('ms-dotnettools.vscode-dotnet-runtime');
      assert.equal(installer?.packageJSON.version, '3.2.0');
      let windowsWorkaround;
      if (process.platform === 'win32') {
        const system32 = path.join(process.env.SystemRoot, 'System32');
        const pathFirst = process.env.PATH.split(path.delimiter)[0];
        const tar = list('where.exe', 'tar.exe').split(/\r?\n/);
        assert.equal(pathFirst.toLowerCase(), system32.toLowerCase());
        assert.equal(tar[0].toLowerCase(), path.join(system32, 'tar.exe').toLowerCase());
        windowsWorkaround = { pathFirst, tar };
      }
      const before = list('dotnet', '--list-runtimes');
      assert.match(before, /Microsoft\.NETCore\.App 10\./);
      assert.doesNotMatch(before, /Microsoft\.NETCore\.App 11\./);
      const storage = path.join(
        profile,
        'User',
        'globalStorage',
        'ms-dotnettools.vscode-dotnet-runtime'
      );
      const hostName = process.platform === 'win32' ? 'dotnet.exe' : 'dotnet';
      const hosts = () => filesIn(storage).filter((entry) => path.basename(entry) === hostName);
      assert.deepEqual(hosts(), []);
      await set('analysisMode', 'quick');
      const deadline = new AbortController();
      try {
        await Promise.race([
          vscode.commands.executeCommand('sharpdeps.showDependencyMap', target),
          delay(180000, undefined, { signal: deadline.signal }).then(() => {
            assert.fail(
              `Quick did not finish after 180 seconds.\n${api.getOutputTail().join('\n')}`
            );
          })
        ]);
      } finally {
        deadline.abort();
      }
      const report = api.getCurrentReport();
      assert.equal(report?.mode, 'quick', api.getOutputTail().join('\n'));
      assert(report.types.some((row) => row.name === 'MatrixTen'));
      const acquired = hosts().map((entry) => path.join(storage, entry));
      assert(acquired.length > 0, 'No private runtime was installed in the fresh VS Code profile.');
      const runtimes = acquired.map((host) => ({ host, runtimes: list(host, '--list-runtimes') }));
      assert(runtimes.some((entry) => /Microsoft\.NETCore\.App 11\.0\.0\b/.test(entry.runtimes)));
      record('Quick automatically acquired Runtime 11', {
        installer: installer.packageJSON.version,
        windowsWorkaround,
        before,
        runtimes,
        report
      });
    } else if (scenario === 'semantic') {
      await set('analysisMode', 'semantic');
      await set('dotnetPath', process.env.SHARPDEPTS_MATRIX_SDK_HOST);
      await vscode.commands.executeCommand('sharpdeps.showDependencyMap', target);
      const report = api.getCurrentReport();
      assert.equal(report?.mode, 'semantic', api.getOutputTail().join('\n'));
      assert(report.types.some((row) => row.name === 'MatrixTen'));
      const runs = path.join(profile, 'User', 'globalStorage', 'htkym.sharpdeps', 'runs');
      const probes = filesIn(runs)
        .filter((entry) => path.basename(entry) === 'report.json')
        .map((entry) => JSON.parse(fs.readFileSync(path.join(runs, entry), 'utf8')));
      assert.equal(probes.length, 1);
      const probe = probes[0];
      assert.equal(probe.environment.sdkVersion, '11.0.100');
      assert.equal(path.basename(probe.environment.msBuildPath), '11.0.100');
      assert(probe.environment.msBuildVersion);
      assert(
        probe.variants.some(
          (row) => row.loadState === 'loaded' && row.targetFramework === 'net10.0'
        )
      );
      record('Semantic selected the target SDK', probe);
    } else if (scenario === 'query') {
      const runtime = process.env.SHARPDEPTS_MATRIX_RUNTIME;
      assert.equal(list(runtime, '--list-sdks'), '');
      await set('dotnetPath', runtime);
      await set('resultProvider', 'savedIndex');
      await vscode.commands.executeCommand('sharpdeps.showDependencyMap', root);
      const output = api.getOutputTail().join('\n');
      assert.match(output, /Read-only saved index:/);
      browser = await chromium.connectOverCDP(
        `http://127.0.0.1:${process.env.SHARPDEPTS_E2E_DEBUG_PORT}`
      );
      let observation;
      await expect
        .poll(
          async () => {
            for (const context of browser.contexts()) {
              for (const page of context.pages()) {
                for (const frame of page.frames()) {
                  const state = await frame
                    .evaluate(() => window.sharpdepsApp?.getState())
                    .catch(() => undefined);
                  if (state?.queryMetadata && state?.projection?.nodes.length) {
                    observation = state;
                    return state.queryMetadata.generation;
                  }
                }
              }
            }
            return -1;
          },
          { timeout: 30000 }
        )
        .toBe(Number(process.env.SHARPDEPTS_MATRIX_GENERATION));
      record('Query read the saved generation without an SDK', { output, observation });
    } else {
      assert.fail(`Unknown VS Code matrix scenario: ${scenario}`);
    }
  } catch (error) {
    results.push({ name: scenario, ok: false, detail: String(error.stack ?? error) });
    console.error(error);
  } finally {
    await browser?.close();
    fs.writeFileSync(
      process.env.SHARPDEPTS_E2E_REPORT,
      JSON.stringify(
        {
          checkedAt: new Date().toISOString(),
          vscode: vscode.version,
          results
        },
        null,
        2
      )
    );
  }
};
