import { beforeEach, expect, it, vi } from 'vitest';
import type { Uri } from 'vscode';
import { resolveAnalysisTarget } from './resolveTarget';

const api = vi.hoisted(() => ({
  findFiles: vi.fn(),
  window: { activeTextEditor: undefined as { document: { uri: Uri } } | undefined }
}));
vi.mock('vscode', () => ({ workspace: { findFiles: api.findFiles }, window: api.window }));

const filter = { fsPath: '/workspace/filters/App.SLNF' } as Uri;
const solution = { fsPath: '/workspace/App.slnx' } as Uri;

beforeEach(() => {
  api.findFiles.mockReset().mockResolvedValue([solution]);
  api.window.activeTextEditor = undefined;
});

it('slnf acceptance explicit selection', async () => {
  api.window.activeTextEditor = { document: { uri: solution } };
  await expect(resolveAnalysisTarget(filter)).resolves.toBe(filter);
  expect(api.findFiles).not.toHaveBeenCalled();
});

it('slnf acceptance unchanged auto-selection', async () => {
  api.window.activeTextEditor = { document: { uri: filter } };
  await expect(resolveAnalysisTarget()).resolves.toBe(solution);
  expect(api.findFiles).toHaveBeenCalledWith(
    '**/*.{sln,slnx}',
    '**/{node_modules,bin,obj}/**',
    100
  );
});
