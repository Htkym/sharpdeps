import { afterEach, expect, it } from 'vitest';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { QueryClient } from '../../src/analyzer/queryClient';
import { SavedQueryProvider } from '../../src/analyzer/queryProvider';
import { runSavedUpdate } from '../../src/analyzer/savedUpdateClient';
import { readSavedIndexStatus } from '../../src/analyzer/savedIndexAutoRefresh';

const roots: string[] = [];
const dotnetPath =
  process.env.DOTNET_HOST_PATH ??
  execFileSync(process.platform === 'win32' ? 'where.exe' : 'which', ['dotnet'], {
    encoding: 'utf8'
  })
    .trim()
    .split(/\r?\n/)[0];
const cliPath =
  process.env.SHARPDEPTS_E2E_CLI ?? path.resolve('analyzer/bin/cli/SharpDeps.Cli.dll');
const requestId = 'req_0123456789abcdef';
function fixture() {
  const root = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'sharpdeps-map-'));
  roots.push(root);
  return { dotnetPath, cliPath, root, cwd: process.cwd(), timeoutSeconds: 60 };
}
afterEach(() => {
  for (const root of roots.splice(0)) fs.rmSync(root, { recursive: true, force: true });
});

it('loads only a committed SQLite generation and never builds missing inputs on a read', async () => {
  const launch = fixture();
  fs.writeFileSync(path.join(launch.root, 'Broken.csproj'), 'broken');
  const client = new QueryClient(launch);
  await expect(client.ready).rejects.toMatchObject({ code: 'INDEX_MISSING' });
  expect(fs.existsSync(path.join(launch.root, '.sharpdeps'))).toBe(false);
  client.dispose();
});

it('uses the same CLI index for command-line search, VS Code navigation and trusted updates', async () => {
  const launch = fixture();
  const { root } = launch;
  function write(name: string, text: string) {
    const file = path.join(root, name);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, text);
    return file;
  }
  write('NuGet.Config', '<configuration><packageSources><clear/></packageSources></configuration>');
  const target = write(
    'Example.slnx',
    '<Solution><Project Path="Core/Core.csproj"/><Project Path="Consumer/Consumer.csproj"/></Solution>'
  );
  const props = '<PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>';
  write('Core/Core.csproj', '<Project Sdk="Microsoft.NET.Sdk">' + props + '</Project>');
  write(
    'Consumer/Consumer.csproj',
    '<Project Sdk="Microsoft.NET.Sdk">' +
      props +
      '<ItemGroup><ProjectReference Include="../Core/Core.csproj"/></ItemGroup></Project>'
  );
  write(
    'Core/Files.cs',
    'namespace Core; public static class Device { public static int Read() => 10; }'
  );
  const caller =
    'namespace Consumer; public class Gateway { public int Start() => Core.Device.Read(); }';
  write('Consumer/Use.cs', '\ufeff' + caller);
  write('docs/Design.md', '# Device\n\nCore.Device\n');
  execFileSync(dotnetPath, ['restore', target, '--verbosity', 'quiet'], {
    cwd: root,
    windowsHide: true,
    timeout: 60000
  });
  const signal = new AbortController().signal;
  const sync = () =>
    runSavedUpdate({
      ...launch,
      requestId,
      signal,
      current: () => true,
      selection: { root, target, configuration: 'Debug', timeoutSeconds: 60 }
    });
  const first = await sync();
  const status = () => readSavedIndexStatus({ ...launch, signal });
  expect(await status()).toMatchObject({ ...first, freshness: 'fresh' });
  const cli = JSON.parse(
    execFileSync(dotnetPath, [cliPath, 'locate', 'Gateway', '--json', '--root', root], {
      encoding: 'utf8',
      windowsHide: true
    })
  );
  expect(cli.epoch).toBe(first.generation);
  const client = new QueryClient(launch);
  const provider = await SavedQueryProvider.create(client, root);
  const snapshot = provider.analysisState('fixture').queryMetadata!;
  expect(snapshot).toMatchObject(first);
  expect(snapshot.variantIds).toHaveLength(2);
  const scoped = await client.request({
    requestId,
    kind: 'Browse',
    scope: { variantIds: [snapshot.variantIds[0]], kind: 'Namespace' }
  });
  expect(scoped.items.filter((i) => i.node)).toHaveLength(1);
  const analysisId = provider.analysisId;
  const map = (granularity: string) =>
    provider.handle({
      type: 'getProjection',
      analysisId,
      requestId,
      scope: { kind: 'root' },
      granularity,
      filters: {}
    });
  for (const kind of ['project', 'namespace', 'type']) {
    const result = await map(kind);
    if (result.type !== 'projection') throw new Error(JSON.stringify(result));
    const { nodes, edges } = result.projection;
    const from = nodes.find((n) => n.name.includes(kind === 'type' ? 'Gateway' : 'Consumer'))!;
    const to = nodes.find((n) => n.name.includes(kind === 'type' ? 'Device' : 'Core'))!;
    expect(
      edges.some((e) => e.sourceId === from.id && e.targetId === to.id && e.kinds.includes('calls'))
    ).toBe(true);
  }
  const id = await provider.typeAt('Consumer/Use.cs', caller.indexOf('Start'), caller);
  expect(id).toBeTruthy();
  const source = provider.resolveSource({
    type: 'openDeclaration',
    analysisId,
    requestId,
    entityId: id!
  });
  expect(source.relativePath).toBe(cli.results[0].path);
  expect(source.span.start).toBe(1 + caller.indexOf('public class Gateway'));
  const details = await provider.handle({
    type: 'getEntityDetails',
    analysisId,
    requestId,
    entityId: id!,
    filters: {}
  });
  expect(details).toMatchObject({
    type: 'details',
    dependencies: expect.arrayContaining([expect.objectContaining({ name: 'Read' })])
  });
  const docs = await provider.handle({
    type: 'searchEntities',
    analysisId,
    requestId,
    query: 'Device',
    granularity: 'type',
    filters: { resultKinds: ['docs'] }
  });
  expect(docs).toMatchObject({
    type: 'searchResults',
    items: expect.arrayContaining([expect.objectContaining({ resultKind: 'docs' })])
  });
  write('Consumer/Use.cs', caller.replace('Gateway', 'NextGateway'));
  expect(await status()).toMatchObject({ ...first, freshness: 'stale' });
  await expect(provider.typeAt('Consumer/Use.cs', 0, caller)).rejects.toMatchObject({
    code: 'QUERY_SOURCE_CHANGED'
  });
  const second = await sync();
  expect(second.generation).toBeGreaterThan(first.generation);
  expect(provider.analysisState('fixture').queryMetadata).toMatchObject(first);
  const refreshed = await SavedQueryProvider.create(new QueryClient(launch), root);
  expect(refreshed.analysisState('fixture').queryMetadata).toMatchObject(second);
  const search = await refreshed.handle({
    type: 'searchEntities',
    analysisId: refreshed.analysisId,
    requestId,
    query: 'NextGateway',
    granularity: 'type'
  });
  expect(search).toMatchObject({
    type: 'searchResults',
    items: expect.arrayContaining([expect.objectContaining({ name: 'Consumer.NextGateway' })])
  });
  refreshed.dispose();
  provider.dispose();
}, 120000);

it('keeps incoming and outgoing call chains within the matched target framework', async () => {
  const launch = fixture();
  const { root } = launch;
  const target = path.join(root, 'Multi.csproj');
  fs.writeFileSync(
    target,
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup></Project>'
  );
  fs.writeFileSync(
    path.join(root, 'NuGet.Config'),
    '<configuration><packageSources><clear/></packageSources></configuration>'
  );
  fs.writeFileSync(
    path.join(root, 'Use.cs'),
    `public static class Gateway {
public static int Start(){
#if NET10_0
return Relay.Step();
#else
return 0;
#endif
}}
public static class Relay {
public static int Step(){
#if NET11_0
return End.Read();
#else
return End.Follow();
#endif
}}
public static class End {public static int Read()=>1; public static int Follow()=>2;}`
  );
  execFileSync(dotnetPath, ['restore', target, '--verbosity', 'quiet'], {
    cwd: root,
    windowsHide: true,
    timeout: 60000
  });
  await runSavedUpdate({
    ...launch,
    requestId,
    signal: new AbortController().signal,
    current: () => true,
    selection: { root, target, configuration: 'Debug', timeoutSeconds: 60 }
  });
  const client = new QueryClient(launch);
  try {
    const { variantIds } = (await client.ready).snapshot;
    expect(variantIds).toHaveLength(2);
    const scope = { variantIds, includeExternal: false };
    const members = (
      await client.request({ kind: 'Browse', requestId, scope: { ...scope, kind: 'Member' } })
    ).items.filter((i) => i.node);
    for (const dependents of [false, true]) {
      const start = dependents ? 'Read' : 'Start';
      const nodeId = members.find((i) => i.label === start)!.id;
      const reply = await client.request({
        kind: 'Impact',
        scope,
        nodeId,
        requestId,
        dependents,
        budget: { maxDepth: 3, maxNodes: 20, maxEdges: 20 }
      });
      expect(reply.items.filter((i) => i.node).map((i) => i.label)).toEqual(
        dependents ? [start, 'Step'] : [start, 'Step', 'Follow']
      );
    }
  } finally {
    client.dispose();
  }
}, 120000);
