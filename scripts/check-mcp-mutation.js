const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync, spawn } = require('node:child_process');
const { once } = require('node:events');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');
const { withTool } = require('./check-release');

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

async function verifyBlockedWorkerExit(executable, cwd) {
  const host = spawn(executable, ['mcp'], { cwd, timeout: 15000 });
  const closed = once(host, 'close', { signal: AbortSignal.timeout(15000) });
  let worker;
  try {
    host.stdin.write('{"jsonrpc":"2.0","method":"tools/list","id":1}\n');
    await once(host.stdout, 'data', { signal: AbortSignal.timeout(10000) });
    const pids = children(host.pid);
    assert.equal(pids.length, 1);
    assert.equal(fs.realpathSync(`/proc/${pids[0]}/exe`), fs.realpathSync(executable));
    assert.ok(process.kill(pids[0], 'SIGSTOP'));
    worker = pids[0];
    assert.ok(host.kill('SIGKILL'));
    await closed;
    worker = undefined;
  } finally {
    if (!host.killed) host.kill('SIGKILL');
    if (worker && fs.existsSync(`/proc/${worker}/exe`)) {
      assert.equal(fs.realpathSync(`/proc/${worker}/exe`), fs.realpathSync(executable));
      process.kill(worker, 'SIGCONT');
    }
  }
}

async function verify(executable, scratch) {
  const root = path.join(scratch, 'workspace');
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
  const start = performance.now();
  const child = spawn(executable, ['mcp', '--trusted', '--allow-mutations'], {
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
      ['locate', 'inspect', 'relations', 'read', 'check_docs', 'sync']
    );
    const schemaBytes =
      Buffer.byteLength(JSON.stringify(listing)) + Buffer.byteLength(initialized.instructions);
    assert.ok(schemaBytes <= 5000);
    const cold = text(await request('tools/call', { name: 'sync', arguments: {} }));
    assert.match(cold, /tier2-full/);
    const baseline = text(
      await request('tools/call', { name: 'locate', arguments: { queries: ['Service'] } })
    );
    assert.match(baseline, /Service\.cs:1/);
    fs.writeFileSync(
      path.join(root, 'Service.cs'),
      'public class Service { public int Value => 2; }\n'
    );
    const stale = await request('tools/call', {
      name: 'read',
      arguments: { targets: ['Service'] }
    });
    assert.ok(stale.isError);
    assert.match(stale.content[0].text, /SOURCE_CHANGED/);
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
    assert.match(syncResult, /tier1a-local/);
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
    let idleRss;
    if (process.platform === 'linux') {
      const _meta = {
        'io.modelcontextprotocol/protocolVersion': '2026-07-28',
        'io.modelcontextprotocol/clientCapabilities': {}
      };
      await request('tools/list', { _meta });
      idleRss = await idleBytes(child.pid);
      const missing = send('tools/list', {});
      assert.equal((await receive(-32602)).id, missing);
      const resumed = await request('tools/call', {
        _meta,
        name: 'read',
        arguments: { targets: ['Service'] }
      });
      assert.match(text(resumed), /=> 2/);
      assert.ok(idleRss <= 40000000, `MCP idle RSS: ${idleRss} bytes`);
      await verifyBlockedWorkerExit(executable, root);
    }
    return {
      initializeMs,
      toolsListMs,
      schemaBytes,
      cold,
      syncResult,
      concurrentReads: 20,
      idleRss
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
