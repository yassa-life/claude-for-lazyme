import { archiveSession, unarchiveSession } from '@anthropic-ai/claude-agent-sdk';
import { execFile, spawn } from 'node:child_process';
import { randomBytes, timingSafeEqual } from 'node:crypto';
import { existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import http from 'node:http';
import { createRequire } from 'node:module';
import { extname, isAbsolute, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Chats, cleanEnv, MODES, UserError } from './chat.js';
import { gitInfo, projectOf, snapshot, transcript } from './sessions.js';

const ROOT = fileURLToPath(new URL('.', import.meta.url));
const HOST = '127.0.0.1';
const MAX_BODY = 30e6;
const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const IMAGE = /^image\/(png|jpeg|gif|webp)$/;

const FILES = {
  '/': 'public/index.html', '/app.js': 'public/app.js', '/group.js': 'public/group.js', '/diff.js': 'public/diff.js', '/style.css': 'public/style.css', '/tokens.css': 'public/tokens.css',
  '/marked.js': 'node_modules/marked/lib/marked.esm.js', '/purify.js': 'node_modules/dompurify/dist/purify.es.mjs',
};
const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.mjs': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8' };
const HEADERS = {
  'content-security-policy': "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
  'x-content-type-options': 'nosniff', 'referrer-policy': 'no-referrer', 'cache-control': 'no-store',
};

const same = (a, b) => { const x = Buffer.from(a ?? ''), y = Buffer.from(b); return x.length === y.length && timingSafeEqual(x, y); };

// This server can run commands on the machine, so other sites and other local apps must not reach it.
export function allowed(req, origin, token) {
  if (req.headers.host !== new URL(origin).host) return false;
  if (req.headers.origin ? req.headers.origin !== origin : req.method !== 'GET') return false;
  const cookie = /(?:^|;\s*)deck=([0-9a-f]+)/.exec(req.headers.cookie ?? '')?.[1];
  return same(cookie, token);
}

async function readJson(req) {
  const chunks = [];
  let size = 0;
  for await (const c of req) {
    size += c.length;
    if (size > MAX_BODY) throw new UserError('That message is too large. Try smaller images.');
    chunks.push(c);
  }
  try {
    const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (body && typeof body === 'object' && !Array.isArray(body)) return body;
  } catch { /* reported below */ }
  throw new UserError('Bad request.');
}

function authStatus() {
  return new Promise(done => execFile('claude', ['auth', 'status'], { env: cleanEnv(), timeout: 20_000, windowsHide: true }, (err, stdout) => {
    try { done({ loggedIn: !!JSON.parse(stdout).loggedIn }); } catch { done({ loggedIn: null, missing: err?.code === 'ENOENT' }); }
  }));
}

export function createApp({ token, port, take = snapshot, chatOptions } = {}) {
  const origin = `http://${HOST}:${port}`;
  const streams = new Set();
  let rows = [];
  let last = '';

  const write = (res, event, data) => res.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
  const emit = (event, data) => {
    for (const res of streams) write(res, event, data);
    if (event === 'chat') refresh();
  };
  const chats = new Chats(emit, chatOptions);

  let running = null, again = false;
  function refresh() {
    if (running) { again = true; return running; }
    running = (async () => {
      do {
        again = false;
        rows = await take(chats);
        const next = JSON.stringify(rows);
        if (next !== last) { last = next; for (const res of streams) write(res, 'sessions', rows); }
      } while (again);
    })().catch(e => console.error('Could not read sessions:', e.message)).finally(() => { running = null; });
    return running;
  }

  const id = v => { if (!UUID.test(v ?? '')) throw new UserError('Unknown session.'); return v; };
  const row = v => rows.find(r => r.id === id(v)) ?? (() => { throw new UserError('Unknown session.'); })();
  const knownFolder = v => rows.find(r => r.cwd && projectOf(r.cwd).key === projectOf(v).key)?.cwd;
  const text = (v, max) => { if (typeof v !== 'string' || v.length > max) throw new UserError('Bad request.'); return v; };
  const mode = v => { if (!MODES.includes(v)) throw new UserError('Unknown permission mode.'); return v; };

  const GET = {
    '/api/messages': q => transcript(row(q.get('id')).id, q.has('before') ? Math.max(0, Number(q.get('before')) || 0) : undefined),
    '/api/chat': q => ({ ...chats.info(id(q.get('id'))), recent: chats.get(q.get('id'))?.recent ?? [] }),
    '/api/git': q => { const dir = knownFolder(q.get('dir') ?? ''); return dir && existsSync(dir) ? gitInfo(dir) : null; },
    '/api/auth': authStatus,
  };

  const POST = {
    async '/api/send'(b) {
      const images = Array.isArray(b.images) ? b.images.slice(0, 10) : [];
      if (!images.every(i => IMAGE.test(i?.type) && /^[A-Za-z0-9+/]+=*$/.test(i?.data ?? ''))) throw new UserError('Only PNG, JPEG, GIF and WebP images can be attached.');
      const message = { text: text(b.text ?? '', 1e6).trim(), images, model: b.model ? text(b.model, 100) : undefined, mode: b.mode ? mode(b.mode) : undefined };
      if (!message.text && !images.length) throw new UserError('Write a message first.');
      if (b.id) {
        const { id, cwd } = row(b.id);
        if (!cwd || !existsSync(cwd)) throw new UserError(`The folder for this session no longer exists: ${cwd}`);
        return chats.send({ ...message, id, cwd });
      }
      const cwd = resolve(text(b.cwd ?? '', 1000));
      if (!b.cwd || !isAbsolute(b.cwd) || !existsSync(cwd) || !statSync(cwd).isDirectory()) throw new UserError('That folder does not exist. Use a full path, such as D:\\projects\\my-app.');
      if (!knownFolder(cwd) && b.trust !== true) return { needsTrust: cwd };
      const made = await chats.send({ ...message, cwd });
      await refresh();
      return made;
    },
    '/api/answer': b => {
      const answers = b.answers && typeof b.answers === 'object' ? Object.fromEntries(Object.entries(b.answers).map(([k, v]) => [k, String(v)])) : undefined;
      chats.answer({ id: id(b.id), requestId: b.requestId, allow: b.allow === true, always: b.always === true, note: b.note ? text(b.note, 1e5) : '', answers });
    },
    '/api/stop': b => chats.stop(id(b.id)),
    '/api/model': b => chats.setModel(id(b.id), text(b.model, 100)),
    '/api/mode': b => chats.setMode(id(b.id), mode(b.mode)),
    async '/api/rename'(b) {
      const title = text(b.title, 200).trim();
      if (!title) throw new UserError('Write a name first.');
      await chats.rename(row(b.id).id, title);
      await refresh();
    },
    async '/api/archive'(b) {
      const r = row(b.id);
      if (b.archived === true && (r.status !== 'idle' || r.pending)) throw new UserError('This session is still working. Archive it when it has finished.');
      await (b.archived === true ? archiveSession : unarchiveSession)(r.id);
      await refresh();
    },
    async '/api/fork'(b) {
      const r = row(b.id);
      const made = await chats.fork(r.id, `${r.title} (copy)`);
      await refresh();
      return made;
    },
    '/api/open-folder'(b) {
      const dir = knownFolder(text(b.dir, 1000));
      if (!dir || !existsSync(dir)) throw new UserError('That folder no longer exists.');
      if (process.platform === 'win32') spawn('explorer.exe', [`"${dir}"`], { windowsVerbatimArguments: true, detached: true, stdio: 'ignore' }).unref();
      else spawn(process.platform === 'darwin' ? 'open' : 'xdg-open', [dir], { detached: true, stdio: 'ignore' }).unref();
    },
  };

  const server = http.createServer(async (req, res) => {
    const reply = (code, body, type = 'application/json') => { res.writeHead(code, { ...HEADERS, 'content-type': type }); res.end(type === 'application/json' ? JSON.stringify(body ?? {}) : body); };
    try {
      const url = new URL(req.url, origin);
      if (req.method === 'GET' && url.pathname === '/' && req.headers.host === new URL(origin).host && same(url.searchParams.get('t'), token)) {
        res.writeHead(303, { ...HEADERS, location: '/', 'set-cookie': `deck=${token}; HttpOnly; SameSite=Strict; Path=/; Max-Age=31536000` });
        return res.end();
      }
      if (!allowed(req, origin, token)) return reply(403, 'Not allowed. Open Claude Deck with start.cmd.', 'text/plain; charset=utf-8');

      if (req.method === 'GET' && url.pathname === '/api/events') {
        res.writeHead(200, { ...HEADERS, 'content-type': 'text/event-stream' });
        streams.add(res);
        res.on('close', () => streams.delete(res));
        await refresh();
        return write(res, 'sessions', rows);
      }
      if (req.method === 'GET' && Object.hasOwn(FILES, url.pathname)) return reply(200, await readFile(join(ROOT, FILES[url.pathname])), TYPES[extname(FILES[url.pathname])]);
      const table = { GET, POST }[req.method] ?? {};
      if (!Object.hasOwn(table, url.pathname)) return reply(404, { error: 'Not found.' });
      return reply(200, await table[url.pathname](req.method === 'GET' ? url.searchParams : await readJson(req)));
    } catch (e) {
      if (!(e instanceof UserError)) console.error(e);
      if (!res.headersSent) reply(e instanceof UserError ? 400 : 500, { error: e.message });
      else res.end();
    }
  });

  const timer = setInterval(() => { if (streams.size) refresh(); }, 2000);
  server.on('close', () => { clearInterval(timer); chats.closeAll(); });
  return { server, chats, refresh, origin };
}

// Windows may scan the 300 MB engine for over a minute on first launch, freezing whoever starts it. Let cmd wait instead.
function warmEngine() {
  if (process.platform !== 'win32') return;
  try {
    const exe = createRequire(import.meta.url).resolve(`@anthropic-ai/claude-agent-sdk-win32-${process.arch}/claude.exe`);
    execFile('cmd', ['/d', '/c', exe, '--version'], { env: cleanEnv(), windowsHide: true }, () => {});
  } catch { /* the first chat reports a missing engine */ }
}

function openWindow(url) {
  if (process.platform === 'win32') spawn('cmd', ['/c', 'start', '', 'msedge', `--app=${url}`], { stdio: 'ignore', windowsHide: true });
  else spawn(process.platform === 'darwin' ? 'open' : 'xdg-open', [url], { stdio: 'ignore' });
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const port = Number(process.env.PORT) || 4317;
  const file = join(ROOT, '.token');
  // Kept between starts so an open window reconnects after a restart.
  if (!existsSync(file)) writeFileSync(file, randomBytes(32).toString('hex'), { mode: 0o600 });
  const token = readFileSync(file, 'utf8').trim();
  const { server, chats, origin } = createApp({ token, port });
  const url = `${origin}/?t=${token}`;
  const open = process.argv.includes('--open');
  server.on('error', e => {
    if (e.code !== 'EADDRINUSE') throw e;
    console.log(`Port ${port} is in use, so Claude Deck is probably already running.`);
    if (open) openWindow(url);
    process.exitCode = 1;
  });
  server.listen(port, HOST, () => {
    console.log(`Claude Deck is running at ${origin}`);
    warmEngine();
    if (open) openWindow(url); else console.log('Start it with --open, or use start.cmd, to open the window.');
  });
  for (const s of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(s, () => { chats.closeAll(); process.exit(0); });
}
