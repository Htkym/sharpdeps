import { afterEach, expect, it } from 'vitest';
import { execFileSync, spawnSync } from 'node:child_process';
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
  await client.dispose();
});

it('bounds individual UTF-8 requests and rejects mutation flags on a read-only session', () => {
  const { root } = fixture();
  const args = [cliPath, 'relations', '--serve-query', '--root', root];
  const call = JSON.stringify({ kind: 'Status', requestId, scope: { variantIds: [] } });
  const run = (input: string, ...extra: string[]) =>
    spawnSync(dotnetPath, [...args, ...extra], {
      input,
      encoding: 'utf8',
      windowsHide: true,
      timeout: 15000
    });
  const malformed = run('{"x":1,"x":2}\n' + call.padEnd(65536) + '\n' + call);
  expect(malformed.status).toBe(0);
  const replies = malformed.stdout
    .trim()
    .split('\n')
    .map((line) => JSON.parse(line));
  expect(replies.map((r) => r.errors[0].code)).toEqual([
    'QUERY_ARGUMENT_INVALID',
    'INDEX_MISSING',
    'INDEX_MISSING'
  ]);
  expect(replies[2].requestId).toEqual(requestId);
  const oversized = run('あ'.repeat(21846) + '\n');
  expect(oversized.status).toBe(2);
  expect(JSON.parse(oversized.stdout).errors[0].code).toBe('QUERY_INPUT_LIMIT');
  expect(run('', '--allow-mutations').status).toBe(2);
  expect(fs.existsSync(path.join(root, '.sharpdeps'))).toBe(false);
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
  const client = new QueryClient({ ...launch, trusted: true, index: '.sharpdeps/index.sqlite' });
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
  const unsaved = caller.replace(
    'public class Gateway',
    'public class Unrelated {} public class Gateway'
  );
  expect(await provider.typeAt('Consumer/Use.cs', unsaved.indexOf('Start'), unsaved, true)).toBe(
    id
  );
  expect(
    await provider.typeAt('Consumer/Use.cs', unsaved.indexOf('Unrelated'), unsaved, true)
  ).toBeUndefined();
  const untrusted = await SavedQueryProvider.create(new QueryClient(launch), root);
  await expect(untrusted.typeAt('Consumer/Use.cs', 0, unsaved, true)).rejects.toMatchObject({
    code: 'WORKSPACE_UNTRUSTED'
  });
  await untrusted.dispose();
  await expect(
    provider.typeAt('Consumer/Use.cs', 0, 'あ'.repeat(30000), true)
  ).rejects.toMatchObject({ code: 'QUERY_INPUT_LIMIT' });
  expect((await provider.reveal(cli.results[0].sid)).id).toEqual(id);
  const sid = (term: string) =>
    JSON.parse(
      execFileSync(dotnetPath, [cliPath, 'locate', term, '--json', '--root', root], {
        encoding: 'utf8',
        windowsHide: true
      })
    ).results[0].sid;
  const endpoints = await provider.reveal(sid('Core.Device.Read'), sid('Consumer.Gateway.Start'));
  const lens = (kind: 'impact' | 'shortestPath') =>
    provider.handle({
      type: 'getProjection',
      analysisId,
      requestId,
      granularity: 'type',
      scope: {
        kind,
        id: endpoints.id,
        ...(kind === 'shortestPath' ? { targetId: endpoints.targetId } : {}),
        depth: 8
      }
    });
  for (const kind of ['impact', 'shortestPath'] as const) {
    const result = await lens(kind);
    expect(result).toMatchObject({
      type: 'projection',
      projection: {
        nodes: expect.arrayContaining([
          expect.objectContaining({ id: endpoints.id, hops: 0, category: 'code' }),
          expect.objectContaining({ id: endpoints.targetId, hops: 1, category: 'code' })
        ]),
        edges: expect.arrayContaining([
          expect.objectContaining({
            sourceId: endpoints.targetId,
            targetId: endpoints.id,
            kinds: ['calls']
          })
        ])
      }
    });
  }
  const ownerPath = await provider.handle({
    type: 'getProjection',
    analysisId,
    requestId,
    granularity: 'type',
    scope: { kind: 'shortestPath', id, targetId: endpoints.targetId, depth: 8 }
  });
  expect(ownerPath).toMatchObject({
    type: 'projection',
    projection: {
      edges: [
        expect.objectContaining({ sourceId: id, targetId: endpoints.targetId, kinds: ['contains'] })
      ]
    }
  });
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
  expect(await map('project')).toMatchObject({ type: 'error', code: 'QUERY_GENERATION_CHANGED' });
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
  await refreshed.dispose();
  await provider.dispose();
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
  fs.writeFileSync(
    path.join(root, 'Cycle.cs'),
    'namespace First { public class A { public Second.B Make() => new Second.B(); } }\n' +
      'namespace Second { public class B { public First.A Make() => new First.A(); } }\n'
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
    const provider = await SavedQueryProvider.create(client, root);
    expect(provider.analysisState('Multi').capabilities?.cycleWitness).toBe(true);
    const project = (id?: string) =>
      provider.handle({
        type: 'getProjection',
        analysisId: provider.analysisId,
        requestId,
        scope: id ? { kind: 'cycle', id } : { kind: 'root' },
        granularity: 'namespace'
      });
    const overview = await project();
    if (overview.type !== 'projection') throw new Error(JSON.stringify(overview));
    const group = overview.projection.cycleGroups!.find((g) => g.scope === 'namespace')!;
    expect(group.witness?.relationIds).toHaveLength(2);
    expect(group.witness?.memberIds[0]).toEqual(group.witness?.memberIds[2]);
    const focused = await project(group.id);
    if (focused.type !== 'projection') throw new Error(JSON.stringify(focused));
    expect(focused.projection.nodes.map((n) => n.name).sort()).toEqual(['First', 'Second']);
    expect(focused.projection.nodes.every((n) => n.inCycle)).toBe(true);
    expect(focused.projection.edges.every((e) => e.inCycle)).toBe(true);
    expect(
      await provider.handle({
        type: 'getCycleWitness',
        analysisId: provider.analysisId,
        requestId,
        cycleGroupId: group.id
      })
    ).toMatchObject({ type: 'cycleWitness', witness: group.witness });
    const { variantIds } = (await client.ready).snapshot;
    expect(variantIds).toHaveLength(2);
    const scope = { variantIds, includeExternal: false };
    const members = (
      await client.request({ kind: 'Browse', requestId, scope: { ...scope, kind: 'Member' } })
    ).items.filter((i) => i.node);
    const member = (name: string) => members.find((i) => i.label === name)!.id;
    for (const lens of ['impact', 'shortestPath'] as const) {
      const from = async (name: string) =>
        client.request({
          kind: 'Impact',
          requestId,
          scope,
          lens,
          nodeId: member(name),
          ...(lens === 'shortestPath' ? { targetId: member('Start') } : {}),
          budget: { maxDepth: 2, maxNodes: 20, maxEdges: 20 }
        });
      expect((await from('Follow')).items.some((item) => item.id === member('Start'))).toBe(true);
      expect((await from('Read')).items.some((item) => item.id === member('Start'))).toBe(false);
    }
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
    await client.dispose();
  }
}, 120000);

it('shares the main snapshot with VS Code and refreshes only the worktree overlay', async () => {
  const main = fixture(),
    work = fixture();
  const signal = new AbortController().signal;
  const write = (root: string, name: string, text: string) =>
    fs.writeFileSync(path.join(root, name), text);
  const git = (...args: string[]) =>
    execFileSync('git', args, { cwd: main.root, windowsHide: true, stdio: 'pipe' });
  const run = (root: string, ...args: string[]) =>
    JSON.parse(
      execFileSync(dotnetPath, [cliPath, ...args, '--root', root, '--json'], {
        encoding: 'utf8',
        windowsHide: true
      })
    );
  const sync = (root: string) =>
    runSavedUpdate({
      dotnetPath,
      cliPath,
      requestId,
      signal,
      current: () => true,
      selection: {
        root,
        target: path.join(root, 'App.csproj'),
        configuration: 'Debug',
        timeoutSeconds: 60
      }
    });
  const mainDb = path.join(main.root, '.sharpdeps', 'index.sqlite');
  const check = () => readSavedIndexStatus({ ...work, signal });
  const file = 'namespace Demo; public static class Store { public static int Get() => 1; }';
  write(main.root, '.gitignore', '.sharpdeps/\nbin/\nobj/\n');
  write(
    main.root,
    'NuGet.Config',
    '<configuration><packageSources><clear/></packageSources></configuration>'
  );
  write(
    main.root,
    'App.csproj',
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
  );
  write(main.root, 'Store.cs', file);
  for (const name of ['First', 'Second'])
    write(
      main.root,
      name + '.cs',
      'namespace Demo; public partial class Shared {public int ' + name + '() => Store.Get();}'
    );
  git('init', '-q');
  git('add', '.');
  git(
    '-c',
    'user.name=Fixture',
    '-c',
    'user.email=fixture@example.invalid',
    '-c',
    'commit.gpgsign=false',
    'commit',
    '-qm',
    'Base'
  );
  git('worktree', 'add', '-q', '--detach', work.root);
  execFileSync(dotnetPath, ['restore', 'App.csproj', '--verbosity', 'quiet'], {
    cwd: main.root,
    windowsHide: true,
    timeout: 60000
  });
  const initial = await sync(main.root);
  const saved = fs.readFileSync(mainDb);
  expect(await check()).toMatchObject(initial);
  const primary = run(main.root, 'locate', 'Demo.Shared').results[0].path;
  const survivor = primary === 'First.cs' ? 'Second.cs' : 'First.cs';
  fs.unlinkSync(path.join(work.root, primary));
  const added = 'namespace Demo; public class Added { public int Use() => Store.Get(); }';
  write(work.root, 'Added.cs', added);
  const first = await sync(work.root);
  expect(first.workspaceId).toBe(initial.workspaceId);
  expect(first.generation).toBeGreaterThan(initial.generation);
  expect(await check()).toMatchObject({ ...first, freshness: 'fresh' });
  expect(run(work.root, 'locate', 'Demo.Shared').results[0]).toMatchObject({
    kind: 'class',
    path: survivor
  });
  expect(fs.existsSync(path.join(work.root, '.sharpdeps', 'index.sqlite'))).toBe(false);
  expect(fs.statSync(path.join(work.root, '.sharpdeps', 'overlay.sqlite')).size).toBeLessThan(
    2_000_000
  );
  const provider = await SavedQueryProvider.create(
    new QueryClient({ ...work, trusted: true }),
    work.root
  );
  expect(provider.analysisState('worktree').queryMetadata).toMatchObject(first);
  const id = await provider.typeAt('Added.cs', added.indexOf('Use'), added);
  expect(id).toBeTruthy();
  const changes = await provider.handle({
    type: 'getProjection',
    analysisId: provider.analysisId,
    requestId,
    granularity: 'type',
    scope: { kind: 'impact', gitDiff: 'HEAD', depth: 8 }
  });
  expect(changes).toMatchObject({
    type: 'projection',
    projection: {
      nodes: expect.arrayContaining([expect.objectContaining({ name: 'Use', hops: 0 })])
    }
  });
  const details = await provider.handle({
    type: 'getEntityDetails',
    analysisId: provider.analysisId,
    requestId,
    entityId: id!,
    filters: {}
  });
  expect(details).toMatchObject({
    type: 'details',
    dependencies: expect.arrayContaining([expect.objectContaining({ name: 'Get' })])
  });
  const survivorText = fs.readFileSync(path.join(work.root, survivor), 'utf8');
  expect(
    await provider.typeAt(survivor, survivorText.indexOf('Shared'), survivorText)
  ).toBeTruthy();
  expect(fs.readFileSync(mainDb).equals(saved)).toBe(true);
  write(main.root, 'Store.cs', file.replace('Get()', 'MainRead()') + ' public class MainOnly {}');
  const moved = await sync(main.root);
  expect(moved.workspaceId).toBe(initial.workspaceId);
  const latest = fs.readFileSync(mainDb);
  const stale = new QueryClient(work);
  await expect(stale.ready).rejects.toMatchObject({ code: 'WORKTREE_BASE_CHANGED' });
  await stale.dispose();
  expect(provider.analysisState('worktree').queryMetadata).toMatchObject(first);
  await provider.dispose();
  const extra =
    'namespace Demo; public partial class Shared { public int Third() => new Added().Use(); }';
  write(work.root, 'Extra.cs', extra);
  const next = await sync(work.root);
  expect(next.generation).toBeGreaterThan(Math.max(first.generation, moved.generation));
  expect(await check()).toMatchObject({ ...next, freshness: 'fresh' });
  const contents = run(work.root, 'read', 'Demo.Shared', '--trusted').text;
  expect(contents).toContain(survivor);
  expect(contents).toContain('Extra.cs');
  expect(contents).not.toContain(primary);
  const refreshed = await SavedQueryProvider.create(new QueryClient(work), work.root);
  expect(refreshed.analysisState('worktree').queryMetadata).toMatchObject(next);
  const shared = await refreshed.typeAt(survivor, survivorText.indexOf('Shared'), survivorText);
  expect(shared).toBeTruthy();
  expect(await refreshed.typeAt('Extra.cs', extra.indexOf('Third'), extra)).toBe(shared);
  const projection = await refreshed.handle({
    type: 'getProjection',
    analysisId: refreshed.analysisId,
    requestId,
    scope: { kind: 'root' },
    granularity: 'type',
    filters: {}
  });
  if (projection.type !== 'projection') throw new Error(JSON.stringify(projection));
  expect(projection.projection.nodes.map((n) => n.name).sort()).toEqual([
    'Demo.Added',
    'Demo.Shared',
    'Demo.Store'
  ]);
  expect(fs.readFileSync(mainDb).equals(latest)).toBe(true);
  const node = (name: string) => projection.projection.nodes.find((n) => n.name === name)!.id;
  expect(
    projection.projection.edges.some(
      (edge) =>
        edge.sourceId === node('Demo.Shared') &&
        edge.targetId === node('Demo.Store') &&
        edge.kinds.includes('calls')
    )
  ).toBe(true);
  const sibling = fixture();
  git('worktree', 'add', '-q', '--detach', sibling.root);
  const copied = path.join(sibling.root, '.sharpdeps', 'overlay.sqlite');
  fs.mkdirSync(path.dirname(copied));
  fs.copyFileSync(path.join(work.root, '.sharpdeps', 'overlay.sqlite'), copied);
  const foreign = new QueryClient(sibling);
  await expect(foreign.ready).rejects.toMatchObject({ code: 'INDEX_INVALID_SNAPSHOT' });
  await foreign.dispose();
  await expect(sync(sibling.root)).rejects.toMatchObject({ code: 'INDEX_INVALID_SNAPSHOT' });
  await refreshed.dispose();
}, 120000);
