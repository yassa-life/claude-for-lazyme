import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, test } from 'node:test';
import { Chats, cleanEnv } from './chat.js';
import { changeOf, diffLines } from './public/diff.js';
import { groupOf } from './public/group.js';
import { createApp } from './server.js';
import { mergeSessions, projectOf, readLive, slim } from './sessions.js';

const ID = '11111111-1111-4111-8111-111111111111';
const saved = (over = {}) => ({ sessionId: ID, summary: 'One', cwd: process.cwd(), lastModified: 100, ...over });

describe('status', { concurrency: true }, () => {
  test('groups in priority order', () => {
    assert.equal(groupOf({ pending: 1, status: 'busy', modified: 5 }, 0), 'needs');
    assert.equal(groupOf({ pending: 0, status: 'waiting', modified: 5 }, 0), 'needs');
    assert.equal(groupOf({ pending: 0, status: 'busy', modified: 5 }, 0), 'running');
    assert.equal(groupOf({ pending: 0, status: 'idle', modified: 5 }, 4), 'finished');
    assert.equal(groupOf({ pending: 0, status: 'idle', modified: 5 }, 5), 'idle');
  });

  test('live files: dead pid, missing fields, bad JSON and bad links are safe', async () => {
    const dir = await mkdtemp(join(tmpdir(), 'deck-'));
    try {
      await Promise.all([
        writeFile(join(dir, '1.json'), JSON.stringify({ pid: process.pid, sessionId: 'alive', status: 'waiting', waitingFor: 'permission prompt', hostSessionId: 'local_ab-1' })),
        writeFile(join(dir, '2.json'), JSON.stringify({ pid: 2 ** 30, sessionId: 'dead', status: 'busy' })),
        writeFile(join(dir, '3.json'), JSON.stringify({ pid: process.pid, sessionId: 'bare', hostSessionId: 'x" onclick=1' })),
        writeFile(join(dir, '4.json'), '{"pid":'),
        writeFile(join(dir, '5.secret.key'), 'nope'),
      ]);
      const live = await readLive(dir);
      assert.deepEqual([...live.keys()].sort(), ['alive', 'bare']);
      assert.equal(live.get('alive')[0].status, 'waiting');
      assert.equal(live.get('alive')[0].link, 'claude://claude.ai/epitaxy/local_ab-1');
      assert.equal(live.get('bare')[0].status, 'idle');
      assert.equal(live.get('bare')[0].link, undefined);
    } finally { await rm(dir, { recursive: true }); }
    assert.equal((await readLive(join(dir, 'gone'))).size, 0);
  });

  test('merge flags archived, marks foreign live sessions, and trusts our own state', () => {
    const live = new Map([[ID, [{ status: 'busy' }]]]);
    const archived = (l, c = new Map()) => mergeSessions([saved({ archived: true })], l, c)[0].archived;
    assert.equal(archived(new Map()), true);
    assert.equal(archived(live), false);
    assert.equal(archived(new Map(), new Map([[ID, { busy: false, pending: new Map([['r', {}]]) }]])), false);
    const [foreign] = mergeSessions([saved()], live, new Map());
    assert.deepEqual([foreign.status, foreign.elsewhere], ['busy', true]);
    const chats = new Map([[ID, { busy: false, pending: new Map([['r', {}]]) }]]);
    const own = new Map([[ID, [{ status: 'busy', sdk: true }]]]);
    const [ours] = mergeSessions([saved()], own, chats);
    assert.deepEqual([ours.status, ours.elsewhere, ours.pending], ['idle', false, 1]);
    // The desktop app opened a session that is already running here.
    assert.equal(mergeSessions([saved()], live, chats)[0].elsewhere, true);
    assert.equal(mergeSessions([saved()], own, new Map())[0].elsewhere, true);
  });

  test('scratch folders share one project; trailing slashes do not split one', () => {
    assert.equal(projectOf('C:\\x\\scratch-workspaces\\a\\b').key, 'scratch');
    assert.equal(projectOf('/x/app/').key, projectOf('/x/app').key);
  });

  test('slim drops reminders and subagent chatter and shortens long results', () => {
    assert.equal(slim({ type: 'user', message: { content: '<system-reminder>x</system-reminder>' } }), null);
    assert.equal(slim({ type: 'assistant', parent_tool_use_id: 'a', message: { content: 'hi' } }), null);
    const [b] = slim({ type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: 'a', content: 'y'.repeat(9000) }] } }).blocks;
    assert.ok(b.text.length < 4100);
    assert.deepEqual(slim({ type: 'user', message: { content: '<task-notification>\n<summary>Build done</summary>\n</task-notification>' } }).blocks, [{ t: 'note', text: 'Build done' }]);
  });
});

describe('file comparison', { concurrency: true }, () => {
  const show = (a, b) => diffLines(a, b).map(([m, s]) => m + s);
  test('marks only the lines that changed', () => {
    assert.deepEqual(show('a\nb\nc', 'a\nB\nnew\nc'), [' a', '-b', '+B', '+new', ' c']);
    assert.deepEqual(show('a\nb\nc\nd', 'b\nx\nd'), ['-a', ' b', '-c', '+x', ' d']);
    assert.deepEqual(show('same\nsame', 'same'), [' same', '-same']);
    assert.deepEqual(show('', 'x'), ['+x']);
  });

  test('both sides can always be rebuilt, including very large edits', () => {
    const line = i => String((i * 7919) % 13);
    for (const [n, m] of [[0, 5], [40, 55], [1200, 1100]]) {
      const a = Array.from({ length: n }, (_, i) => line(i)).join('\n'), b = Array.from({ length: m }, (_, i) => line(i * 3 + 1)).join('\n');
      const d = diffLines(a, b);
      assert.equal(d.filter(([k]) => k !== '+').map(([, s]) => s).join('\n'), a);
      assert.equal(d.filter(([k]) => k !== '-').map(([, s]) => s).join('\n'), b);
    }
  });

  test('only file edits get a comparison', () => {
    assert.equal(changeOf('Bash', { command: 'ls' }), null);
    assert.equal(changeOf('Edit', { file_path: 'x' }), null);
    assert.deepEqual(changeOf('Write', { file_path: 'x', content: 'a\n' }).lines, [['+', 'a']]);
  });
});

function fakeQuery(script) {
  return ({ prompt, options }) => {
    const out = [];
    let wake;
    let ended = false;
    const push = m => { out.push(m); wake?.(); };
    script?.({ prompt, options, push });
    return {
      async* [Symbol.asyncIterator]() { for (;;) { while (out.length) yield out.shift(); if (ended) return; await new Promise(r => { wake = r; }); } },
      supportedModels: async () => [], supportedCommands: async () => [], interrupt: async () => {}, setPermissionMode: async () => {},
      close() { ended = true; wake?.(); },
    };
  };
}
const until = async f => { for (let i = 0; i < 200; i++) { if (f()) return; await new Promise(r => setTimeout(r, 5)); } assert.fail('timed out'); };

describe('chat', { concurrency: true }, () => {
  test('refuses a session that is live elsewhere, and renaming it', async () => {
    let started = 0;
    const chats = new Chats(() => {}, { live: async () => new Map([[ID, [{ status: 'idle' }]]]), startQuery: () => { started++; } });
    await assert.rejects(chats.send({ id: ID, cwd: '.', text: 'hi' }), /another Claude window/);
    await assert.rejects(chats.rename(ID, 'x'), /another Claude window/);
    assert.equal(started, 0);
  });

  test('approval waits, passes suggestions only for always, and cannot be answered twice', async () => {
    const results = [];
    const startQuery = fakeQuery(async ({ prompt, options, push }) => {
      for await (const _ of prompt) {
        const suggestions = [{ type: 'addRules', behavior: 'allow', destination: 'session', rules: [{ toolName: 'Bash', ruleContent: 'ls' }] }];
        results.push(await options.canUseTool('Bash', { command: 'ls' }, { suggestions }));
        results.push(await options.canUseTool('Bash', { command: 'rm' }, { suggestions, suppressAlwaysAllowRule: true }));
        results.push(await options.canUseTool('AskUserQuestion', { questions: [] }, {}));
        push({ type: 'result', subtype: 'success', is_error: false });
      }
    });
    const chats = new Chats(() => {}, { live: async () => new Map(), startQuery });
    const { id } = await chats.send({ cwd: '.', text: 'hi' });
    const next = async () => { await until(() => chats.info(id).pending.length === 1); return chats.info(id).pending[0]; };

    assert.equal(chats.get(id).recent[0].blocks[0].text, 'hi');
    let p = await next();
    assert.deepEqual(p.always, ['allow Bash(ls) in this session']);
    chats.answer({ id, requestId: p.requestId, allow: true, always: true });
    assert.throws(() => chats.answer({ id, requestId: p.requestId, allow: true }), /no longer waiting/);
    p = await next();
    assert.equal(p.always, undefined);
    chats.answer({ id, requestId: p.requestId, allow: false, note: 'no' });
    p = await next();
    chats.answer({ id, requestId: p.requestId, allow: true, answers: { q: 'a' } });
    await until(() => !chats.info(id).busy);

    assert.equal(results[0].updatedPermissions.length, 1);
    assert.deepEqual(results[1], { behavior: 'deny', message: 'no' });
    assert.deepEqual(results[2].updatedInput, { questions: [], answers: { q: 'a' } });
    chats.closeAll();
    await until(() => chats.size === 0);
  });

  test('closing a chat denies what was waiting', async () => {
    let result;
    const startQuery = fakeQuery(async ({ options }) => { result = await options.canUseTool('Bash', {}, {}); });
    const chats = new Chats(() => {}, { live: async () => new Map(), startQuery });
    const { id } = await chats.send({ cwd: '.', text: 'hi' });
    chats.close(id);
    await until(() => result);
    assert.equal(result.behavior, 'deny');
  });

  test('does not inherit a parent Claude session', () => {
    assert.deepEqual(cleanEnv({ CLAUDECODE: '1', CLAUDE_CODE_X: 'a', ANTHROPIC_BASE_URL: 'b', PATH: 'p' }), { PATH: 'p' });
    assert.deepEqual(cleanEnv({ ANTHROPIC_API_KEY: 'k' }), { ANTHROPIC_API_KEY: 'k' });
  });
});

describe('server guard', () => {
  const token = 'ab'.repeat(32);
  const port = 43917;
  const cookie = `deck=${token}`;
  const good = { host: `127.0.0.1:${port}`, cookie };
  const call = (path, { method = 'GET', headers = {}, body } = {}) => new Promise((ok, no) => {
    const req = http.request({ host: '127.0.0.1', port, path, method, headers }, res => { let d = ''; res.on('data', c => { d += c; }); res.on('end', () => ok({ code: res.statusCode, headers: res.headers, body: d })); });
    req.on('error', no); req.end(body);
  });

  test('blocks other hosts, origins and missing tokens; validates folders', async () => {
    const { server, refresh } = createApp({ token, port, take: async () => [{ id: ID, cwd: process.cwd(), title: 'One', status: 'busy' }] });
    await new Promise(r => server.listen(port, '127.0.0.1', r));
    try {
      await refresh();
      const origin = `http://127.0.0.1:${port}`;
      const post = (path, body, headers = { ...good, origin }) => call(path, { method: 'POST', headers, body: JSON.stringify(body) });
      const codes = await Promise.all([
        call('/', { headers: good }),
        call('/', { headers: { host: good.host } }),
        call('/', { headers: { ...good, cookie: 'deck=00' } }),
        call('/', { headers: { ...good, host: `evil.test:${port}` } }),
        call('/api/chat?id=' + ID, { headers: { ...good, origin: 'http://127.0.0.1:3000' } }),
        post('/api/stop', { id: ID }, { ...good, origin: 'http://evil.test' }),
        post('/api/stop', { id: ID }, good),
        call(`/?t=${token}`, { headers: { host: `evil.test:${port}` } }),
        call('/.token', { headers: good }),
        call('/../server.js', { headers: good }),
      ]);
      assert.deepEqual(codes.map(c => c.code), [200, 403, 403, 403, 403, 403, 403, 403, 404, 404]);
      assert.match(codes[0].headers['content-security-policy'], /script-src 'self'/);

      const login = await call(`/?t=${token}`, { headers: { host: good.host } });
      assert.equal(login.code, 303);
      assert.match(login.headers['set-cookie'][0], /HttpOnly; SameSite=Strict/);

      const bad = await Promise.all([
        post('/api/open-folder', { dir: tmpdir() }),
        post('/api/send', { cwd: 'relative', text: 'x' }),
        post('/api/send', { cwd: join(tmpdir(), 'no-such-folder-here'), text: 'x' }),
        post('/api/mode', { id: ID, mode: 'bypassPermissions' }),
        post('/api/send', { id: ID, text: '', images: [{ type: 'image/svg+xml', data: 'AAAA' }] }),
        post('/api/answer', { id: 'x' }),
        post('/api/archive', { id: ID, archived: true }),
      ]);
      assert.deepEqual(bad.map(b => b.code), [400, 400, 400, 400, 400, 400, 400]);
      const trust = await post('/api/send', { cwd: tmpdir(), text: 'x' });
      assert.ok(JSON.parse(trust.body).needsTrust);
      const chat = await call('/api/chat?id=' + ID, { headers: good });
      assert.deepEqual(JSON.parse(chat.body), { id: ID, open: false, busy: false, ready: false, partial: '', pending: [], recent: [] });
    } finally { server.closeAllConnections(); await new Promise(r => server.close(r)); }
  });
});
