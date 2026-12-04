using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>A conversation of a tool without hooks (Codex, Antigravity) that is open right now, as read from that tool's own files / local server.</summary>
    public class ExternalLive
    {
        public string Id;
        public string Cwd;
        public string Title;
        public string Model;
        public string Originator;      // "codex_vscode", "codex_cli_rs"...
        public string State;           // "working" | "idle"
        public long StatusAt;          // timestamp of the event that set State (ms since epoch)
        public long LastActivity;      // last event in the rollout
        public long? Tokens;           // cumulative tokens of the whole thread; null until a token_count with data is seen
        public double? ContextPct;     // how full the model's context window is right now
    }

    /// <summary>
    /// Reads what Codex itself writes under its home folder (~/.codex). Nothing here is a documented interface, so every read is
    /// defensive. Sources, each checked against real files:
    ///   thread-writer-locks\&lt;thread id&gt;.lock    one file per thread; a process that has it open = a thread that is open now
    ///   session_index.jsonl                     thread id -> title (the newest line for an id wins)
    ///   sessions\YYYY\MM\DD\rollout-*-&lt;id&gt;.jsonl  the conversation: session_meta (folder, source), turn_context (model),
    ///                                           token_count (tokens, context window), task_started / task_complete (busy / idle)
    /// </summary>
    public static class CodexSessions
    {
        const int TailBytes = 768 * 1024;
        const int MaxLocksChecked = 60;                                  // newest lock files asked about per sync
        static readonly TimeSpan UnknownGrace = TimeSpan.FromSeconds(90);
        static readonly HashSet<string> KnownOpen = new HashSet<string>();   // threads the system last confirmed open

        // path cache: the rollout of a thread never moves, searching the date folders every few seconds would be wasteful
        static readonly Dictionary<string, string> RolloutPaths = new Dictionary<string, string>();
        // what never changes for a thread, and what we last parsed (skipped while the file is unchanged)
        class Cached { public string Cwd, Originator, Model; public bool Subagent, ModelTried; public string Stamp; public ExternalLive Live; }
        static readonly Dictionary<string, Cached> Parsed = new Dictionary<string, Cached>();
        static string _indexStamp; static Dictionary<string, string> _titles = new Dictionary<string, string>();

        // ---------- "does any process have this file open?" without touching it ----------
        // The Windows Restart Manager answers from the system's handle table. Opening the lock exclusively to test it would
        // make Codex's own open fail if it happened at that very moment, so we never do that.
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint handle, int flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint handle, uint nFiles, string[] files, uint nApps, IntPtr apps, uint nServices, string[] services);
        [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint handle, out uint needed, ref uint count, IntPtr info, ref uint reasons);
        [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint handle);
        const int ErrorMoreData = 234;

        /// <summary>Test seam: replaces the Restart Manager question (null = use the real one).</summary>
        public static Func<string, bool?> OpenProbe;

        /// <summary>true = some process has the file open, false = nobody, null = could not find out.</summary>
        public static bool? IsOpenByAProcess(string path)
        {
            uint h;
            var key = new StringBuilder(33);
            try
            {
                if (RmStartSession(out h, 0, key) != 0) return null;
                try
                {
                    if (RmRegisterResources(h, 1, new[] { path }, 0, IntPtr.Zero, 0, null) != 0) return null;
                    uint needed, count = 0, reasons = 0;
                    var r = RmGetList(h, out needed, ref count, IntPtr.Zero, ref reasons);
                    if (r == 0) return false;               // no holder
                    if (r == ErrorMoreData) return true;     // holders exist (we only asked how many)
                    return null;
                }
                finally { RmEndSession(h); }
            }
            catch { return null; }
        }

        /// <summary>The threads open right now, with title, folder, model, state and tokens. Null if Codex's folder cannot be read at all.</summary>
        public static List<ExternalLive> ReadLive(string home)
        {
            var result = new List<ExternalLive>();
            try
            {
                var locks = Path.Combine(home, "thread-writer-locks");
                if (!Directory.Exists(locks)) return result;          // Codex not used here: no sessions, not an error
                var titles = ReadTitles(Path.Combine(home, "session_index.jsonl"));
                // Codex never deletes a lock file, so there is one per thread ever opened. Only the newest few are asked about
                // (an open thread's lock was created when it opened), and caches of threads that have no lock any more are pruned.
                var files = new DirectoryInfo(locks).GetFiles("*.lock")
                    .Where(f => f.Name.Length > 5 && !f.Name.StartsWith(".", StringComparison.Ordinal))   // ".coordination.lock" is not a thread
                    .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                Prune(new HashSet<string>(files.Select(f => Path.GetFileNameWithoutExtension(f.Name))));
                foreach (var lf in files.Take(MaxLocksChecked))
                {
                    var name = Path.GetFileNameWithoutExtension(lf.Name);
                    try
                    {
                        var open = (OpenProbe ?? IsOpenByAProcess)(lf.FullName);
                        if (open == false) { lock (KnownOpen) KnownOpen.Remove(name); continue; }   // thread closed, lock file left behind
                        if (open == null)
                        {
                            // The system could not tell (Restart Manager refused or failed). That is not "open": keep a thread we already
                            // knew was open, or accept one whose conversation was written to a moment ago, and list nothing else.
                            bool known; lock (KnownOpen) known = KnownOpen.Contains(name);
                            var rp = FindRollout(home, name);
                            if (rp == null || (!known && DateTime.UtcNow - File.GetLastWriteTimeUtc(rp) > UnknownGrace)) continue;
                        }
                        else lock (KnownOpen) KnownOpen.Add(name);
                        var live = ReadThread(home, name);
                        if (live == null) continue;                    // no rollout yet / still being created, or a helper thread (reviewer subagent)
                        string t; live.Title = titles.TryGetValue(name, out t) ? t : null;
                        result.Add(live);
                    }
                    catch (Exception e) { Util.Log("codex thread " + name + ": " + e.Message); }   // one bad rollout must not hide the others
                }
                return result;
            }
            catch (Exception e) { Util.Log("codex sessions: " + e.Message); return null; }
        }

        static void Prune(HashSet<string> ids)
        {
            lock (Parsed) foreach (var k in Parsed.Keys.Where(k => !ids.Contains(k)).ToList()) Parsed.Remove(k);
            lock (RolloutPaths) foreach (var k in RolloutPaths.Keys.Where(k => !ids.Contains(k)).ToList()) RolloutPaths.Remove(k);
            lock (KnownOpen) KnownOpen.RemoveWhere(k => !ids.Contains(k));
        }

        static Dictionary<string, string> ReadTitles(string indexFile)
        {
            try
            {
                if (!File.Exists(indexFile)) return _titles;
                var fi = new FileInfo(indexFile);
                var stamp = fi.Length + "/" + fi.LastWriteTimeUtc.Ticks;
                if (stamp == _indexStamp) return _titles;
                var map = new Dictionary<string, string>();
                foreach (var line in Util.ReadAllTextShared(indexFile).Split('\n'))
                {
                    if (line.Length < 10) continue;
                    try
                    {
                        var o = JObject.Parse(line);
                        var id = Util.Str(o["id"]); var tn = Util.Str(o["thread_name"]);
                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrWhiteSpace(tn)) map[id] = tn.Trim(); // later lines overwrite earlier ones
                    }
                    catch { }
                }
                _titles = map; _indexStamp = stamp;
            }
            catch { }
            return _titles;
        }

        static string FindRollout(string home, string id)
        {
            string p;
            lock (RolloutPaths) { if (RolloutPaths.TryGetValue(id, out p) && File.Exists(p)) return p; }
            try
            {
                var root = Path.Combine(home, "sessions");
                if (!Directory.Exists(root)) return null;
                p = Directory.GetFiles(root, "rollout-*" + id + ".jsonl", SearchOption.AllDirectories).FirstOrDefault();
                if (p != null) lock (RolloutPaths) RolloutPaths[id] = p;
            }
            catch { }
            return p;
        }

        static ExternalLive ReadThread(string home, string id)
        {
            var path = FindRollout(home, id);
            if (path == null) return null;
            var fi = new FileInfo(path);
            var stamp = fi.Length + "/" + fi.LastWriteTimeUtc.Ticks;
            Cached c;
            lock (Parsed) Parsed.TryGetValue(id, out c);
            if (c != null && c.Stamp == stamp) return c.Subagent ? null : Clone(c.Live);

            if (c == null)
            {
                c = new Cached();
                // First line = session_meta: folder, where it was started, and whether it is a helper thread of another conversation.
                // A rollout that was only just created is empty or has a half-written first line: say "not yet" and read it again
                // next time, never cache what is not known (a helper thread would otherwise be listed for good).
                string first;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, new UTF8Encoding(false)))
                    first = sr.ReadLine();
                if (string.IsNullOrWhiteSpace(first)) return null;
                JToken meta;
                try { var fo = JObject.Parse(first); if (Util.Str(fo["type"]) != "session_meta") return null; meta = Util.Get(fo, "payload"); }
                catch { return null; }
                if (meta == null) return null;
                c.Cwd = Util.Str(Util.Get(meta, "cwd"));
                c.Originator = Util.Str(Util.Get(meta, "originator"));
                var src = Util.Get(meta, "source");
                c.Subagent = src != null && src.Type == JTokenType.Object && ((JObject)src).Property("subagent") != null;
            }
            c.Stamp = stamp;
            if (c.Subagent) { lock (Parsed) Parsed[id] = c; return null; }

            var live = new ExternalLive { Id = id, Cwd = c.Cwd, Originator = c.Originator, State = "idle" };
            var lines = SessionMeta.TailLines(path, TailBytes);
            bool gotState = false, gotModel = false, gotTokens = false;
            for (var i = lines.Length - 1; i >= 0 && !(gotState && gotModel && gotTokens); i--)
            {
                var line = lines[i];
                if (line.Length < 20) continue;
                var wantState = !gotState && (line.Contains("\"task_started\"") || line.Contains("\"task_complete\"") || line.Contains("\"turn_aborted\""));
                var wantModel = !gotModel && line.Contains("\"turn_context\"");
                var wantTokens = !gotTokens && line.Contains("\"token_count\"");
                if (!wantState && !wantModel && !wantTokens) continue;
                JObject o;
                try { o = JObject.Parse(line); } catch { continue; }
                var type = Util.Str(o["type"]); var p = Util.Get(o, "payload"); var pt = Util.Str(Util.Get(p, "type"));
                var ts = Util.ToMs(Util.Get(o, "timestamp")) ?? 0;
                if (live.LastActivity == 0) live.LastActivity = ts;
                if (wantState && type == "event_msg" && (pt == "task_started" || pt == "task_complete" || pt == "turn_aborted"))
                { live.State = pt == "task_started" ? "working" : "idle"; live.StatusAt = ts; gotState = true; }
                else if (wantModel && type == "turn_context") { live.Model = Util.Str(Util.Get(p, "model")); gotModel = live.Model != null; }
                else if (wantTokens && type == "event_msg" && pt == "token_count")
                {
                    var info = Util.Get(p, "info");
                    if (info == null) continue;
                    live.Tokens = L(Util.Get(Util.Get(info, "total_token_usage"), "total_tokens"));
                    var win = L(Util.Get(info, "model_context_window"));
                    var now = L(Util.Get(Util.Get(info, "last_token_usage"), "input_tokens"));
                    if (win.HasValue && win.Value > 0 && now.HasValue) live.ContextPct = Math.Min(100, Math.Round(100.0 * now.Value / win.Value, 1));
                    gotTokens = true;
                }
            }
            // A long turn can push its own start (task_started, turn_context) out of the tail window. Then:
            //  - model: keep the one we last saw for this thread, or take the newest turn_context in the head of the file;
            //  - state: no end marker in the tail means no turn finished lately; a file still being written is a turn in progress.
            if (live.Model != null) c.Model = live.Model;
            else
            {
                if (c.Model == null && !c.ModelTried) { c.Model = ModelFromHead(path); c.ModelTried = true; }   // at most once per thread
                live.Model = c.Model;
            }
            if (!gotState)
            {
                var recent = DateTime.UtcNow - fi.LastWriteTimeUtc < TimeSpan.FromSeconds(60);
                live.State = recent ? "working" : (c.Live != null ? c.Live.State : "idle");
            }
            if (live.StatusAt == 0) live.StatusAt = live.LastActivity;
            c.Live = live;
            lock (Parsed) Parsed[id] = c;
            return Clone(live);
        }

        /// <summary>The newest turn_context model within the first 1 MB of a rollout, or null.</summary>
        static string ModelFromHead(string path)
        {
            try
            {
                string model = null;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buf = new byte[(int)Math.Min(fs.Length, 1024 * 1024)];
                    var read = 0;
                    while (read < buf.Length) { var n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
                    foreach (var line in Encoding.UTF8.GetString(buf, 0, read).Split('\n'))
                    {
                        if (!line.Contains("\"turn_context\"")) continue;
                        try { var m = Util.Str(Util.Get(Util.Get(JObject.Parse(line), "payload"), "model")); if (m != null) model = m; } catch { }
                    }
                }
                return model;
            }
            catch { return null; }
        }

        /// <summary>A JSON number (or numeric string) as long; null otherwise. Not Util.ToMs: that reads small numbers as seconds.</summary>
        static long? L(JToken t)
        {
            long v;
            return long.TryParse(Util.Str(t), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? (long?)v : null;
        }

        static ExternalLive Clone(ExternalLive l)
        {
            return l == null ? null : new ExternalLive { Id = l.Id, Cwd = l.Cwd, Title = l.Title, Model = l.Model, Originator = l.Originator, State = l.State,
                StatusAt = l.StatusAt, LastActivity = l.LastActivity, Tokens = l.Tokens, ContextPct = l.ContextPct };
        }
    }
}
