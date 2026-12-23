import * as path from 'node:path';
import { beforeEach, expect, it, vi } from 'vitest';
import * as vscode from 'vscode';
import { ensureSavedQueryDotnet, ensureSemanticDotnet } from './ensureDotnet';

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

const newHost = path.resolve('dotnet11', 'dotnet');
const oldRuntime = { stdout: 'Microsoft.NETCore.App 10.0.15 [runtime]\n' };
const newRuntime = { stdout: 'Microsoft.NETCore.App 11.0.0 [runtime]\n' };

function configureDotnet(dotnetPath: string) {
  vi.mocked(vscode.workspace.getConfiguration).mockReturnValue({ get: () => dotnetPath } as never);
}

beforeEach(() => {
  vi.resetAllMocks();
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
    'Saved index queries require an existing .NET 11.0 runtime'
  );
  expect(vscode.commands.executeCommand).not.toHaveBeenCalled();
});

it('ignores workspace-level dotnet overrides in restricted mode', async () => {
  vi.mocked(vscode.workspace.getConfiguration).mockReturnValue({
    inspect: () => ({ globalValue: newHost }),
    get: () => path.resolve('workspace', 'custom-dotnet')
  } as never);
  Object.assign(vscode.workspace, { isTrusted: false });
  probe.mockResolvedValue(newRuntime);
  try {
    await expect(ensureSavedQueryDotnet()).resolves.toMatchObject({ dotnetPath: newHost });
    expect(probe.mock.calls[0][0]).toBe(newHost);
  } finally {
    Object.assign(vscode.workspace, { isTrusted: true });
  }
});
