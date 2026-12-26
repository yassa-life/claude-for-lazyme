import { query, forkSession, renameSession } from '@anthropic-ai/claude-agent-sdk';
import { randomUUID } from 'node:crypto';
import { openElsewhere, readLive, slim } from './sessions.js';

const IDLE_CLOSE_MS = 10 * 60_000;
export const MODES = ['default', 'acceptEdits', 'plan', 'auto'];

export class UserError extends Error {}

// Started from inside a Claude session, this process would inherit that session's private login and sockets.
export function cleanEnv(env = process.env) {
  if (!env.CLAUDECODE) return { ...env };
  return Object.fromEntries(Object.entries(env).filter(([k]) => k === 'CLAUDE_CONFIG_DIR' || !/^(CLAUDE|ANTHROPIC)/.test(k)));
}

export function describeSuggestion(u) {
  const where = { session: 'this session', localSettings: 'this project', projectSettings: 'this project (shared settings)', userSettings: 'all projects' }[u.destination] ?? u.destination;
  if (u.rules) return `${u.behavior} ${u.rules.map(r => r.ruleContent ? `${r.toolName}(${r.ruleContent})` : r.toolName).join(', ')} in ${where}`;
  if (u.directories) return `${u.type === 'removeDirectories' ? 'remove' : 'allow'} folder ${u.directories.join(', ')} in ${where}`;
  if (u.mode) return `switch to ${u.mode} mode`;
  return u.type;
}

export class Chats extends Map {
  constructor(emit, { live = readLive, startQuery = query } = {}) {
    super();
    Object.assign(this, { emit, live, startQuery });
  }

  info(id) {
    const c = this.get(id);
    return {
      id, open: !!c, busy: !!c?.busy, ready: !!c?.ready, model: c?.model, mode: c?.mode, partial: c?.partial ?? '',
      pending: c ? [...c.pending.values()].map(p => p.view) : [],
    };
  }

  // The transcript file lags behind the live chat, so a page opening mid-turn needs these too.
  message(id, c, message) {
    c.recent = [...c.recent.slice(-49), message];
    this.emit('message', { id, message });
  }

  changed(id) { this.emit('chat', this.info(id)); }

  async send({ id, cwd, text, images = [], model, mode }) {
    const isNew = !id;
    id ??= randomUUID();
    if (openElsewhere((await this.live()).get(id), this.has(id))) throw new UserError('This session is open in another Claude window. Continue it there, or continue as a copy here.');
    const c = this.get(id) ?? this.start(id, { isNew, cwd, model, mode, title: text.slice(0, 80) || 'New session' });
    const content = [
      ...images.map(i => ({ type: 'image', source: { type: 'base64', media_type: i.type, data: i.data } })),
      ...(text ? [{ type: 'text', text }] : []),
    ];
    const uuid = randomUUID();
    c.busy = true;
    clearTimeout(c.timer);
    c.push({ type: 'user', uuid, message: { role: 'user', content }, parent_tool_use_id: null });
    this.message(id, c, slim({ type: 'user', uuid, message: { content } }));
    this.changed(id);
    return { id };
  }

  start(id, { isNew, cwd, model, mode, title }) {
    const queue = [];
    let wake;
    const c = { cwd, title, model, mode, busy: false, partial: '', recent: [], pending: new Map(), startedAt: Date.now(), push: m => { queue.push(m); wake?.(); } };
    async function* input() {
      for (;;) {
        while (queue.length) yield queue.shift();
        await new Promise(r => { wake = r; });
      }
    }
    let stderr = '';
    c.q = this.startQuery({
      prompt: input(),
      options: {
        cwd, env: cleanEnv(), includePartialMessages: true,
        ...(isNew ? { sessionId: id } : { resume: id }),
        ...(model ? { model } : {}), ...(mode ? { permissionMode: mode } : {}),
        systemPrompt: { type: 'preset', preset: 'claude_code' },
        canUseTool: (name, toolInput, opts) => this.ask(id, c, name, toolInput, opts),
        stderr: d => { stderr = (stderr + d).slice(-2000); },
      },
    });
    this.set(id, c);
    this.pump(id, c, () => stderr);
    return c;
  }

  async pump(id, c, stderr) {
    try {
      this.describe(c).catch(() => {});
      for await (const m of c.q) this.handle(id, c, m);
    } catch (e) {
      if (!c.closed) this.emit('note', { id, error: true, text: `Claude stopped: ${e.message}${stderr() ? `\n${stderr()}` : ''}` });
    } finally {
      clearTimeout(c.timer);
      for (const p of c.pending.values()) p.finish({ behavior: 'deny', message: 'The session ended.' });
      if (this.get(id) === c) { this.delete(id); this.changed(id); }
    }
  }

  async describe(c) {
    const [models, commands] = await Promise.all([c.q.supportedModels(), c.q.supportedCommands()]);
    this.emit('catalog', {
      models: models.map(m => ({ value: m.value, name: m.displayName })),
      commands: commands.map(x => ({ name: x.name, description: x.description, hint: x.argumentHint })),
    });
  }

  handle(id, c, m) {
    if (m.type === 'stream_event') {
      if (m.parent_tool_use_id) return;
      if (m.event.type === 'content_block_delta' && m.event.delta.type === 'text_delta') {
        c.partial += m.event.delta.text;
        this.emit('delta', { id, text: m.event.delta.text });
      }
      return;
    }
    if (m.type === 'assistant' || m.type === 'user') {
      if (m.isReplay || m.isSynthetic) return;
      const message = slim(m);
      if (!message) return;
      if (message.role === 'assistant' && message.blocks.some(b => b.t === 'text')) c.partial = '';
      this.message(id, c, message);
      return;
    }
    if (m.type === 'result') {
      c.busy = false;
      c.partial = '';
      // Without `errors`, the reason already arrived as a normal message.
      if (m.is_error && m.errors) this.emit('note', { id, error: true, text: m.errors.join('\n') || 'Claude could not finish this turn.' });
      this.idle(id, c);
      this.changed(id);
      return;
    }
    if (m.type !== 'system') return;
    if (m.subtype === 'init') { c.ready = true; c.model = m.model; c.mode = m.permissionMode; this.changed(id); }
    else if (m.subtype === 'status' && m.permissionMode) { c.mode = m.permissionMode; this.changed(id); }
    else if (m.subtype === 'local_command_output') this.emit('note', { id, text: m.content });
    else if (m.subtype === 'compact_boundary') this.emit('note', { id, text: 'Earlier messages were summarised to free up space.' });
  }

  idle(id, c) {
    clearTimeout(c.timer);
    c.timer = setTimeout(() => this.close(id), IDLE_CLOSE_MS);
    c.timer.unref();
  }

  ask(id, c, name, input, opts) {
    return new Promise(resolve => {
      const requestId = randomUUID();
      const finish = result => {
        if (!c.pending.delete(requestId)) return;
        resolve(result);
        this.changed(id);
      };
      const always = !opts.suppressAlwaysAllowRule && opts.suggestions?.length ? opts.suggestions : null;
      c.pending.set(requestId, {
        finish, input, always,
        view: { requestId, name, input, title: opts.title, reason: opts.decisionReason, always: always?.map(describeSuggestion) },
      });
      opts.signal?.addEventListener('abort', () => finish({ behavior: 'deny', message: 'Cancelled.' }), { once: true });
      this.changed(id);
    });
  }

  answer({ id, requestId, allow, always, note, answers }) {
    const p = this.get(id)?.pending.get(requestId);
    if (!p) throw new UserError('That request is no longer waiting.');
    if (!allow) return p.finish({ behavior: 'deny', message: note || 'The user declined this.' });
    p.finish({
      behavior: 'allow',
      updatedInput: answers ? { ...p.input, answers } : p.input,
      ...(always && p.always ? { updatedPermissions: p.always } : {}),
    });
  }

  need(id) {
    const c = this.get(id);
    if (!c) throw new UserError('This session is not running here.');
    return c;
  }

  async stop(id) {
    const c = this.need(id);
    for (const p of c.pending.values()) p.finish({ behavior: 'deny', message: 'The user stopped this turn.', interrupt: true });
    await c.q.interrupt();
  }

  async setModel(id, model) { const c = this.need(id); await c.q.setModel(model); c.model = model; this.changed(id); }
  async setMode(id, mode) { const c = this.need(id); await c.q.setPermissionMode(mode); c.mode = mode; this.changed(id); }

  async rename(id, title) {
    if (openElsewhere((await this.live()).get(id), this.has(id))) throw new UserError('This session is open in another Claude window. Rename it there.');
    await renameSession(id, title);
  }

  async fork(id, title) { return { id: (await forkSession(id, { title })).sessionId }; }

  close(id) {
    const c = this.get(id);
    if (!c) return;
    c.closed = true;
    c.q.close();
  }

  closeAll() { for (const id of this.keys()) this.close(id); }
}
