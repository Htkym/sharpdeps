import * as fs from 'node:fs';
import * as path from 'node:path';
import * as os from 'node:os';
import { afterEach, describe, expect, it } from 'vitest';
import {
  runSavedUpdate,
  savedUpdateArguments,
  savedUpdateReply,
  verifySavedUpdateSelection,
  type SavedUpdateSelection
} from './savedUpdateClient';

const roots: string[] = [];
const requestId = 'req_0123456789abcdef';
function fixture(configuration = 'Debug') {
  const root = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'sharpdeps-update-'));
  roots.push(root);
  const target = path.join(root, 'Input.csproj');
  fs.writeFileSync(target, '<Project />');
  const selection: SavedUpdateSelection = { root, target, configuration, timeoutSeconds: 1800 };
  const cliPath = path.join(root, 'fake-cli.dll');
  fs.writeFileSync(
    cliPath,
    `
    const fs = require('node:fs'), path = require('node:path');
    const args = process.argv.slice(2);
    const value = name => args[args.indexOf('--' + name) + 1];
    const reply = () => JSON.stringify({requestId:value('request-id'),syncMode:'tier1a-local',workspaceId:'workspace-a',snapshotId:'snapshot-b',epoch:4});
    const mode = value('configuration');
    if (mode === 'cancel' || mode === 'overflow') {
      fs.writeFileSync(path.join(value('root'), 'ready.txt'), 'ready');
      process.stdin.resume();
      if (mode === 'overflow') process.stdout.write('x'.repeat(600000));
    } else process.stdout.write('generator noise\\n' + reply() + '\\n', () => process.exit(0));
  `
  );
  return { selection, cliPath };
}
afterEach(() => {
  for (const root of roots.splice(0)) fs.rmSync(root, { recursive: true, force: true });
});

describe('saved update caller boundaries', () => {
  it('keeps fixed trusted update arguments and rejects a target outside the selected root', async () => {
    const { selection } = fixture();
    expect(savedUpdateArguments(selection, requestId).slice(0, 2)).toEqual(['sync', '--json']);
    expect(savedUpdateArguments(selection, requestId)).toContain('--trusted');
    for (const timeoutSeconds of [1, 1800, 3600]) {
      const args = savedUpdateArguments({ ...selection, timeoutSeconds }, requestId);
      expect(args[args.indexOf('--timeout-seconds') + 1]).toBe(String(timeoutSeconds));
    }
    for (const timeoutSeconds of [0, 3601, 1.5, Number.NaN])
      expect(() => savedUpdateArguments({ ...selection, timeoutSeconds }, requestId)).toThrow(
        'savedIndexUpdateTimeoutSeconds'
      );
    await verifySavedUpdateSelection(selection);
    expect(() =>
      savedUpdateArguments(
        { ...selection, target: path.resolve(selection.root, '../Other.csproj') },
        requestId
      )
    ).toThrow();
    expect(() =>
      savedUpdateArguments({ ...selection, targetFramework: 'net10.0' }, requestId)
    ).toThrow();
    fs.mkdirSync(path.join(selection.root, 'actual'));
    fs.writeFileSync(path.join(selection.root, 'actual/Input.csproj'), '<Project />');
    fs.symlinkSync(
      path.join(selection.root, 'actual'),
      path.join(selection.root, 'linked'),
      process.platform === 'win32' ? 'junction' : 'dir'
    );
    await expect(
      verifySavedUpdateSelection({
        ...selection,
        target: path.join(selection.root, 'linked/Input.csproj')
      })
    ).rejects.toMatchObject({ code: 'SAVED_UPDATE_LINK' });
  });

  it('accepts only one successful reply identified by the exact caller request', () => {
    const good = JSON.stringify({
      requestId,
      syncMode: 'tier1a-local',
      workspaceId: 'workspace-a',
      snapshotId: 'snapshot-b',
      epoch: 4
    });
    expect(savedUpdateReply('noise\n' + good, requestId, 0).generation).toBe(4);
    for (const output of [
      good.replace(requestId, 'other'),
      good + '\n' + good,
      good.replace('"epoch":4', '"epoch":"4"')
    ])
      expect(() => savedUpdateReply(output, requestId, 0)).toThrow();
    expect(() => savedUpdateReply(good, requestId, 1)).toThrow();
    expect(() =>
      savedUpdateReply(
        JSON.stringify({
          apiVersion: '1',
          command: 'sync',
          requestId,
          errors: [{ code: 'ARGUMENT_INVALID' }]
        }),
        requestId,
        2
      )
    ).toThrow('compatible SharpDeps.Cli.dll');
  });

  it('cancels only the command started by this caller', async () => {
    const normal = fixture();
    expect(
      await runSavedUpdate({
        ...normal,
        dotnetPath: process.execPath,
        requestId,
        signal: new AbortController().signal,
        current: () => true
      })
    ).toEqual({ workspaceId: 'workspace-a', snapshotId: 'snapshot-b', generation: 4 });
    const cancelled = fixture('cancel');
    const stop = new AbortController();
    let watcher: fs.FSWatcher;
    let timeout: ReturnType<typeof setTimeout>;
    const ready = new Promise<void>((resolve, reject) => {
      watcher = fs.watch(cancelled.selection.root, (_, filename) => {
        if (filename?.toString() === 'ready.txt') resolve();
      });
      timeout = setTimeout(() => reject(new Error('fake caller did not start')), 5000);
    });
    const pending = runSavedUpdate({
      ...cancelled,
      dotnetPath: process.execPath,
      requestId,
      signal: stop.signal,
      current: () => true
    });
    const completion = expect(pending).rejects.toMatchObject({
      code: 'SAVED_UPDATE_CANCELLED_CHECK_STATUS'
    });
    try {
      await ready;
      stop.abort();
    } finally {
      stop.abort();
      clearTimeout(timeout!);
      watcher!.close();
      await completion;
    }
  });

  it('bounds noisy output and stops the child', async () => {
    const noisy = fixture('overflow');
    await expect(
      runSavedUpdate({
        ...noisy,
        dotnetPath: process.execPath,
        requestId,
        signal: new AbortController().signal,
        current: () => true
      })
    ).rejects.toMatchObject({ code: 'SAVED_UPDATE_OUTPUT_INVALID_CHECK_STATUS' });
  });
});
