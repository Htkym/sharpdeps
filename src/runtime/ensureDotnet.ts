import * as vscode from 'vscode';
import { spawn, execFile } from 'child_process';
import { promisify } from 'node:util';
import * as path from 'node:path';

export const ANALYZER_RUNTIME_VERSION = '11.0';

export interface DotnetResolution {
  dotnetPath: string;
  source: 'config' | 'path';
}

/** Saved reads never acquire a runtime or probe the target's SDK/global.json. */
export async function ensureSavedQueryDotnet(): Promise<DotnetResolution> {
  const configuration = vscode.workspace.getConfiguration('sharpdeps');
  const configured = (
    vscode.workspace.isTrusted === false
      ? (configuration.inspect<string>('dotnetPath')?.globalValue ?? '')
      : configuration.get<string>('dotnetPath', '')
  ).trim();
  const candidate = configured || (await dotnetOnPath());
  if (candidate && path.isAbsolute(candidate) && (await hasAnalyzerRuntime(candidate)))
    return { dotnetPath: candidate, source: configured ? 'config' : 'path' };
  throw new DotnetNotAvailableError(
    `Saved index queries require an existing .NET ${ANALYZER_RUNTIME_VERSION} runtime. Set sharpdeps.dotnetPath.`
  );
}

export class DotnetNotAvailableError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'DotnetNotAvailableError';
  }
}

export async function ensureSemanticDotnet(targetDirectory: string): Promise<DotnetResolution> {
  const runtime = await ensureSavedQueryDotnet();
  try {
    const { stdout } = await promisify(execFile)(runtime.dotnetPath, ['--version'], {
      cwd: targetDirectory,
      timeout: 15000,
      windowsHide: true,
      maxBuffer: 64 * 1024
    });
    if (/^\d+\.\d+\.\d+/.test(stdout.trim())) return runtime;
  } catch {
    throw new DotnetNotAvailableError(
      'Indexing requires a .NET SDK compatible with the target global.json.'
    );
  }
  throw new DotnetNotAvailableError('The selected SDK did not report a valid version.');
}

async function hasAnalyzerRuntime(dotnet: string): Promise<boolean> {
  try {
    const { stdout } = await promisify(execFile)(dotnet, ['--list-runtimes'], {
      timeout: 15000,
      windowsHide: true,
      maxBuffer: 64 * 1024
    });
    return stdout.split(/\r?\n/).some((line) => {
      const [framework, version] = line.split(' ');
      return (
        framework === 'Microsoft.NETCore.App' &&
        version?.startsWith(`${ANALYZER_RUNTIME_VERSION}.`) &&
        /^\d+\.\d+\.\d+$/.test(version)
      );
    });
  } catch {
    return false;
  }
}

function dotnetOnPath(): Promise<string | undefined> {
  return new Promise((resolve) => {
    const command = process.platform === 'win32' ? 'where' : 'which';
    const child = spawn(command, ['dotnet']);
    let stdout = '';
    child.stdout.on('data', (chunk) => (stdout += chunk.toString()));
    child.on('error', () => resolve(undefined));
    child.on('close', (code) => {
      if (code !== 0) {
        resolve(undefined);
        return;
      }
      const first = stdout
        .split(/\r?\n/)
        .map((line) => line.trim())
        .filter(Boolean)[0];
      resolve(first || 'dotnet');
    });
  });
}
