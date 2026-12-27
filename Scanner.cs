using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

public enum State { Finished, Working, NeedsYou }

public class Use
{
    public string Agent, Session, Model, Project;
    public long At, In, CacheRead, CacheWrite, Out; // At: UTC ticks
    public long Total { get { return In + CacheRead + CacheWrite + Out; } }
}

public class Session
{
    public string Agent, Id, Title, FallbackTitle, Detail, Cwd, Waiting, Link;
    public long LastActive;
    public bool Open, Hidden;
    public List<string> Pending = new List<string>();
    [ScriptIgnore] public State State;
    [ScriptIgnore] public Totals Spent = Scanner.Sum(new Use[0]);
    [ScriptIgnore] public long Tokens { get { return Spent.Total; } }
    [ScriptIgnore] public string Project
    {
        get
        {
            if (Cwd == null) return null;
            string p = Cwd.TrimEnd('\\', '/');
            return Cwd.Contains(@"\scratch-workspaces\") ? "Scratch" : p.Substring(p.LastIndexOfAny(new[] { '\\', '/' }) + 1);
        }
    }
}

public class FileMark { public long Offset, Stamp; public string Session, Model; }

public class Slice { public string Name; public long Total; }
public class Totals
{
    public long In, CacheRead, CacheWrite, Out;
    public List<Slice> Models, Providers, Agents;
    public long Total { get { return In + CacheRead + CacheWrite + Out; } }
}
public class View
{
    public List<Session> Sessions;
    public Totals[] Periods; // see Scanner.Since
    public Use[] Uses;
    public List<string> Problems;
    public int Count(State s) { return Sessions.Count(x => x.State == s); }
}

// Picks the sessions to alert about: each request once, and only when it is still open on the next scan,
// because many requests are approved automatically within a moment.
public class Alerts
{
    HashSet<string> waiting = new HashSet<string>();
    readonly HashSet<string> told = new HashSet<string>();

    public List<Session> Next(View v)
    {
        Func<Session, string> key = s => s.Agent + ":" + s.Id + ":" + s.Waiting;
        var now = v.Sessions.Where(s => s.State == State.NeedsYou).ToList();
        var fresh = now.Where(s => waiting.Contains(key(s)) && told.Add(key(s))).ToList();
        waiting = new HashSet<string>(now.Select(key));
        told.IntersectWith(waiting);
        return fresh;
    }
}

public class Scanner
{
    readonly string home, store;
    readonly object gate = new object();
    Dictionary<string, Use> ledger = new Dictionary<string, Use>();
    Dictionary<string, Session> sessions = new Dictionary<string, Session>();
    Dictionary<string, FileMark> files = new Dictionary<string, FileMark>();
    readonly List<string> problems = new List<string>();
    Dictionary<string, DateTime> running;
    public Func<Dictionary<string, DateTime>> Processes = Running;
    bool dirty; long lastSave; Totals[] periods; Use[] uses; DateTime periodsDay;

    public Scanner(string home, string store) { this.home = home; this.store = store; Load(); }

    public View Scan()
    {
        problems.Clear();
        running = Processes();
        var live = new Dictionary<string, Session>();
        Try("Claude Code", () => { Claude(); live = ClaudeLive(); });
        Try("Codex", Codex);
        Try("Copilot", Copilot);
        Try("Gemini CLI", Gemini);
        Try("Antigravity", Antigravity);
        Try("Cursor", Cursor);
        var view = Build(live);
        if (dirty && DateTime.UtcNow.Ticks - lastSave > TimeSpan.TicksPerMinute) Save();
        return view;
    }

    void Try(string agent, Action a)
    {
        try { a(); }
        catch (Exception e)
        {
            var g = e as AggregateException;
            lock (gate) problems.Add(agent + ": " + (g == null ? e : g.Flatten().InnerExceptions[0]).Message);
        }
    }

    // ---- shared helpers

    [ThreadStatic] static JavaScriptSerializer json;
    static JavaScriptSerializer Json { get { return json ?? (json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 500 }); } }
    static object Parse(string s) { try { return Json.DeserializeObject(s); } catch (ArgumentException) { return null; } catch (InvalidOperationException) { return null; } }
    static object Get(object o, params string[] path)
    {
        foreach (var k in path) { var d = o as Dictionary<string, object>; if (d == null || !d.TryGetValue(k, out o)) return null; }
        return o;
    }
    static string Str(object o, params string[] path) { return Get(o, path) as string; }
    static long Num(object o, params string[] path)
    {
        var v = Get(o, path);
        return v is int ? (int)v : v is long ? (long)v : v is decimal ? (long)(decimal)v : v is double ? (long)(double)v : 0;
    }
    static long Ticks(string iso)
    {
        DateTime t;
        return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) ? t.Ticks : 0;
    }
    static long Unix(long ms) { return ms <= 0 ? 0 : new DateTime(1970, 1, 1).Ticks + ms * TimeSpan.TicksPerMillisecond; }

    // Reads one JSON string value without parsing the whole line.
    static string Peek(string line, string key)
    {
        int a = line.IndexOf("\"" + key + "\":\"", StringComparison.Ordinal);
        if (a < 0) return null;
        a += key.Length + 4;
        int b = a;
        while (b < line.Length && line[b] != '"') b += line[b] == '\\' ? 2 : 1;
        return b >= line.Length ? null : Parse(line.Substring(a - 1, b - a + 2)) as string;
    }
    static bool Has(string s, string what) { return s.IndexOf(what, StringComparison.Ordinal) >= 0; }

    public static string Short(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        s = Regex.Replace(s, @"<(side-chat-context|system-reminder|environment_context)>.*?</\1>", " ", RegexOptions.Singleline);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s.Length > 200 ? s.Substring(0, 200) + "…" : s;
    }
    static string CleanPath(string p)
    {
        if (string.IsNullOrEmpty(p)) return null;
        Uri u;
        if (p.StartsWith("file:") && Uri.TryCreate(Uri.UnescapeDataString(p), UriKind.Absolute, out u)) p = u.LocalPath;
        return p.StartsWith(@"\\?\") ? p.Substring(4) : p;
    }

    // Calls back with every complete line and returns the offset just after the last one.
    public static long ReadLines(Stream s, long offset, Action<string> line)
    {
        var buf = new byte[1 << 18];
        var carry = new MemoryStream();
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            int from = 0, nl;
            while ((nl = Array.IndexOf(buf, (byte)10, from, n - from)) >= 0)
            {
                carry.Write(buf, from, nl - from);
                offset += carry.Length + 1;
                line(Encoding.UTF8.GetString(carry.GetBuffer(), 0, (int)carry.Length));
                carry.SetLength(0);
                from = nl + 1;
            }
            carry.Write(buf, from, n - from);
        }
        return offset;
    }

    FileMark Mark(string path) { lock (gate) { FileMark m; if (!files.TryGetValue(path, out m)) files[path] = m = new FileMark(); return m; } }

    void Tail(string path, Action<FileMark, string> line)
    {
        var info = new FileInfo(path);
        var m = Mark(path);
        long stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        if (m.Stamp == stamp) return;
        bool zst = path.EndsWith(".zst");
        if (zst || info.Length < m.Offset) m.Offset = 0;
        using (Stream s = zst ? (Stream)new ZstStream(path) : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (!zst) s.Position = m.Offset;
            long end = ReadLines(s, m.Offset, l => line(m, l));
            m.Offset = zst ? 0 : end;
        }
        m.Stamp = stamp;
        dirty = true;
    }

    // One unreadable file must not hide the rest.
    void Each(string agent, IEnumerable<string> paths, Action<string> a)
    {
        Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            p => { try { a(p); } catch (IOException e) { lock (gate) problems.Add(agent + ": " + e.Message); } });
    }
    static IEnumerable<string> Find(string dir, string pattern)
    {
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories) : Enumerable.Empty<string>();
    }

    Session S(string agent, string id)
    {
        lock (gate)
        {
            Session s;
            if (!sessions.TryGetValue(agent + ":" + id, out s)) sessions[agent + ":" + id] = s = new Session { Agent = agent, Id = id };
            return s;
        }
    }

    // The same call can be logged twice (streaming, copied sessions), so a call is stored once under its own id.
    void Add(string key, Use u)
    {
        if (u.Total <= 0 || u.At <= 0) return;
        u.Model = string.Intern(Regex.Replace(string.IsNullOrEmpty(u.Model) ? "unknown" : u.Model, @"-20\d{6}$", ""));
        key = u.Agent + ":" + key;
        lock (gate)
        {
            Use old;
            if (!ledger.TryGetValue(key, out old)) ledger[key] = u;
            else
            {
                old.In = Math.Max(old.In, u.In); old.Out = Math.Max(old.Out, u.Out);
                old.CacheRead = Math.Max(old.CacheRead, u.CacheRead); old.CacheWrite = Math.Max(old.CacheWrite, u.CacheWrite);
            }
            periods = null; dirty = true;
        }
    }

    static Dictionary<string, DateTime> Running()
    {
        var o = new Dictionary<string, DateTime>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                string n = p.ProcessName.ToLowerInvariant();
                string agent = n.StartsWith("codex") && !n.Contains("sandbox") && !n.Contains("queue") ? "Codex" : n.StartsWith("copilot") ? "Copilot"
                    : n.StartsWith("antigravity") ? "Antigravity" : n == "cursor" ? "Cursor" : null;
                if (agent == null) continue;
                DateTime t;
                try { t = p.StartTime.ToUniversalTime(); } catch (Exception) { t = DateTime.MinValue; }
                if (!o.ContainsKey(agent) || t < o[agent]) o[agent] = t;
            }
        return o;
    }

    // ---- Claude Code

    string ClaudeHome { get { return Path.Combine(home, ".claude"); } }

    void Claude()
    {
        string root = Path.Combine(ClaudeHome, "projects");
        Each("Claude Code", Find(root, "*.jsonl"), path =>
        {
            var rel = path.Substring(root.Length + 1).Split('\\');
            bool main = rel.Length == 2; // deeper files belong to subagents of the session in rel[1]
            if (rel.Length < 2) return;
            string id = main ? Path.GetFileNameWithoutExtension(path) : rel[1];
            Tail(path, (m, l) => ClaudeLine(id, main, l));
        });
    }

    void ClaudeLine(string id, bool main, string l)
    {
        if (l.StartsWith("{\"type\":\"custom-title\"")) { S("Claude Code", id).Title = Short(Peek(l, "customTitle")); return; }
        if (l.StartsWith("{\"type\":\"ai-title\"")) { S("Claude Code", id).FallbackTitle = Short(Peek(l, "aiTitle")); return; }
        if (l.StartsWith("{\"type\":\"last-prompt\"")) { S("Claude Code", id).Detail = Short(Peek(l, "lastPrompt")); return; }
        bool assistant = Has(l, "\"type\":\"assistant\"") && Has(l, "\"usage\":{");
        if (!assistant && !(main && Has(l, "\"type\":\"user\"") && !Has(l, "\"isMeta\":true"))) return;
        if (!assistant) { Touch(S("Claude Code", id), Ticks(Peek(l, "timestamp")), Peek(l, "cwd")); return; }
        var o = Parse(l);
        if (Str(o, "type") != "assistant") return;
        long at = Ticks(Str(o, "timestamp"));
        Touch(S("Claude Code", id), at, main ? Str(o, "cwd") : null);
        string mid = Str(o, "message", "id"), model = Str(o, "message", "model");
        if (mid == null || model == "<synthetic>") return;
        var u = Get(o, "message", "usage");
        Add(mid, new Use
        {
            Agent = "Claude Code", Session = id, Model = model, At = at, In = Num(u, "input_tokens"), Out = Num(u, "output_tokens"),
            CacheRead = Num(u, "cache_read_input_tokens"), CacheWrite = Num(u, "cache_creation_input_tokens")
        });
    }

    static bool Touch(Session s, long at, string cwd)
    {
        lock (s)
        {
            if (s.Cwd == null) s.Cwd = CleanPath(cwd);
            if (at < s.LastActive) return false;
            s.LastActive = at;
            return true;
        }
    }

    // Claude Code writes one small status file per open session.
    Dictionary<string, Session> ClaudeLive()
    {
        var live = new Dictionary<string, Session>();
        string dir = Path.Combine(ClaudeHome, "sessions");
        if (!Directory.Exists(dir)) return live;
        foreach (var f in Directory.GetFiles(dir, "*.json"))
        {
            object o;
            try { using (var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) o = Parse(r.ReadToEnd()); }
            catch (IOException) { continue; } // being replaced right now, the next scan reads it
            string id = Str(o, "sessionId"), status = Str(o, "status"), host = Str(o, "hostSessionId");
            if (id == null || !Alive((int)Num(o, "pid"), Str(o, "procStart"))) continue;
            var s = new Session
            {
                Id = id, Title = Short(Str(o, "name")), Cwd = CleanPath(Str(o, "cwd")), LastActive = Unix(Math.Max(Num(o, "statusUpdatedAt"), Num(o, "startedAt"))),
                Waiting = Short(Str(o, "waitingFor")), State = status == "waiting" ? State.NeedsYou : status == "busy" ? State.Working : State.Finished,
                Link = host != null && Regex.IsMatch(host, @"^local_[\w-]+$") ? "claude://claude.ai/epitaxy/" + host : null
            };
            Session old;
            if (!live.TryGetValue(id, out old) || s.State > old.State) live[id] = s;
        }
        return live;
    }

    static bool Alive(int pid, string started)
    {
        try
        {
            using (var p = Process.GetProcessById(pid))
            {
                long want;
                // Windows reuses process numbers, so the start time has to match too.
                try { return !long.TryParse(started, out want) || Math.Abs(p.StartTime.ToFileTimeUtc() - want) < 5 * TimeSpan.TicksPerSecond; }
                catch (System.ComponentModel.Win32Exception) { return true; }
            }
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    // ---- Codex

    void Codex()
    {
        string root = Path.Combine(home, ".codex");
        var logs = new[] { "sessions", "archived_sessions" }.SelectMany(d => Find(Path.Combine(root, d), "rollout-*.jsonl*")).Where(p => p.EndsWith(".jsonl") || p.EndsWith(".zst"));
        Each("Codex", logs, p => Tail(p, CodexLine));
        var dbs = Directory.Exists(root) ? Directory.GetFiles(root, "state_*.sqlite").OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc).Take(1) : new string[0];
        foreach (var db in dbs) IfChanged(db, m => Sqlite.Query(db, "select id, title, cwd, first_user_message from threads", r =>
        {
            Session s;
            if (!sessions.TryGetValue("Codex:" + r.Text(0), out s)) return;
            s.Title = Short(r.Text(1)); s.Detail = Short(r.Text(3)); s.Cwd = CleanPath(r.Text(2)) ?? s.Cwd;
        }));
    }

    void CodexLine(FileMark m, string l)
    {
        string head = l.Length > 220 ? l.Substring(0, 220) : l;
        if (Has(head, "\"type\":\"session_meta\""))
        {
            if (m.Session != null) return; // a forked thread repeats its parent's header
            var p = Get(Parse(l), "payload");
            m.Session = Str(p, "id");
            if (m.Session == null) return;
            var n = S("Codex", m.Session);
            Touch(n, Ticks(Peek(l, "timestamp")), Str(p, "cwd"));
            n.Hidden = Get(p, "source") is Dictionary<string, object>; // helper threads started by Codex itself
            return;
        }
        if (m.Session == null) return;
        if (Has(head, "\"type\":\"turn_context\"")) { m.Model = Str(Parse(l), "payload", "model") ?? m.Model; return; }
        bool count = Has(head, "\"type\":\"token_count\""), begin = Has(head, "\"type\":\"task_started\""),
            end = Has(head, "\"type\":\"task_complete\"") || Has(head, "\"type\":\"turn_aborted\""),
            output = Has(head, "call_output\""), call = !output && (Has(head, "\"type\":\"function_call\"") || Has(head, "\"type\":\"custom_tool_call\""));
        if (!count && !begin && !end && !call && !output) return;
        long at = Ticks(Peek(head, "timestamp"));
        var s = S("Codex", m.Session);
        bool newest = Touch(s, at, null);
        if (count)
        {
            var info = Get(Parse(l), "payload", "info");
            var u = Get(info, "last_token_usage");
            long input = Num(u, "input_tokens"), cached = Num(u, "cached_input_tokens"), written = Num(u, "cache_write_input_tokens");
            // The running total identifies the call: Codex repeats the event when only rate limits change.
            Add(m.Session + ":" + Num(info, "total_token_usage", "total_tokens"), new Use
            { Agent = "Codex", Session = m.Session, Model = m.Model, At = at, In = Math.Max(0, input - cached - written), CacheRead = cached, CacheWrite = written, Out = Num(u, "output_tokens") });
        }
        else if (newest) lock (s)
        {
            if (begin || end) { s.Open = begin; s.Pending.Clear(); }
            else if (output) s.Pending.Remove(Peek(l, "call_id"));
            else if (Has(l, "require_escalated") || Peek(l, "name") == "request_user_input") s.Pending.Add(Peek(l, "call_id"));
        }
    }

    // ---- GitHub Copilot (CLI and VS Code agent)

    void Copilot()
    {
        string root = Path.Combine(home, ".copilot"), db = Path.Combine(root, "session-store.db"), state = Path.Combine(root, "session-state");
        if (Directory.Exists(state))
            Each("Copilot", Directory.GetDirectories(state).Select(d => Path.Combine(d, "events.jsonl")).Where(File.Exists),
                p => { string id = Path.GetFileName(Path.GetDirectoryName(p)); Tail(p, (m, l) => CopilotLine(id, l)); });
        if (File.Exists(db)) IfChanged(db, m =>
        {
            Sqlite.Query(db, "select id, cwd, summary, updated_at from sessions", r =>
            {
                var s = S("Copilot", r.Text(0));
                s.Title = Short(r.Text(2)); Touch(s, Ticks(r.Text(3)), r.Text(1));
            });
            Sqlite.Query(db, "select id, session_id, model, created_at, input_tokens, cache_read_tokens, cache_write_tokens, output_tokens from assistant_usage_events where id > " + m.Offset, r =>
            {
                long read = r.Int(5), write = r.Int(6);
                Add(r.Text(1) + ":" + r.Int(0), new Use
                { Agent = "Copilot", Session = r.Text(1), Model = r.Text(2), At = Ticks(r.Text(3)), In = Math.Max(0, r.Int(4) - read - write), CacheRead = read, CacheWrite = write, Out = r.Int(7) });
                m.Offset = r.Int(0);
            });
        });
    }

    void CopilotLine(string id, string l)
    {
        string type = Peek(l.Length > 120 ? l.Substring(0, 120) : l, "type");
        if (type == null) return;
        bool ask = type.EndsWith(".requested") && type != "external_tool.requested", answered = type.EndsWith(".completed");
        bool begin = type == "user.message" || type == "assistant.turn_start", end = type == "assistant.turn_end" || type == "abort" || type == "session.shutdown";
        if (!ask && !answered && !begin && !end && type != "session.start") return;
        var o = Parse(l);
        var s = S("Copilot", id);
        bool newest = Touch(s, Ticks(Str(o, "timestamp")), Str(o, "data", "context", "cwd"));
        string req = Str(o, "data", "requestId");
        if (newest) lock (s)
        {
            if (begin) { s.Open = true; s.Pending.Clear(); }
            else if (end) { s.Open = false; s.Pending.Clear(); }
            else if (ask && req != null) s.Pending.Add(req);
            else if (answered) s.Pending.Remove(req);
            if (type == "user.message") s.Detail = Short(Str(o, "data", "content")) ?? s.Detail;
        }
    }

    // ---- Gemini CLI

    void Gemini()
    {
        string root = Path.Combine(home, ".gemini", "tmp");
        Each("Gemini CLI", Find(root, "session-*.json*").Where(p => Has(p, "\\chats\\")), path =>
        {
            if (path.EndsWith(".jsonl")) { Tail(path, (m, l) => GeminiEntry(m, path, Parse(l))); return; }
            IfChanged(path, m =>
            {
                var o = Parse(File.ReadAllText(path));
                GeminiEntry(m, path, o);
                foreach (var e in Get(o, "messages") as object[] ?? new object[0]) GeminiEntry(m, path, e);
            });
        });
    }

    void GeminiEntry(FileMark m, string path, object o)
    {
        if (m.Session == null)
        {
            m.Session = Str(o, "sessionId");
            if (m.Session == null) return;
            string mark = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)), ".project_root");
            Touch(S("Gemini CLI", m.Session), Ticks(Str(o, "startTime")), File.Exists(mark) ? File.ReadAllText(mark).Trim() : null);
        }
        string type = Str(o, "type");
        if (type != "user" && type != "gemini") return;
        long at = Ticks(Str(o, "timestamp"));
        var s = S("Gemini CLI", m.Session);
        if (Touch(s, at, null)) s.Open = type == "user";
        if (type == "user")
        {
            var parts = Get(o, "content") as object[];
            string text = Short(parts == null ? Str(o, "content") : string.Join(" ", parts.Select(p => Str(p, "text"))));
            if (text != null) { s.FallbackTitle = s.FallbackTitle ?? text; s.Detail = text; }
            return;
        }
        var t = Get(o, "tokens");
        long cached = Num(t, "cached");
        Add(Str(o, "id"), new Use
        {
            Agent = "Gemini CLI", Session = m.Session, Model = Str(o, "model"), At = at, CacheRead = cached,
            In = Math.Max(0, Num(t, "input") - cached) + Num(t, "tool"), Out = Num(t, "output") + Num(t, "thoughts")
        });
    }

    // ---- Antigravity

    void Antigravity()
    {
        foreach (var root in new[] { "antigravity", "antigravity-ide" }.Select(d => Path.Combine(home, ".gemini", d)))
        {
            string summaries = Path.Combine(root, "conversation_summaries.db"), chats = Path.Combine(root, "conversations");
            if (Directory.Exists(chats)) Each("Antigravity", Directory.GetFiles(chats, "*.db"), p => IfChanged(p, m => AntigravityChat(p, m)));
            if (File.Exists(summaries)) IfChanged(summaries, m => Sqlite.Query(summaries,
                "select conversation_id, title, preview, last_modified_time, workspace_uris, status, nesting_depth from conversation_summaries", r =>
                {
                    var s = S("Antigravity", r.Text(0));
                    var dirs = Parse(r.Text(4)) as object[];
                    Touch(s, Ticks(r.Text(3)), dirs == null || dirs.Length == 0 ? null : dirs[0] as string);
                    s.Title = Short(r.Text(1)) ?? Short(r.Text(2));
                    s.Hidden = r.Int(6) > 0;
                    s.Open = Has(r.Text(5), "RUNNING");
                }));
        }
    }

    void AntigravityChat(string path, FileMark m)
    {
        string id = Path.GetFileNameWithoutExtension(path);
        var times = new Dictionary<long, long>();
        long fallback = new FileInfo(path).LastWriteTimeUtc.Ticks, last = 0;
        Sqlite.Query(path, "select idx, metadata, status from steps order by idx", r =>
        {
            try { long t = Unix(Proto.Num(Proto.Read(Proto.Msg(Proto.Read(r.Blob(1)), 1)), 1) * 1000); if (t > 0) times[r.Int(0)] = t; }
            catch (Exception e) { if (!(e is InvalidDataException || e is IndexOutOfRangeException || e is OverflowException)) throw; }
            last = r.Int(2);
        });
        var s = S("Antigravity", id);
        lock (s) { s.Pending.Clear(); if (last == 9) s.Pending.Add("step"); } // 9 = the step is waiting for the user
        // The newest records can still be filled in, so read the last few again.
        Sqlite.Query(path, "select idx, data from gen_metadata where idx >= " + Math.Max(0, m.Offset - 3) + " order by idx", r =>
        {
            m.Offset = r.Int(0);
            var g = Proto.Read(Proto.Msg(Proto.Read(r.Blob(1)), 1));
            var u = Proto.Read(Proto.Msg(g, 4));
            long at = 0;
            foreach (var f in g.Where(x => x.Id == 20 && x.Data != null))
            {
                var kv = Proto.Read(f.Data);
                long step;
                if (Encoding.UTF8.GetString(Proto.Msg(kv, 1)) == "last_step_index" && long.TryParse(Encoding.UTF8.GetString(Proto.Msg(kv, 2)), out step)) times.TryGetValue(step, out at);
            }
            string model = Encoding.UTF8.GetString(Proto.Msg(g, 19));
            Add(id + ":" + r.Int(0), new Use
            {
                Agent = "Antigravity", Session = id, Model = model != "" ? model : Encoding.UTF8.GetString(Proto.Msg(g, 21)), At = at > 0 ? at : fallback,
                In = Proto.Num(u, 2), Out = Proto.Num(u, 3), CacheWrite = Proto.Num(u, 4), CacheRead = Proto.Num(u, 5)
            });
        });
    }

    // ---- Cursor (keeps no token counts on disk)

    void Cursor()
    {
        string db = Path.Combine(home, @"AppData\Roaming\Cursor\User\globalStorage\state.vscdb");
        if (File.Exists(db)) IfChanged(db, m => Sqlite.Query(db,
            "select h.composerId, h.lastUpdatedAt, h.isSubagent, h.value, json_extract(k.value, '$.status') from composerHeaders h left join cursorDiskKV k on k.key = 'composerData:' || h.composerId", r =>
            {
                var o = Parse(r.Text(3));
                if (Str(o, "name") == null || r.Int(1) == 0) return;
                var s = S("Cursor", r.Text(0));
                Touch(s, Unix(r.Int(1)), Str(o, "workspaceIdentifier", "uri", "fsPath"));
                s.Title = Short(Str(o, "name")); s.Detail = Short(Str(o, "subtitle")); s.Hidden = r.Int(2) != 0;
                bool ask = Equals(Get(o, "hasBlockingPendingActions"), true);
                s.Open = ask || r.Text(4) == "generating";
                s.Pending.Clear(); if (ask) s.Pending.Add("ask");
            }));
    }

    void IfChanged(string path, Action<FileMark> a)
    {
        var f = new FileInfo(path); var w = new FileInfo(path + "-wal");
        long stamp = f.LastWriteTimeUtc.Ticks ^ f.Length ^ (w.Exists && w.Length > 0 ? w.LastWriteTimeUtc.Ticks + w.Length : 0);
        var m = Mark(path);
        if (m.Stamp == stamp) return;
        a(m);
        m.Stamp = stamp; dirty = true;
    }

    // ---- result

    public static string Provider(string model)
    {
        string m = (model ?? "").ToLowerInvariant();
        foreach (var p in Makers) if (Regex.IsMatch(m, p[0])) return p[1];
        return "Other";
    }
    static readonly string[][] Makers = {
        new[] { "claude|opus|sonnet|haiku", "Anthropic" }, new[] { @"gpt|codex|^o\d", "OpenAI" }, new[] { "gemini|gemma", "Google" }, new[] { "grok", "xAI" },
        new[] { "^mai-|^phi", "Microsoft" }, new[] { "deepseek", "DeepSeek" }, new[] { "llama", "Meta" }, new[] { "mistral|codestral|devstral", "Mistral" }, new[] { "qwen", "Alibaba" }, new[] { "kimi", "Moonshot" }, new[] { "glm", "Z.ai" } };

    State StateOf(Session s)
    {
        long idle = DateTime.UtcNow.Ticks - s.LastActive;
        if (s.Agent == "Gemini CLI") return s.Open && idle < 2 * TimeSpan.TicksPerMinute ? State.Working : State.Finished;
        DateTime started;
        // A turn left open by a program that has since closed is over.
        if (!running.TryGetValue(s.Agent, out started) || s.LastActive < started.Ticks) return State.Finished;
        if (s.Pending.Count > 0) return State.NeedsYou;
        return s.Open && idle < 2 * TimeSpan.TicksPerHour ? State.Working : State.Finished;
    }

    View Build(Dictionary<string, Session> live)
    {
        lock (gate)
        {
            if (periods == null || periodsDay != DateTime.Today)
            {
                periodsDay = DateTime.Today;
                uses = ledger.Values.ToArray();
                periods = Enumerable.Range(0, 4).Select(i => Sum(uses.Where(u => u.At >= Since(i)))).ToArray();
                foreach (var g in uses.GroupBy(u => u.Agent + ":" + u.Session))
                {
                    Session s;
                    if (!sessions.TryGetValue(g.Key, out s)) continue;
                    s.Spent = Sum(g);
                    foreach (var u in g) u.Project = s.Project;
                }
            }
            var list = new List<Session>();
            foreach (var s in sessions.Values.Where(x => !x.Hidden && x.LastActive > 0))
            {
                Session l;
                var c = new Session { Agent = s.Agent, Id = s.Id, Cwd = s.Cwd, LastActive = s.LastActive, Detail = s.Detail, Spent = s.Spent, Title = s.Title ?? s.FallbackTitle ?? s.Detail ?? "Untitled" };
                if (s.Agent != "Claude Code") c.State = StateOf(s);
                else if (live.TryGetValue(s.Id, out l)) { live.Remove(s.Id); c.State = l.State; c.Waiting = l.Waiting; c.Link = l.Link; c.Title = l.Title ?? c.Title; }
                if (c.Detail == c.Title) c.Detail = null;
                list.Add(c);
            }
            // Brand-new Claude sessions have no transcript yet.
            foreach (var l in live.Values) { l.Agent = "Claude Code"; l.Title = l.Title ?? "New session"; list.Add(l); }
            return new View { Sessions = list.OrderByDescending(s => s.LastActive).ToList(), Periods = periods, Uses = uses, Problems = problems.Distinct().ToList() };
        }
    }

    // 0 today, 1 the last 7 days, 2 the last 30 days, 3 everything
    public static long Since(int range) { return range == 3 ? 0 : DateTime.Today.AddDays(range == 0 ? 0 : range == 1 ? -6 : -29).ToUniversalTime().Ticks; }

    public static Totals Sum(IEnumerable<Use> some)
    {
        var use = some.ToList();
        Func<Func<Use, string>, List<Slice>> by = key => use.GroupBy(key).Select(g => new Slice { Name = g.Key, Total = g.Sum(u => u.Total) }).OrderByDescending(x => x.Total).ToList();
        return new Totals
        {
            In = use.Sum(u => u.In), CacheRead = use.Sum(u => u.CacheRead), CacheWrite = use.Sum(u => u.CacheWrite), Out = use.Sum(u => u.Out),
            Models = by(u => u.Model), Providers = by(u => Provider(u.Model)), Agents = by(u => u.Agent)
        };
    }

    // ---- saved state: makes the next start fast and keeps totals after an agent deletes its old logs

    const int Version = 1;

    public void Save()
    {
        if (store == null) return;
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store));
            string tmp = store + ".tmp";
            using (var w = new BinaryWriter(File.Create(tmp)))
            {
                w.Write(Version); w.Write(Json.Serialize(files)); w.Write(Json.Serialize(sessions)); w.Write(ledger.Count);
                foreach (var e in ledger)
                {
                    var u = e.Value;
                    w.Write(e.Key); w.Write(u.Agent); w.Write(u.Session); w.Write(u.Model);
                    w.Write(u.At); w.Write(u.In); w.Write(u.CacheRead); w.Write(u.CacheWrite); w.Write(u.Out);
                }
            }
            if (File.Exists(store)) File.Replace(tmp, store, null); else File.Move(tmp, store);
            dirty = false; lastSave = DateTime.UtcNow.Ticks;
        }
    }

    void Load()
    {
        if (store == null || !File.Exists(store)) return;
        try
        {
            using (var r = new BinaryReader(File.OpenRead(store)))
            {
                if (r.ReadInt32() != Version) return;
                var f = Json.Deserialize<Dictionary<string, FileMark>>(r.ReadString());
                var s = Json.Deserialize<Dictionary<string, Session>>(r.ReadString());
                var l = new Dictionary<string, Use>();
                for (int n = r.ReadInt32(); n > 0; n--)
                    l[r.ReadString()] = new Use { Agent = string.Intern(r.ReadString()), Session = string.Intern(r.ReadString()), Model = string.Intern(r.ReadString()), At = r.ReadInt64(), In = r.ReadInt64(), CacheRead = r.ReadInt64(), CacheWrite = r.ReadInt64(), Out = r.ReadInt64() };
                files = f; sessions = s; ledger = l;
            }
        }
        catch (Exception e) { problems.Add("Saved history could not be read and was rebuilt: " + e.Message); }
    }
}
