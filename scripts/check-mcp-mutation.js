const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync, spawn } = require('node:child_process');
const { once } = require('node:events');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');
const { withTool } = require('./check-release');
const tools = ['locate', 'inspect', 'relations', 'read', 'check_docs', 'sync'];

function children(pid) {
  const tasks = `/proc/${pid}/task`;
  return fs.readdirSync(tasks).flatMap((tid) => {
    try {
      const ids = fs.readFileSync(path.join(tasks, tid, 'children'), 'utf8').trim();
      return ids ? ids.split(/\s+/).map(Number) : [];
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
      return [];
    }
  });
}

async function idleBytes(pid) {
  const deadline = performance.now() + 20000;
  while (children(pid).length) {
    assert.ok(performance.now() < deadline, 'MCP worker did not exit while idle');
    await delay(100);
  }
  const status = fs.readFileSync(`/proc/${pid}/status`, 'utf8');
  return Number(status.match(/^VmRSS:\s+(\d+) kB$/m)[1]) * 1024;
}

const _meta = {
  'io.modelcontextprotocol/protocolVersion': '2026-07-28',
  'io.modelcontextprotocol/clientCapabilities': {}
};

async function verifyIdleHost(executable, cwd) {
  const host = spawn(executable, ['mcp', '--root', cwd], { cwd, timeout: 15000 });
  const closed = once(host, 'close', { signal: AbortSignal.timeout(15000) });
  try {
    const replies = createInterface({ input: host.stdout })[Symbol.asyncIterator]();
    const receive = async () => JSON.parse((await replies.next()).value);
    host.stdin.write('{"jsonrpc":"2.0","method":"tools/list","id":1}\n');
    const reply = await receive();
    assert.equal(reply.id, 1);
    assert.deepEqual(
      reply.result.tools.map((tool) => tool.name),
      tools
    );
    let bytes;
    if (process.platform === 'linux') {
      assert.deepEqual(children(host.pid), []);
      bytes = await idleBytes(host.pid);
      assert.ok(bytes <= 40000000, `MCP idle RSS: ${bytes} bytes`);
    }
    const frames = [
      ['tools/call', { name: 'read', arguments: { targets: ['Service'] } }],
      ['tools/call', { name: 'sync' }],
      ['tools/call', { name: 'locate', arguments: { queries: ['Service'] } }],
      ['tools/list', {}]
    ].map(([method, params], i) =>
      JSON.stringify({
        jsonrpc: '2.0',
        method,
        id: i + 2,
        params: i === 3 ? params : { _meta, ...params }
      })
    );
    host.stdin.write(frames.join('\n') + '\n');
    const results = new Map();
    for (let i = 0; i < frames.length; i++) {
      const response = await receive();
      results.set(response.id, response);
    }
    assert.match(results.get(2).result.content[0].text, /WORKSPACE_UNTRUSTED/);
    assert.match(results.get(3).result.content[0].text, /MCP_MUTATIONS_DISABLED/);
    assert.match(results.get(4).result.content[0].text, /Service\.cs:1/);
    assert.equal(results.get(4).result.resultType, 'complete');
    assert.equal(results.get(5).error.code, -32602);
    return bytes;
  } finally {
    host.stdin.end();
    assert.equal((await closed)[0], 0);
  }
}

function verifySdk10(executable, scratch, config) {
  const cwd = path.join(scratch, 'sdk10');
  fs.mkdirSync(cwd);
  const options = { cwd, encoding: 'utf8', windowsHide: true, timeout: 60000 };
  if (!/^10\.0\.\d+ /m.test(execFileSync('dotnet', ['--list-sdks'], options))) return;
  fs.writeFileSync(
    path.join(cwd, 'global.json'),
    JSON.stringify({ sdk: { version: '10.0.100', rollForward: 'latestFeature' } })
  );
  fs.copyFileSync(config, path.join(cwd, 'NuGet.Config'));
  const project =
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>';
  fs.mkdirSync(path.join(cwd, 'Module'));
  fs.mkdirSync(path.join(cwd, 'Service'));
  fs.writeFileSync(
    path.join(cwd, 'App.slnx'),
    '<Solution><Project Path="Module/Module.csproj" /><Project Path="Service/Service.csproj" /></Solution>'
  );
  fs.writeFileSync(path.join(cwd, 'Module/Module.csproj'), project + '</Project>');
  fs.writeFileSync(
    path.join(cwd, 'Module/Entry.cs'),
    'using System.Text.RegularExpressions; public static partial class Entry { [GeneratedRegex("item")] public static partial Regex Try(); }'
  );
  fs.writeFileSync(
    path.join(cwd, 'Service/Query.cs'),
    'public class Query { public bool Check(string value) => Entry.Try().IsMatch(value); }'
  );
  for (const target of ['', '<Target Name="CustomBuild" />']) {
    fs.writeFileSync(
      path.join(cwd, 'Service/Service.csproj'),
      project +
        '<ItemGroup><ProjectReference Include="../Module/Module.csproj"/></ItemGroup>' +
        target +
        '</Project>'
    );
    execFileSync('dotnet', ['restore', 'App.slnx'], options);
    const run = (...args) =>
      JSON.parse(
        execFileSync(executable, [...args, '--root', cwd, '--trusted', '--json'], options)
      );
    assert.equal(run('sync', '--full', '--require-complete').coverage, 'CompleteWithinScope');
    const { items } = run('context-pack', 'Entry.Try');
    assert.ok(items.some((i) => i.kind === 'generated' && i.symbol === 'Entry.Try'));
    assert.ok(items.some((i) => i.kind === 'calls' && i.symbol === 'Query.Check'));
  }
  return execFileSync('dotnet', ['--version'], options).trim();
}

async function verify(executable, scratch) {
  const root = path.join(scratch, 'workspace 日本語');
  fs.mkdirSync(root);
  fs.writeFileSync(
    path.join(root, 'App.csproj'),
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
  );
  fs.writeFileSync(
    path.join(root, 'Service.cs'),
    'public class Service { public int Value => 1; }\n'
  );
  fs.writeFileSync(path.join(root, 'Other.cs'), 'public class Other {}\n');
  fs.writeFileSync(
    path.join(root, 'NuGet.Config'),
    '<configuration><packageSources><clear /></packageSources></configuration>'
  );
  execFileSync('dotnet', ['restore', 'App.csproj'], {
    cwd: root,
    windowsHide: true,
    timeout: 60000
  });
  function cli(...args) {
    return JSON.parse(
      execFileSync(executable, [...args, '--json', '--root', root], {
        cwd: root,
        encoding: 'utf8',
        windowsHide: true,
        timeout: 30000
      })
    );
  }
  const pinned = path.join(scratch, 'missing-sdk');
  fs.mkdirSync(pinned);
  for (const name of ['App.csproj', 'Service.cs'])
    fs.copyFileSync(path.join(root, name), path.join(pinned, name));
  fs.writeFileSync(
    path.join(pinned, 'global.json'),
    JSON.stringify({ sdk: { version: '99.0.999', rollForward: 'disable' } })
  );
  const fallback = JSON.parse(
    execFileSync(executable, ['sync', '--trusted', '--json', '--root', pinned], {
      cwd: pinned,
      encoding: 'utf8',
      windowsHide: true,
      timeout: 30000
    })
  );
  assert.equal(fallback.coverage, 'Partial');
  assert.ok(fallback.diagnostics.includes('cli.fallbackSyntaxOnly'));
  const start = performance.now();
  const child = spawn(executable, ['mcp', '--root', root, '--trusted', '--allow-mutations'], {
    cwd: root,
    shell: false,
    windowsHide: true,
    timeout: 120000
  });
  const exited = once(child, 'close');
  const replies = createInterface({ input: child.stdout })[Symbol.asyncIterator]();
  const diagnostics = [];
  child.stderr.on('data', (data) => diagnostics.push(data));
  let id = 0;
  function send(method, params, notification = false) {
    child.stdin.write(
      JSON.stringify({ jsonrpc: '2.0', id: notification ? undefined : ++id, method, params }) + '\n'
    );
    return id;
  }
  async function receive(errorCode) {
    const line = await replies.next();
    assert.equal(line.done, false, 'MCP exited before responding: ' + Buffer.concat(diagnostics));
    const reply = JSON.parse(line.value);
    assert.equal(reply.jsonrpc, '2.0');
    if (errorCode === undefined) assert.equal(reply.error, undefined, JSON.stringify(reply.error));
    else assert.equal(reply.error?.code, errorCode, JSON.stringify(reply.error));
    return reply;
  }
  async function request(method, params) {
    const expected = send(method, params);
    const reply = await receive();
    assert.equal(reply.id, expected);
    return reply.result;
  }
  function text(result) {
    const content = result.content[0].text;
    assert.ok(!result.isError, content);
    assert.ok(content && !result.structuredContent);
    return content;
  }
  try {
    const initialized = await request('initialize', {
      protocolVersion: '2025-11-25',
      capabilities: {},
      clientInfo: { name: 'sharpdeps-install-check', version: '1' }
    });
    const initializeMs = performance.now() - start;
    send('notifications/initialized', {}, true);
    const listing = await request('tools/list', {});
    const toolsListMs = performance.now() - start;
    assert.deepEqual(
      listing.tools.map((t) => t.name),
      tools
    );
    const schemaBytes =
      Buffer.byteLength(JSON.stringify(listing)) + Buffer.byteLength(initialized.instructions);
    assert.ok(schemaBytes <= 5000);
    assert.ok(!fs.existsSync(path.join(root, '.sharpdeps')), 'Discovery created an index');
    const cold = text(await request('tools/call', { name: 'sync', arguments: {} }));
    assert.match(cold, /tier2-full/);
    const firstStart = performance.now();
    const firstImpact = await request('tools/call', {
      name: 'relations',
      arguments: { mode: 'impact', symbol: 'Service.Value' }
    });
    const firstImpactMs = performance.now() - firstStart;
    const impact = JSON.parse(text(firstImpact));
    assert.deepEqual(impact.seeds, ['Service.Value']);
    const baseline = text(
      await request('tools/call', { name: 'locate', arguments: { queries: ['Service'] } })
    );
    assert.match(baseline, /Service\.cs:1/);
    const indexed = cli('sync', '--check');
    assert.equal(indexed.freshness, 'fresh');
    assert.equal(impact.epoch, indexed.epoch);
    const fromMcp = cli('locate', 'Service');
    assert.equal(fromMcp.epoch, indexed.epoch);
    assert.equal(fromMcp.text, baseline);
    assert.equal(fromMcp.results[0].path, 'Service.cs');
    fs.writeFileSync(
      path.join(root, 'Service.cs'),
      'public class Service { public int Value => 2; }\n'
    );
    const stale = await request('tools/call', {
      name: 'read',
      arguments: { targets: ['Service'] }
    });
    assert.match(text(stale), /=> 2/);
    const sync = send('tools/call', { name: 'sync', arguments: {} });
    const expected = new Set([sync]);
    for (let i = 0; i < 20; i++) {
      const name = ['locate', 'inspect', 'relations'][i % 3];
      expected.add(
        send('tools/call', {
          name,
          arguments: name === 'relations' ? { symbol: 'Other' } : { queries: ['Other'] }
        })
      );
    }
    let syncResult;
    while (expected.size) {
      const reply = await receive();
      assert.ok(expected.delete(reply.id));
      const payload = text(reply.result);
      if (reply.id === sync) syncResult = payload;
      else assert.match(payload, /Other/);
    }
    assert.match(syncResult, /tier1a-local|noop/);
    const source = text(
      await request('tools/call', { name: 'read', arguments: { targets: ['Service'] } })
    );
    assert.match(source, /=> 2/);
    fs.writeFileSync(path.join(root, 'guide.md'), '# 保存方法\n\n[Missing](absent.md)\n');
    const docs = text(await request('tools/call', { name: 'check_docs', arguments: {} }));
    assert.match(docs, /broken_link/);
    const frame = JSON.stringify({
      jsonrpc: '2.0',
      id: ++id,
      method: 'tools/call',
      params: { name: 'sync', arguments: { checkOnly: true } }
    });
    child.stdin.write(frame.padEnd(64 * 1024) + '\n');
    const status = await receive();
    assert.equal(status.id, id);
    assert.match(text(status.result), /^fresh/);
    fs.writeFileSync(path.join(root, 'Other.cs'), 'public class SavedByWatcher {}\n');
    const deadline = performance.now() + 15000;
    for (;;) {
      const located = await request('tools/call', {
        name: 'locate',
        arguments: { queries: ['SavedByWatcher'] }
      });
      if (!located.isError && /SavedByWatcher.*Other\.cs/.test(text(located))) break;
      assert.ok(performance.now() < deadline, 'MCP did not index the saved file');
      await delay(50);
    }
    fs.writeFileSync(
      path.join(root, 'Installed.cs'),
      'public class Installed { public int Lookup() => new Service().Value; }\n' +
        'class Entry { object Run(dynamic target) => target.Lookup(); }\n'
    );
    const updated = cli('sync', '--trusted', '--quiet');
    assert.equal(updated.workspaceId, indexed.workspaceId);
    assert.ok(updated.epoch > indexed.epoch);
    const checks = [
      ['locate', ['Installed'], { queries: ['Installed'] }, /Installed\.cs:1/],
      ['inspect', ['Installed'], { queries: ['Installed'] }, /Lookup/],
      [
        'inspect',
        ['Installed.Lookup'],
        { queries: ['Installed.Lookup'] },
        /\? dynamic Installed\.cs:2/
      ],
      [
        'relations',
        ['Installed.Lookup', '--edge-kind', 'member_access'],
        { symbol: 'Installed.Lookup', edgeKinds: ['member_access'] },
        /member_access Service\.Value/
      ],
      ['read', ['Service'], { targets: ['Service'] }, /=> 2/]
    ];
    for (const [name, query, args, pattern] of checks) {
      const result = cli(name, ...query, '--trusted');
      assert.equal(result.epoch, updated.epoch);
      assert.equal(result.truncated, false);
      assert.match(result.text, pattern);
      const payload = text(await request('tools/call', { name, arguments: args }));
      assert.equal(payload, result.text, 'Installed CLI and MCP differ for ' + name);
    }
    const context = cli('context-pack', 'Installed.Lookup', '--trusted');
    assert.ok(
      context.items.some((item) => item.kind === 'declaration' && item.text.includes('Lookup'))
    );
    assert.ok(context.items.some((item) => item.resolutionKind === 'HeuristicCandidate'));
    assert.ok(context.completeness.partialReasons.some((s) => s.includes('dynamicReferences')));
    const pack = await request('tools/call', {
      name: 'relations',
      arguments: { mode: 'context_pack', symbol: 'Installed.Lookup' }
    });
    const response = JSON.parse(text(pack));
    const spans = response.items.map((item) => item.evidenceSpan);
    for (const [i, item] of response.items.entries()) {
      const span = { ...spans[i] };
      for (const [index, field] of [
        ['fileIndex', 'filePath'],
        ['keyIndex', 'canonicalKey']
      ]) {
        if (!(index in span)) continue;
        const j = span[index];
        assert.ok(Number.isInteger(j) && j >= 0 && j < i);
        assert.equal(span.repo, spans[j].repo);
        assert.ok(!(field in span) && typeof spans[j][field] === 'string');
        span[field] = spans[j][field];
        delete span[index];
      }
      item.evidenceSpan = span;
    }
    assert.deepEqual(response, context);
    const snapshot = cli('snapshot', 'before', '--trusted');
    assert.equal(snapshot.snapshotId, updated.snapshotId);
    const comparison = await request('tools/call', {
      name: 'relations',
      arguments: { mode: 'diff', from: 'before' }
    });
    assert.deepEqual(JSON.parse(text(comparison)).changes, []);
    const policy = '.sharpdeps/policy.json';
    fs.writeFileSync(
      path.join(root, policy),
      JSON.stringify({ examples: { project: 'App.csproj', tfm: 'net11.0' } })
    );
    const findings = await request('tools/call', { name: 'check_docs', arguments: { policy } });
    assert.equal(findings.isError, true);
    const report = JSON.parse(findings.content[0].text);
    assert.equal(report.exitCode, 4);
    assert.ok(report.completeness.partialReasons.includes('code-incomplete'));
    const checked = cli('sync', '--check');
    assert.equal(checked.freshness, 'fresh');
    assert.equal(checked.snapshotId, updated.snapshotId);
    let loadedRss;
    if (process.platform === 'linux') {
      await request('tools/list', { _meta });
      loadedRss = await idleBytes(child.pid);
      const missing = send('tools/list', {});
      assert.equal((await receive(-32602)).id, missing);
      const resumed = await request('tools/call', {
        _meta,
        name: 'read',
        arguments: { targets: ['Service'] }
      });
      assert.match(text(resumed), /=> 2/);
    }
    const freshIdleRss = await verifyIdleHost(executable, root);
    return {
      sdk10: verifySdk10(executable, scratch, path.join(root, 'NuGet.Config')),
      initializeMs,
      toolsListMs,
      firstImpactMs,
      schemaBytes,
      cold,
      syncResult,
      concurrentReads: 20,
      crossRead: {
        fromMcpEpoch: indexed.epoch,
        fromCliEpoch: updated.epoch,
        tools: checks.map(([name]) => name)
      },
      freshIdleRss,
      loadedRss
    };
  } finally {
    child.stdin.end();
    const [code] = await exited;
    assert.equal(code, 0, Buffer.concat(diagnostics).toString());
  }
}

withTool(process.argv[2], process.argv[3], verify)
  .then((report) => {
    console.log(JSON.stringify(report, null, 2));
    assert.ok(report.toolsListMs <= 180, 'MCP initialization and tool listing exceeded 180 ms');
  })
  .catch((error) => {
    console.error(error);
    process.exitCode = 1;
  });
