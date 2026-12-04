using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// One AI coding session we know about (today: Claude Code, in a terminal or in VS Code).
    /// State: "working" (busy), "idle" (waiting for the next prompt) or "attention" (needs you: permission, question).
    /// </summary>
    public class SessionInfo
    {
        public string Id { get; set; }
        public string Tool { get; set; }
        public string Account { get; set; }
        public string Project { get; set; }
        public string Cwd { get; set; }
        public string State { get; set; }
        public string Message { get; set; }
        /// <summary>What the conversation is about (Claude's own generated title, else the last prompt). Null until known.</summary>
        public string Title { get; set; }
        /// <summary>Model id of the newest reply, e.g. "claude-sonnet-5-5". Null until the first reply.</summary>
        public string Model { get; set; }
        /// <summary>Where the session was started (VS Code, a terminal...). Null when only hooks know it.</summary>
        public string Entry { get; set; }
        /// <summary>Tokens used by the whole conversation so far (Codex reports it; null when unknown).</summary>
        public long? Tokens { get; set; }
        /// <summary>How full the model's context window is right now, 0-100 (null when unknown).</summary>
        public double? ContextPct { get; set; }
        /// <summary>null = learned from Claude Code hooks / registry; "codex" = read from Codex's own files (no hooks exist there).</summary>
        [Newtonsoft.Json.JsonIgnore] public string Source { get; set; }
        /// <summary>When the session entered its current state (ms since epoch).</summary>
        public long Since { get; set; }
        /// <summary>Last time any hook event arrived for it.</summary>
        public long LastEvent { get; set; }
        /// <summary>When the newest applied event was fired (hook process start). Older events that arrive late are ignored.</summary>
        [Newtonsoft.Json.JsonIgnore] public long EventTs { get; set; }
        /// <summary>When the current turn began (prompt submitted). 0 = no turn running. Not reset by waiting for permission.</summary>
        [Newtonsoft.Json.JsonIgnore] public long TurnStart { get; set; }
        /// <summary>The folder the session was started in. Fixed once known: the hook's cwd follows every "cd" Claude does, which would rename the session.</summary>
        [Newtonsoft.Json.JsonIgnore] public string Root { get; set; }
        /// <summary>Claude Code process id, known when the session was matched to its registry file.</summary>
        [Newtonsoft.Json.JsonIgnore] public int Pid { get; set; }
        /// <summary>Consecutive syncs in which the registry no longer listed this pid (one miss can be a file being rewritten).</summary>
        [Newtonsoft.Json.JsonIgnore] public int Misses { get; set; }
        [Newtonsoft.Json.JsonIgnore] public string ProfileDir { get; set; }
        [Newtonsoft.Json.JsonIgnore] public string TranscriptPath { get; set; }
        /// <summary>length/timestamp of the transcript when it was last read, so an unchanged file is not read again.</summary>
        [Newtonsoft.Json.JsonIgnore] public string MetaStamp { get; set; }
        [Newtonsoft.Json.JsonIgnore] public string LastPrompt { get; set; }
    }

    /// <summary>
    /// The command Claude Code runs from its hooks: <c>AIQuota.exe --session-hook</c>.
    /// Claude Code passes a JSON object on stdin (hook_event_name, session_id, cwd, message, notification_type...).
    /// We forward it to the running app on 127.0.0.1 and exit at once. It never fails loudly and never takes long,
    /// so it cannot slow Claude down (connection refused when the app is closed returns immediately).
    /// </summary>
    public static class HookNotify
    {
        public const string Marker = "--session-hook";

        public static int Run(int port)
        {
            // Hooks run as separate async processes and can reach the app in any order. The time this process started
            // (not the time the app receives the request) is the order in which Claude Code fired them.
            var startedAt = Util.Now();
            try { startedAt = new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime).ToUnixTimeMilliseconds(); } catch { }
            try
            {
                JObject j = null;
                var input = ReadStdin(2000);
                if (!string.IsNullOrWhiteSpace(input)) { try { j = Util.ParseJson(input) as JObject; } catch { } }

                if (Environment.GetEnvironmentVariable("AIQ_HOOK_DEBUG") == "1") Util.Log("hook stdin: " + (input ?? "<null>"));
                var ev = Util.Str(Util.Get(j, "hook_event_name"));
                var sid = Util.Str(Util.Get(j, "session_id"));
                if (string.IsNullOrEmpty(ev) || string.IsNullOrEmpty(sid)) return 0;

                var cwd = Util.Str(Util.Get(j, "cwd"));
                var project = string.IsNullOrEmpty(cwd) ? null : Path.GetFileName(cwd.TrimEnd('\\', '/'));
                var cfg = AppConfig.Load(false); // read only: the hook must never write config.json

                var body = new JObject
                {
                    { "ts", startedAt },
                    { "tool", "Claude" },
                    { "account", WhoAmI(cfg) },
                    { "sessionId", sid },
                    { "event", ev },
                    { "notificationType", Util.Str(Util.Get(j, "notification_type")) },
                    { "message", Util.Str(Util.Get(j, "message")) },
                    { "cwd", cwd },
                    { "project", project },
                    // Every hook payload names the transcript; the app reads the title and model from it (no payload carries the model).
                    { "transcriptPath", Util.Str(Util.Get(j, "transcript_path")) },
                };
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
                using (var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + port + "/session"))
                {
                    req.Content = Util.Json(body);
                    req.Headers.TryAddWithoutValidation("X-AQ-Token", cfg.ApiToken);
                    req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                    http.SendAsync(req).Wait();
                }
            }
            catch (Exception e) { if (Environment.GetEnvironmentVariable("AIQ_HOOK_DEBUG") == "1") Util.Log("hook: " + e); /* otherwise stay silent: the app may simply not be running */ }
            return 0;
        }

        /// <summary>The hook runs inside Claude Code's environment, so CLAUDE_CONFIG_DIR tells which account it is.</summary>
        static string WhoAmI(AppConfig cfg)
        {
            var n = Util.NormPath(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? SystemEnv.HomeClaudeDir());
            var p = cfg.ClaudeProfiles.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Dir) && Util.NormPath(x.Dir) == n);
            return p != null && !string.IsNullOrWhiteSpace(p.Name) ? p.Name : "Claude";
        }

        static string ReadStdin(int timeoutMs)
        {
            try
            {
                var t = Task.Run(() =>
                {
                    using (var s = Console.OpenStandardInput())
                    using (var r = new StreamReader(s, new UTF8Encoding(false)))
                        return r.ReadToEnd();
                });
                return t.Wait(timeoutMs) ? t.Result : null;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Adds (or removes) our hooks in each Claude account's settings.json. Only our own entries are touched;
    /// everything else in the file stays. A settings file that is not valid JSON is left alone.
    /// </summary>
    public static class ClaudeHooks
    {
        static readonly string[] Events = { "SessionStart", "UserPromptSubmit", "PostToolUse", "Notification", "Stop", "SessionEnd" };

        static string SettingsFile(Profile p)
        {
            return Path.Combine(Path.GetFullPath(Util.Expand(p.Dir)), "settings.json");
        }

        static bool IsOurs(JToken entry)
        {
            var hooks = Util.Get(entry, "hooks") as JArray;
            return hooks != null && hooks.Any(IsOurCommand);
        }

        static bool IsOurCommand(JToken hook)
        {
            return (Util.Str(Util.Get(hook, "command")) ?? "").Contains(HookNotify.Marker);
        }

        /// <summary>Removes only our hook commands from an event's entries. An entry that also holds someone else's hook keeps it;
        /// an entry left with no hooks at all is dropped. Returns true if anything was removed.</summary>
        static bool StripOurs(JArray arr)
        {
            var changed = false;
            foreach (var entry in arr.Where(IsOurs).ToList())
            {
                var inner = (JArray)Util.Get(entry, "hooks");
                foreach (var h in inner.Where(IsOurCommand).ToList()) { h.Remove(); changed = true; }
                if (inner.Count == 0) entry.Remove();
            }
            return changed;
        }

        static JObject Read(string file)
        {
            return File.Exists(file) ? Util.ReadJson(file) : new JObject();
        }

        /// <summary>Installed means every event has our entry.</summary>
        public static bool IsInstalled(Profile p)
        {
            try
            {
                var hooks = Util.Get(Read(SettingsFile(p)), "hooks");
                return Events.All(e => { var arr = Util.Get(hooks, e) as JArray; return arr != null && arr.Any(IsOurs); });
            }
            catch { return false; }
        }

        /// <summary>Returns null on success, or a short reason.</summary>
        public static string Install(Profile p, string exePath)
        {
            if (string.IsNullOrWhiteSpace(p.Dir)) return "no folder set";
            var dir = Path.GetFullPath(Util.Expand(p.Dir));
            if (!Directory.Exists(dir)) return "folder does not exist yet (sign in first)";
            JObject s;
            try { s = Read(SettingsFile(p)); } catch { return "settings.json is not valid JSON, left untouched"; }

            // Claude Code runs hook commands through a POSIX shell on Windows: forward slashes survive it, backslashes may not.
            var command = "\"" + exePath.Replace('\\', '/') + "\" " + HookNotify.Marker;
            var hooks = Util.Get(s, "hooks") as JObject ?? new JObject();
            foreach (var ev in Events)
            {
                var arr = Util.Get(hooks, ev) as JArray ?? new JArray();
                StripOurs(arr); // an older copy may point at a moved exe; the user's own hooks stay
                arr.Add(new JObject
                {
                    { "hooks", new JArray { new JObject { { "type", "command" }, { "command", command }, { "timeout", 5 }, { "async", true } } } },
                });
                hooks[ev] = arr;
            }
            s["hooks"] = hooks;
            Util.WriteJson(SettingsFile(p), s);
            return null;
        }

        public static string Remove(Profile p)
        {
            if (string.IsNullOrWhiteSpace(p.Dir)) return null;
            if (!File.Exists(SettingsFile(p))) return null;
            JObject s;
            try { s = Read(SettingsFile(p)); } catch { return "settings.json is not valid JSON, left untouched"; }
            var hooks = Util.Get(s, "hooks") as JObject;
            if (hooks == null) return null;
            var changed = false;
            foreach (var ev in Events)
            {
                var arr = Util.Get(hooks, ev) as JArray;
                if (arr == null) continue;
                if (StripOurs(arr)) changed = true;
                if (arr.Count == 0) hooks.Remove(ev);
            }
            if (!changed) return null;
            if (hooks.Count == 0) s.Remove("hooks");
            Util.WriteJson(SettingsFile(p), s);
            return null;
        }

        /// <summary>op: "status" | "install" | "remove". Returns the state of every account for the settings screen.</summary>
        public static JObject Run(AppConfig cfg, string op)
        {
            var list = new JArray();
            foreach (var p in cfg.ClaudeProfiles.ToList())
            {
                string problem = null;
                try
                {
                    if (op == "install") problem = Install(p, Application.ExecutablePath);
                    else if (op == "remove") problem = Remove(p);
                }
                catch (Exception e) { problem = e.Message; }
                var exists = false;
                try { exists = !string.IsNullOrWhiteSpace(p.Dir) && Directory.Exists(Path.GetFullPath(Util.Expand(p.Dir))); } catch { }
                list.Add(new JObject { { "name", p.Name }, { "exists", exists }, { "installed", IsInstalled(p) }, { "problem", problem } });
            }
            return new JObject { { "profiles", list } };
        }
    }
}
