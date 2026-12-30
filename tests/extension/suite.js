const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { execFile } = require('node:child_process');
const { promisify } = require('node:util');

const execute = promisify(execFile);

exports.run = async function () {
  const vscode = require('vscode');
  const { chromium, expect } = require('@playwright/test');
  const repo = process.env.SHARPDEPTS_REPO;
  const root = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  const results = [];
  let browser;
  let extension;
  let frame;
  const record = (name, detail) => results.push({ name, ok: true, detail });
  try {
    const installed = process.env.SHARPDEPTS_E2E_MODE === 'vsix';
    const scenario = process.env.SHARPDEPTS_E2E_SCENARIO;
    assert(root);
    const profile = process.env.SHARPDEPTS_E2E_PROFILE;
    const relative = path.relative(
      profile ? path.resolve(repo, profile) : path.join(repo, '.local'),
      root
    );
    assert(
      relative &&
        relative !== '..' &&
        !relative.startsWith('..' + path.sep) &&
        !path.isAbsolute(relative)
    );
    assert.deepEqual(fs.readdirSync(root), []);
    extension = vscode.extensions.getExtension('htkym.sharpdeps');
    assert(extension);
    if (installed)
      assert(
        extension.extensionPath.includes(path.sep + 'extensions' + path.sep + 'htkym.sharpdeps-')
      );
    else assert.equal(path.relative(repo, extension.extensionPath), '');
    const bundled = path.join(
      extension.extensionPath,
      'analyzer',
      'bin',
      'cli',
      'SharpDeps.Cli.dll'
    );
    const cli = scenario === 'saved-source' ? process.env.SHARPDEPTS_E2E_CLI : bundled;
    assert(fs.existsSync(bundled));
    assert(cli && path.isAbsolute(cli) && fs.existsSync(cli));
    const dotnet = process.env.SHARPDEPTS_E2E_DOTNET;
    assert(dotnet && path.isAbsolute(dotnet) && fs.existsSync(dotnet));
    const invoke = async (args) => {
      const { stdout } = await execute(dotnet, args, {
        cwd: root,
        encoding: 'utf8',
        timeout: 120000,
        windowsHide: true
      });
      return stdout;
    };
    fs.writeFileSync(
      path.join(root, 'NuGet.Config'),
      '<configuration><packageSources><clear/></packageSources></configuration>'
    );
    fs.writeFileSync(
      path.join(root, 'Input.csproj'),
      '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
    );
    fs.writeFileSync(
      path.join(root, 'global.json'),
      JSON.stringify({ sdk: { version: '11.0.100', rollForward: 'latestFeature' } })
    );
    const formats = [
      ['Utf8', (text) => Buffer.from(text)],
      ['Utf8Bom', (text) => Buffer.from('\ufeff' + text)],
      ['Utf16Le', (text) => Buffer.from('\ufeff' + text, 'utf16le')],
      ['Utf16Be', (text) => Buffer.from('\ufeff' + text, 'utf16le').swap16()]
    ];
    if (scenario !== 'saved-source') formats.splice(1);
    for (const [name, encode] of formats) {
      const text = `// 日本語 🐈\r\npublic sealed class ${name} { public string Value => "猫"; }\r\n`;
      fs.writeFileSync(path.join(root, name + '.cs'), encode(text));
    }
    fs.writeFileSync(
      path.join(root, 'Relay.cs'),
      'namespace Control; public sealed class Relay {public Utf8 Create()=>new Utf8();}'
    );
    const config = vscode.workspace.getConfiguration('sharpdeps');
    await config.update('dotnetPath', dotnet, vscode.ConfigurationTarget.Global);
    const api = await extension.activate();
    record(
      installed ? 'loads the installed VSIX' : 'loads the development extension',
      extension.extensionPath
    );
    const registered = await vscode.commands.getCommands();
    for (const { command } of extension.packageJSON.contributes.commands)
      assert(registered.includes(command));
    if (scenario === 'trust') {
      assert(!vscode.workspace.isTrusted);
      await vscode.commands.executeCommand('sharpdeps.updateSavedIndex');
      await vscode.commands.executeCommand('sharpdeps.showEvidence');
      await vscode.commands.executeCommand('sharpdeps.compareSnapshots');
      assert.equal(api.getCurrentSnapshot(), undefined);
      assert(!fs.existsSync(path.join(root, '.sharpdeps')));
      assert(!fs.existsSync(path.join(root, 'obj')));
      record('untrusted workspace blocks project evaluation and index creation');
      return;
    }
    assert(vscode.workspace.isTrusted);
    if (installed)
      fs.writeFileSync(
        path.join(root, 'Expressions.cs'),
        'using System.Text.RegularExpressions; public static partial class Expressions { [GeneratedRegex("x")] public static partial Regex Pattern(); }'
      );
    await invoke(['restore', 'Input.csproj', '--verbosity', 'quiet']);
    const sync = async () =>
      JSON.parse(
        await invoke([
          cli,
          'sync',
          '--root',
          root,
          '--target',
          'Input.csproj',
          '--trusted',
          '--quiet',
          '--json'
        ])
      );
    const first = await sync();
    if (installed)
      await vscode.commands.executeCommand('sharpdeps.showDependencyMap', vscode.Uri.file(root));
    else {
      const editor = await vscode.window.showTextDocument(
        vscode.Uri.file(path.join(root, 'Relay.cs'))
      );
      const position = editor.document.positionAt(editor.document.getText().indexOf('Create'));
      editor.selection = new vscode.Selection(position, position);
      await vscode.commands.executeCommand('sharpdeps.showTypeDependencies');
    }
    assert(api.getCurrentSnapshot(), 'Opening a committed generation failed');
    browser = await chromium.connectOverCDP(
      `http://127.0.0.1:${process.env.SHARPDEPTS_E2E_DEBUG_PORT}`
    );
    const mapFrame = async () => {
      await expect
        .poll(
          async () => {
            for (const context of browser.contexts())
              for (const page of context.pages())
                for (const candidate of page.frames())
                  if (
                    await candidate
                      .locator('#app.sd-shell')
                      .count()
                      .catch(() => 0)
                  ) {
                    frame = candidate;
                    return true;
                  }
            return false;
          },
          { timeout: 30000 }
        )
        .toBe(true);
      return frame;
    };
    await mapFrame();
    const snapshot = api.getCurrentSnapshot();
    assert.equal(snapshot.generation, first.epoch);
    const map = JSON.parse(await invoke([cli, 'relations', '--map', '--root', root, '--json']));
    assert.equal(snapshot.workspaceId, map.workspaceId);
    assert.equal(snapshot.snapshotId, map.snapshotId);
    record('opens the CLI generation without re-indexing', first.epoch);
    await expect
      .poll(
        async () =>
          (await frame.evaluate(() => window.sharpdepsApp.getState())).projection?.nodes.length ??
          0,
        { timeout: 30000 }
      )
      .toBeGreaterThan(0);
    const initialState = await frame.evaluate(() => window.sharpdepsApp.getState());
    assert.equal(initialState.granularity, installed ? 'project' : 'type');
    const state = () => frame.evaluate(() => window.sharpdepsApp.getState());
    if (!installed) {
      await expect.poll(async () => (await state()).scope.kind).toBe('dependencies');
      await expect
        .poll(async () => (await state()).projection?.nodes.some((n) => n.name === 'Utf8'))
        .toBe(true);
      record('opens dependencies directly from an indexed C# cursor');
      const initialScope = (await state()).scope;
      const editor = await vscode.window.showTextDocument(
        vscode.Uri.file(path.join(root, 'Relay.cs'))
      );
      const original = editor.document.getText();
      const remap = original.indexOf('public sealed class Relay');
      assert(remap >= 0);
      assert(
        await editor.edit((edit) =>
          edit.insert(
            editor.document.positionAt(remap),
            'class Unsaved { public string Title => "未保存"; }\n\n'
          )
        )
      );
      const cursor = editor.document.positionAt(editor.document.getText().indexOf('Create'));
      editor.selection = new vscode.Selection(cursor, cursor);
      assert(editor.document.isDirty);
      await vscode.commands.executeCommand('sharpdeps.showTypeDependencies');
      await mapFrame();
      await expect(frame.locator('.sd-dirty-banner')).toContainText('dirty-remapped');
      await expect.poll(async () => (await state()).scope.id).toBe(initialScope.id);
      assert.equal(api.getCurrentSnapshot().generation, first.epoch);
      assert.equal(fs.readFileSync(path.join(root, 'Relay.cs'), 'utf8'), original);
      await vscode.window.showTextDocument(editor.document);
      await vscode.commands.executeCommand('undo');
      assert.equal(editor.document.getText(), original);
      assert(!editor.document.isDirty);
      await vscode.commands.executeCommand('workbench.action.previousEditor');
      await mapFrame();
      record('remaps an unsaved cursor without publishing the buffer or changing the index');
    } else assert(initialState.projection.nodes.length);
    for (const kind of ['project', 'namespace', 'type']) {
      await frame.locator('#sd-granularity').selectOption(kind);
      await expect.poll(async () => (await state()).projection?.nodes[0]?.granularity).toBe(kind);
      if (installed && kind === 'type') assert((await state()).projection.edges.length);
    }
    await expect(frame.locator('.sd-error-bar')).toBeHidden();
    assert.equal(api.getCurrentAnalysisId(), initialState.analysisId);
    record('switches between project, namespace and type views within one generation');
    await frame.locator('#sd-view-table').click();
    await expect.poll(() => api.getViewState()?.viewKind).toBe('table');
    await frame.getByRole('button', { name: 'Switch to Japanese', exact: true }).click();
    await expect.poll(() => api.getViewState()?.language).toBe('ja');
    await frame.getByRole('button', { name: '英語に切り替える', exact: true }).click();
    for (const [name] of formats) {
      const row = frame
        .locator('.sd-table tbody tr[data-entity-id]')
        .filter({ has: frame.getByRole('cell', { name, exact: true }) });
      await expect(row).toHaveCount(1);
      await row.click();
      const open = frame.locator('button[data-source-return="declaration"]');
      await expect(open).toHaveCount(1);
      await open.click();
      await expect
        .poll(() => vscode.window.activeTextEditor?.document.uri.fsPath, { timeout: 15000 })
        .toBe(path.join(root, name + '.cs'));
      await expect
        .poll(
          () => {
            const selected = vscode.window.activeTextEditor;
            return (
              selected?.document.uri.fsPath === path.join(root, name + '.cs') &&
              selected.selection.start.line === 1 &&
              selected.selection.start.character === 0 &&
              selected.document.getText(selected.selection).includes('class ' + name)
            );
          },
          { timeout: 15000 }
        )
        .toBe(true);
      const editor = vscode.window.activeTextEditor;
      const text = editor.document.getText();
      assert.equal(text.charCodeAt(0), '/'.charCodeAt(0));
      assert.equal(editor.selection.start.line, 1);
      assert.equal(editor.selection.start.character, 0);
      assert(editor.document.getText(editor.selection).includes(`class ${name}`));
      record(`opens the verified ${name} declaration`, {
        start: editor.selection.start,
        end: editor.selection.end
      });
      await vscode.commands.executeCommand('workbench.action.previousEditor');
      await mapFrame();
      await frame.locator('#sd-inspector-close').click();
      await expect(frame.locator('.sd-inspector')).toBeHidden();
    }
    await vscode.workspace.fs.writeFile(
      vscode.Uri.file(path.join(root, 'Added.cs')),
      Buffer.from('public class Added {}')
    );
    await expect.poll(async () => (await state()).status).toBe('stale');
    const next = await sync();
    assert(next.epoch > first.epoch);
    assert.equal(api.getCurrentSnapshot().generation, first.epoch);
    await vscode.commands.executeCommand('sharpdeps.refresh');
    await expect
      .poll(async () => (await state()).projection?.nodes.some((n) => n.name === 'Added'))
      .toBe(true);
    assert.equal(api.getCurrentSnapshot().generation, next.epoch);
    record('marks the saved generation stale and refreshes after a CLI change', next.epoch);
    if (installed) {
      const command = vscode.commands.executeCommand('sharpdeps.showEvidence');
      const picker = frame.page().locator('.quick-input-widget:visible');
      const input = picker.locator('input').first();
      await input.fill('Expressions.Pattern');
      await input.press('Enter');
      await picker
        .getByText(/Read-only preview/)
        .first()
        .click({ timeout: 15000 });
      await command;
      const generated = vscode.window.activeTextEditor;
      assert.equal(generated?.document.uri.scheme, 'sharpdeps-generated');
      assert.match(generated.document.uri.path, /RegexGenerator/);
      assert.match(generated.document.getText(generated.selection), /Pattern/);
      assert.equal(generated.document.isDirty, false);
      assert.equal(api.getCurrentSnapshot().generation, next.epoch);
      record('reveals the generated method in a virtual document from the same generation', {
        path: generated.document.uri.path,
        start: generated.selection.start,
        end: generated.selection.end
      });
    }
  } catch (error) {
    results.push({
      name: 'shared index navigation',
      ok: false,
      detail: String(error.stack || error),
      snapshot: extension?.exports?.getCurrentSnapshot?.(),
      state: await frame?.evaluate(() => window.sharpdepsApp.getState()).catch(() => undefined)
    });
  } finally {
    fs.mkdirSync(path.dirname(process.env.SHARPDEPTS_E2E_REPORT), { recursive: true });
    fs.writeFileSync(
      process.env.SHARPDEPTS_E2E_REPORT,
      JSON.stringify(
        { checkedAt: new Date().toISOString(), vscodeVersion: vscode.version, results },
        null,
        2
      )
    );
    if (browser) {
      await browser.close();
    }
  }
  if (results.some((entry) => !entry.ok)) {
    throw new Error('Shared index navigation failed.');
  }
};
