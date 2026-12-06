import { spawn } from 'child_process';
import { EventEmitter } from 'node:events';
import * as path from 'node:path';
import { beforeEach, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';
import { ensureDotnet, ensureSavedQueryDotnet, ensureSemanticDotnet } from './ensureDotnet';

const probe = vi.hoisted(() => vi.fn());

vi.mock('child_process', async () => {
  const { promisify } = await import('node:util');
  return {
    execFile: Object.assign(vi.fn(), { [promisify.custom]: probe }),
    spawn: vi.fn()
  };
});

vi.mock('vscode', () => ({
  workspace: { getConfiguration: vi.fn() },
  commands: { executeCommand: vi.fn() }
}));

const oldHost = path.resolve('dotnet10', 'dotnet');
const newHost = path.resolve('dotnet11', 'dotnet');
const oldRuntime = { stdout: 'Microsoft.NETCore.App 10.0.15 [runtime]\n' };
const newRuntime = { stdout: 'Microsoft.NETCore.App 11.0.0 [runtime]\n' };

function configureDotnet(dotnetPath: string) {
  vi.mocked(vscode.workspace.getConfiguration).mockReturnValue({ get: () => dotnetPath } as never);
}

beforeEach(() => {
  vi.resetAllMocks();
});

it('acquires the .NET 11 runtime for Quick when installed hosts have only .NET 10', async () => {
  configureDotnet('');
  vi.mocked(vscode.commands.executeCommand).mockImplementation(async (command) =>
    command === 'dotnet.findPath' ? oldHost : { dotnetPath: newHost }
  );
  const where = Object.assign(new EventEmitter(), { stdout: new EventEmitter() });
  vi.mocked(spawn).mockImplementation(() => {
    queueMicrotask(() => {
      where.stdout.emit('data', oldHost);
      where.emit('close', 0);
    });
    return where as never;
  });
  probe.mockImplementation(async (candidate: string) =>
    candidate === oldHost ? oldRuntime : newRuntime
  );

  const context = { extension: { id: 'sharpdeps.test' } } as vscode.ExtensionContext;
  await expect(ensureDotnet(context)).resolves.toEqual({ dotnetPath: newHost, source: 'acquired' });
  expect(vscode.commands.executeCommand).toHaveBeenLastCalledWith('dotnet.acquire', {
    version: '11.0',
    requestingExtensionId: 'sharpdeps.test',
    mode: 'runtime'
  });
  expect(probe.mock.calls.every(([, args]) => args.join() === '--list-runtimes')).toBe(true);
});

it('uses an existing runtime for saved queries without checking or acquiring an SDK', async () => {
  configureDotnet(newHost);
  probe.mockResolvedValue(newRuntime);

  await expect(ensureSavedQueryDotnet()).resolves.toEqual({
    dotnetPath: newHost,
    source: 'config'
  });
  expect(probe.mock.calls.map(([, args]) => args)).toEqual([['--list-runtimes']]);
  expect(vscode.commands.executeCommand).not.toHaveBeenCalled();
});

it('uses the SDK selected from the Semantic target and requires the .NET 11 runtime', async () => {
  const target = path.resolve('target');
  configureDotnet(newHost);
  probe.mockResolvedValueOnce(newRuntime).mockResolvedValueOnce({ stdout: '10.0.404\n' });

  await expect(ensureSemanticDotnet(target)).resolves.toEqual({
    dotnetPath: newHost,
    source: 'config'
  });
  expect(probe).toHaveBeenCalledWith(
    newHost,
    ['--version'],
    expect.objectContaining({ cwd: target })
  );

  probe.mockResolvedValueOnce(oldRuntime);
  await expect(ensureSemanticDotnet(target)).rejects.toThrow(
    'Semantic requires the .NET 11.0 runtime'
  );
  expect(vscode.commands.executeCommand).not.toHaveBeenCalled();
});
