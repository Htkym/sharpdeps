import { execFileSync, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { expect, it } from 'vitest';

it('keeps overloaded symbols addressable across compact CLI replies and protects source text', () => {
  const root = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'sharpdeps-cli-contract-'));
  const cli = process.env.SHARPDEPTS_E2E_CLI ?? path.resolve('analyzer/bin/cli/SharpDeps.Cli.dll');
  const dotnet = process.env.DOTNET_HOST_PATH ?? 'dotnet';
  const options = { cwd: root, encoding: 'utf8' as const, windowsHide: true, timeout: 60000 };
  const requestId = 'req_contract';
  const run = (expectedExit: number, ...argv: string[]) => {
    const result = spawnSync(
      dotnet,
      [cli, ...argv, '--json', '--root', root, '--request-id', requestId],
      options
    );
    if (result.error) throw result.error;
    expect(result.status, result.stdout + result.stderr).toBe(expectedExit);
    return JSON.parse(result.stdout);
  };
  try {
    fs.writeFileSync(
      path.join(root, 'NuGet.Config'),
      '<configuration><packageSources><clear/></packageSources></configuration>'
    );
    fs.writeFileSync(
      path.join(root, 'App.csproj'),
      '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
    );
    fs.writeFileSync(
      path.join(root, 'Catalog.cs'),
      [
        'namespace Shop;',
        'public static class Catalog {',
        '  public static string Price(int id) => "priced-by-id";',
        '  public static string Price(string name) => "priced-by-name";',
        '}'
      ].join('\n')
    );
    execFileSync(dotnet, ['restore', 'App.csproj', '--verbosity', 'quiet'], options);
    const sync = run(0, 'sync', '--trusted', '--quiet');
    expect(sync).toMatchObject({ requestId, epoch: 1, syncMode: 'tier2-full' });
    const located = run(0, 'locate', 'Shop.Catalog.Price');
    const symbol = {
      name: 'Price',
      fullName: 'Shop.Catalog.Price',
      kind: 'method',
      path: 'Catalog.cs'
    };
    expect(located).toMatchObject({ epoch: sync.epoch, mode: 'local', truncated: false });
    expect(located.results).toHaveLength(2);
    expect(located.results).toEqual(
      expect.arrayContaining(
        [3, 4].map((startLine) =>
          expect.objectContaining({ ...symbol, startLine, endLine: startLine })
        )
      )
    );
    const [first, second] = located.results;
    expect(first.sid).not.toEqual(second.sid);
    const reference = '#' + first.sid;
    expect(located.text).toContain(reference);
    const denied = run(5, 'read', reference);
    expect(denied).toMatchObject({
      command: 'read',
      requestId,
      errors: [{ code: 'WORKSPACE_UNTRUSTED' }]
    });
    const inspected = run(0, 'inspect', reference);
    const { callerEvidence, ...identity } = first;
    expect(callerEvidence).toEqual({
      codeCoverage: 'CompleteWithinScope',
      directCallers: null,
      interfaceCallers: null,
      dynamicNameMatches: 0,
      unresolvedNameMatches: 0,
      examples: []
    });
    expect(inspected.results).toEqual([
      { ...identity, callerEvidence: { ...callerEvidence, directCallers: 0, interfaceCallers: 0 } }
    ]);
    const map = run(0, 'relations', '--map');
    expect(map).toMatchObject({
      generation: sync.epoch,
      workspaceId: sync.workspaceId,
      snapshotId: sync.snapshotId
    });
    for (const reply of [denied, located, inspected, map]) {
      const payload = JSON.stringify(reply);
      expect(payload).not.toContain('priced-by-');
      expect(payload).not.toContain(JSON.stringify(root).slice(1, -1));
    }
    const read = run(0, 'read', reference, '--trusted');
    expect(read).toMatchObject({ epoch: sync.epoch, truncated: false });
    expect(read.results).toEqual([identity]);
    const marker = (line: number) => (line === 3 ? 'priced-by-id' : 'priced-by-name');
    expect(read.text).toContain(marker(first.startLine));
    expect(read.text).not.toContain(marker(second.startLine));
  } finally {
    fs.rmSync(root, { recursive: true, force: true });
  }
}, 120000);
