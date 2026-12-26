import { listSessions, getSessionMessages } from '@anthropic-ai/claude-agent-sdk';
import { execFile } from 'node:child_process';
import { readdir, readFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import { basename, join } from 'node:path';
import { promisify } from 'node:util';

const run = promisify(execFile);
const LIVE_DIR = join(process.env.CLAUDE_CONFIG_DIR ?? join(homedir(), '.claude'), 'sessions');

export function pidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

// shortcut: undocumented file format and a reused pid looks alive, move to `claude agents --json` if it breaks.
export async function readLive(dir = LIVE_DIR) {
  const files = await readdir(dir).catch(() => []);
  const live = new Map();
  await Promise.all(files.filter(f => /^\d+\.json$/.test(f)).map(async f => {
    try {
      const s = JSON.parse(await readFile(join(dir, f), 'utf8'));
      if (!s.sessionId || !pidAlive(s.pid)) return;
      const entry = {
        status: ['busy', 'waiting'].includes(s.status) ? s.status : 'idle',
        waitingFor: typeof s.waitingFor === 'string' ? s.waitingFor : undefined,
        link: /^local_[\w-]+$/.test(s.hostSessionId ?? '') ? `claude://claude.ai/epitaxy/${s.hostSessionId}` : undefined,
        sdk: String(s.entrypoint).startsWith('sdk'), cwd: s.cwd, name: s.name, startedAt: s.startedAt,
      };
      live.set(s.sessionId, [...(live.get(s.sessionId) ?? []), entry]);
    } catch { /* half-written file: the next poll reads it */ }
  }));
  return live;
}

export function projectOf(cwd = '') {
  if (/[\\/]scratch-workspaces[\\/]/.test(cwd)) return { key: 'scratch', name: 'Scratch' };
  const path = cwd.replace(/[\\/]+$/, '');
  return { key: process.platform === 'win32' ? path.toLowerCase() : path, name: basename(path) || cwd || 'Unknown', path: cwd };
}

// Two programs must never write one session. Our own chats run through the SDK, so for those only other kinds count.
export const openElsewhere = (liveEntries = [], ours) => liveEntries.some(e => !ours || !e.sdk);

export function mergeSessions(saved, live, chats) {
  const rows = new Map();
  const add = (id, { archived, ...base }) => {
    const entries = live.get(id) ?? [];
    const chat = chats.get(id);
    const elsewhere = openElsewhere(entries, !!chat);
    const status = chat ? (chat.busy ? 'busy' : 'idle')
      : entries.find(e => e.status === 'waiting')?.status ?? entries.find(e => e.status === 'busy')?.status ?? 'idle';
    rows.set(id, {
      id, ...base, project: projectOf(base.cwd), status, elsewhere,
      waitingFor: chat ? undefined : entries.find(e => e.waitingFor)?.waitingFor,
      link: entries.find(e => e.link)?.link,
      pending: chat?.pending.size ?? 0,
      // Never hide a session that is working or waiting.
      archived: !!archived && status === 'idle' && !chat?.pending.size,
    });
  };
  for (const s of saved) {
    add(s.sessionId, { archived: s.archived, title: s.customTitle ?? s.summary ?? 'Untitled', cwd: s.cwd, branch: s.gitBranch, modified: s.lastModified });
  }
  // Brand-new sessions have no transcript yet.
  for (const [id, entries] of live) if (!rows.has(id)) add(id, { title: entries[0].name ?? 'New session', cwd: entries[0].cwd, modified: entries[0].startedAt ?? 0 });
  for (const [id, c] of chats) if (!rows.has(id)) add(id, { title: c.title, cwd: c.cwd, modified: c.startedAt });
  return [...rows.values()].sort((a, b) => b.modified - a.modified);
}

export async function snapshot(chats) {
  const [saved, live] = await Promise.all([listSessions(), readLive()]);
  return mergeSessions(saved, live, chats);
}

const MAX = 4000;
const cut = s => s.length > MAX ? `${s.slice(0, MAX)}\n… ${(s.length - MAX).toLocaleString('en')} more characters` : s;
const cutDeep = v => typeof v === 'string' ? cut(v)
  : Array.isArray(v) ? v.map(cutDeep)
  : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, cutDeep(x)])) : v;
const plain = c => typeof c === 'string' ? c : (c ?? []).map(b => b.type === 'text' ? b.text : `[${b.type}]`).join('\n');

// Raw transcript message -> the small shape the page draws. Returns null when nothing is worth showing.
export function slim(m) {
  if (m.parent_tool_use_id) return null;
  const content = m.message?.content;
  const list = typeof content === 'string' ? [{ type: 'text', text: content }] : content ?? [];
  const blocks = [];
  for (const b of list) {
    if (b.type === 'text') {
      let text = b.text;
      if (m.type === 'user') text = text.replace(/<system-reminder>[\s\S]*?<\/system-reminder>/g, '')
        .replace(/<command-(?:message|contents)>[\s\S]*?<\/command-(?:message|contents)>/g, '')
        .replace(/<\/?(?:command-name|command-args|local-command-stdout)>/g, ' ');
      text = text.trim();
      const notice = m.type === 'user' && (/^<task-notification>[\s\S]*?<summary>([\s\S]*?)<\/summary>/.exec(text)?.[1] ?? (text.startsWith('Base directory for this skill:') ? 'Skill instructions loaded' : null));
      if (notice) blocks.push({ t: 'note', text: notice });
      else if (text) blocks.push({ t: 'text', text });
    } else if (b.type === 'tool_use') blocks.push({ t: 'tool', id: b.id, name: b.name, input: cutDeep(b.input ?? {}) });
    else if (b.type === 'tool_result') blocks.push({ t: 'result', id: b.tool_use_id, text: cut(plain(b.content)), error: !!b.is_error });
    else if (b.type === 'image') blocks.push({ t: 'image' });
  }
  return blocks.length ? { uuid: m.uuid, role: m.type, blocks } : null;
}

export async function transcript(id, before, size = 80) {
  const all = (await getSessionMessages(id)).map(slim).filter(Boolean);
  const end = Math.min(before ?? all.length, all.length);
  const start = Math.max(0, end - size);
  return { messages: all.slice(start, end), start, total: all.length };
}

const gitCache = new Map();
export function gitInfo(cwd) {
  const hit = gitCache.get(cwd);
  if (hit && Date.now() - hit.at < 30_000) return hit.value;
  // No optional locks: a running session may be using the same index.
  const value = run('git', ['--no-optional-locks', '-c', 'core.fsmonitor=false', 'status', '--porcelain=v2', '--branch'], { cwd, timeout: 10_000, windowsHide: true, maxBuffer: 16e6 })
    .then(({ stdout }) => {
      const lines = stdout.split('\n').filter(Boolean);
      return { branch: lines.find(l => l.startsWith('# branch.head '))?.slice(14), changes: lines.filter(l => !l.startsWith('#')).length };
    }).catch(() => null);
  gitCache.set(cwd, { at: Date.now(), value });
  return value;
}
