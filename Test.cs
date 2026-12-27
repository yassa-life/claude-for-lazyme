using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

static class Test
{
    static string home;
    static void Put(string path, params string[] lines)
    {
        path = Path.Combine(home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.AppendAllText(path, string.Join("\n", lines).Replace('\'', '"') + "\n");
    }
    static void Is(object got, object want, string what) { if (!Equals(got, want)) throw new Exception(what + ": expected " + want + ", got " + got); }

    static int Main()
    {
        home = Path.Combine(Path.GetTempPath(), "agent-tracker-test-" + Guid.NewGuid().ToString("N"));
        try { Run(); Console.WriteLine("All checks passed."); return 0; }
        catch (Exception e) { Console.WriteLine("FAILED " + e); return 1; }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    static void Run()
    {
        string now = DateTime.UtcNow.ToString("o"), store = Path.Combine(home, "history.bin");
        Func<string, string, int, int, string> call = (id, model, input, output) => "{'type':'assistant','timestamp':'" + now + "','cwd':'D:\\\\work\\\\shop','message':{'id':'" + id + "','model':'" + model + "','usage':{'input_tokens':" + input + ",'cache_read_input_tokens':100,'cache_creation_input_tokens':10,'output_tokens':" + output + "}}}";
        // The same call logged twice counts once, with its final size. A helper agent counts towards its session.
        Put(@".claude\projects\p\s1.jsonl", "{'type':'custom-title','customTitle':'Shop \\'site\\''}".Replace("\\'", "\\\""), call("m1", "claude-opus-5-20250101", 5, 1), call("m1", "claude-opus-5-20250101", 5, 20), call("m0", "<synthetic>", 9, 9));
        Put(@".claude\projects\p\s1\subagents\agent-a.jsonl", call("m2", "claude-haiku-5", 1, 2));
        Put(@".claude\projects\p\s2.jsonl", call("m1", "claude-opus-5-20250101", 5, 20));

        string cx = @".codex\sessions\2026\01\01\rollout-1.jsonl", t = "{'timestamp':'" + now + "','ordinal':1,'type':'";
        Func<int, string> count = total => t + "event_msg','payload':{'type':'token_count','info':{'total_token_usage':{'total_tokens':" + total + "},'last_token_usage':{'input_tokens':50,'cached_input_tokens':30,'output_tokens':5}}}}";
        Put(cx, t + "session_meta','payload':{'id':'c1','cwd':'D:\\\\x','source':'cli'}}", t + "turn_context','payload':{'model':'gpt-6'}}", t + "event_msg','payload':{'type':'task_started'}}", count(55), count(55), count(110),
            t + "response_item','payload':{'type':'function_call','name':'shell','arguments':'require_escalated','call_id':'k1'}}");

        string cp = @".copilot\session-state\g1\events.jsonl";
        Put(cp, "{'type':'user.message','data':{'content':'Fix the menu'},'timestamp':'" + now + "'}", "{'type':'permission.requested','data':{'requestId':'r1'},'timestamp':'" + now + "'}");
        Put(@".gemini\tmp\x\chats\session-1.jsonl", "{'sessionId':'e1','startTime':'" + now + "'}", "{'id':'u','type':'user','timestamp':'" + now + "','content':[{'text':'Hello'}]}",
            "{'id':'a','type':'gemini','timestamp':'" + now + "','model':'gemini-4','tokens':{'input':10,'cached':4,'output':3,'thoughts':2,'tool':0}}");

        var on = new Dictionary<string, DateTime> { { "Codex", DateTime.MinValue }, { "Copilot", DateTime.MinValue } };
        var scanner = new Scanner(home, store) { Processes = () => on };
        var v = scanner.Scan();
        Is(string.Join("; ", v.Problems), "", "problems");
        Func<string, Session> of = id => v.Sessions.Single(x => x.Id == id);
        Is(of("s1").Title, "Shop \"site\"", "Claude title");
        Is(of("s1").Cwd, @"D:\work\shop", "Claude folder");
        Is(of("s1").State, State.Finished, "closed Claude session");
        Is(v.Periods[0].Models.Single(m => m.Name == "claude-opus-5").Total, 135L, "a repeated call counts once");
        Is(of("s1").Tokens + of("s2").Tokens, 135L + 113L, "helper agent counts towards its session");
        var spent = of("c1").Spent;
        Is(string.Join(" ", spent.In, spent.CacheRead, spent.CacheWrite, spent.Out, spent.Models.Count), "40 60 0 10 1", "one chat's tokens by category");
        Is(Scanner.Sum(v.Uses.Where(u => u.Project == "shop")).Total, 248L, "tokens of one project");
        Is(v.Periods[0].Providers.Single(p => p.Name == "OpenAI").Total, 110L, "Codex tokens");
        Is(v.Periods[0].Providers.Single(p => p.Name == "Google").Total, 15L, "Gemini tokens");
        Is(of("c1").State, State.NeedsYou, "Codex waiting for approval");
        Is(of("g1").State, State.NeedsYou, "Copilot waiting for approval");
        Is(of("g1").Title, "Fix the menu", "Copilot title");

        // An open Claude session that is waiting. This test's own process stands in for Claude.
        string status = Path.Combine(home, @".claude\sessions\1.json");
        Action<string> claude = state => { if (File.Exists(status)) File.Delete(status); Put(@".claude\sessions\1.json", "{'pid':" + System.Diagnostics.Process.GetCurrentProcess().Id + ",'sessionId':'s2','status':'" + state + "','waitingFor':'permission to run a command'}"); };
        var alerts = new Alerts();
        Func<string> told = () => string.Join(" ", alerts.Next(v = scanner.Scan()).Select(x => x.Id).OrderBy(x => x));
        claude("waiting");
        Is(told(), "", "no alert until the request is still open on the next scan");
        Is(of("s2").State + " " + of("s2").Waiting, "NeedsYou permission to run a command", "Claude waiting for you");
        Is(told(), "c1 g1 s2", "one alert for each waiting agent");
        Is(told(), "", "no second alert for the same request");
        claude("busy"); told();
        Is(of("s2").State, State.Working, "Claude continues after the answer");
        claude("waiting"); told();
        Is(told(), "s2", "a new request alerts again");
        File.Delete(status);

        // Only new lines are read, and a half-written line waits for its end.
        Put(cx, t + "response_item','payload':{'type':'function_call_output','call_id':'k1'}}");
        Put(cp, "{'type':'permission.completed','data':{'requestId':'r1'},'timestamp':'" + now + "'}", "{'type':'assistant.turn_end','data':{},'timestamp':'" + now + "'}");
        string whole = count(165).Replace('\'', '"');
        File.AppendAllText(Path.Combine(home, cx), whole.Substring(0, 60));
        v = scanner.Scan();
        Is(of("c1").State, State.Working, "Codex continues");
        Is(of("g1").State, State.Finished, "Copilot finished");
        Is(of("c1").Tokens, 110L, "half a line is not read");
        File.AppendAllText(Path.Combine(home, cx), whole.Substring(60) + "\n");
        v = scanner.Scan();
        Is(of("c1").Tokens, 165L, "the finished line is read");
        on.Remove("Codex");
        Is((v = scanner.Scan()).Sessions.Single(x => x.Id == "c1").State, State.Finished, "a closed Codex is not working");

        // Totals survive a restart and an agent deleting its old logs.
        long all = v.Periods[3].Total;
        scanner.Save();
        Directory.Delete(Path.Combine(home, ".claude"), true);
        v = new Scanner(home, store).Scan();
        Is(v.Periods[3].Total, all, "totals after a restart");
        File.WriteAllText(store, "broken");
        v = new Scanner(home, store).Scan();
        Is(v.Periods[0].Providers.Single(p => p.Name == "OpenAI").Total, 165L, "damaged history is rebuilt");
    }
}
