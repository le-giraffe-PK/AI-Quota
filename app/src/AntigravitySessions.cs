using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// Antigravity conversations ("cascades") as the IDE / agy CLI itself knows them. Not a documented interface, so every read is
    /// defensive. Checked against the real files and a live hub:
    ///   the local hub (agy --hub, one per workspace; port + CSRF token in ~\.gemini\antigravity\daemon\hub_*.json, the same
    ///   channel AntigravityProvider uses for the limits) answers LanguageServerService/GetAllCascadeTrajectories with one summary
    ///   per conversation: title, status (CASCADE_RUN_STATUS_IDLE | RUNNING | BUSY | CANCELING), workspace folder, last change.
    ///   brain\&lt;id&gt;\.system_generated\logs\transcript.jsonl   one JSON line per step; PLANNER_RESPONSE steps carry "model".
    /// Hubs keep their own in-memory copy and the copies differ in age, so the same conversation from several hubs is merged by
    /// taking the newest. The IDE does not say which conversations are open in a window, so a conversation counts as a session
    /// while it is running or was changed in the last 12 hours.
    /// </summary>
    public static class AntigravitySessions
    {
        const string ListCall = "/exa.language_server_pb.LanguageServerService/GetAllCascadeTrajectories";
        public static long RecentMs = 12L * 3600000;

        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };   // a stuck hub must not hold up the sync

        class ModelCache { public string Stamp, Model; }
        static readonly Dictionary<string, ModelCache> Models = new Dictionary<string, ModelCache>();

        /// <summary>Test seam: replaces the whole read (null = use the real hubs).</summary>
        public static Func<List<ExternalLive>> Source;

        /// <summary>The conversations open now, or null when the hubs could not be asked (keep what we have).</summary>
        public static List<ExternalLive> ReadLive()
        {
            if (Source != null) return Source();
            try { return ReadLive(AntigravityProvider.Root, AntigravityProvider.RunningHubs()); }
            catch (Exception e) { Util.Log("antigravity sessions: " + e.Message); return null; }
        }

        internal static List<ExternalLive> ReadLive(string root, List<AntigravityProvider.Hub> hubs)
        {
            var result = new List<ExternalLive>();
            if (hubs == null || hubs.Count == 0) return result;      // Antigravity is not running: no sessions, not an error

            var answers = new List<JToken>();
            try
            {
                var tasks = hubs.Select(h => Ask(h)).ToArray();
                Task.WaitAll(tasks, 6000);
                foreach (var t in tasks) if (t.Status == TaskStatus.RanToCompletion && t.Result != null) answers.Add(t.Result);
            }
            catch (Exception e) { Util.Log("antigravity hubs: " + e.Message); }
            if (answers.Count == 0) return null;                     // hubs exist but none answered

            // the same conversation from several hubs: the newest copy wins
            var best = new Dictionary<string, Tuple<long, JToken>>();
            foreach (var a in answers)
            {
                var map = Util.Get(a, "trajectorySummaries") as JObject;
                if (map == null) continue;
                foreach (var p in map.Properties())
                {
                    var changed = ParseTime(Util.Get(p.Value, "lastModifiedTime"));
                    Tuple<long, JToken> cur;
                    if (!best.TryGetValue(p.Name, out cur) || changed > cur.Item1) best[p.Name] = Tuple.Create(changed, p.Value);
                }
            }

            var now = Util.Now();
            foreach (var kv in best)
            {
                var id = kv.Key; var s = kv.Value.Item2; var changed = kv.Value.Item1;
                var root0 = Util.Str(Util.Get(Util.Get(s, "trajectoryMetadata"), "rootConversationId"));
                if (!string.IsNullOrEmpty(root0) && root0 != id) continue;            // a helper conversation of another one
                var status = Util.Str(Util.Get(s, "status")) ?? "";
                var working = status.EndsWith("_RUNNING", StringComparison.Ordinal) || status.EndsWith("_BUSY", StringComparison.Ordinal) || status.EndsWith("_CANCELING", StringComparison.Ordinal);
                if (!working && (changed == 0 || now - changed > RecentMs)) continue;

                var title = Util.Str(Util.Get(Util.Get(s, "annotations"), "title"));
                if (string.IsNullOrWhiteSpace(title)) title = Util.Str(Util.Get(s, "summary"));
                var ws = Util.Get(s, "workspaces") as JArray;
                var uri = ws != null && ws.Count > 0 ? Util.Str(Util.Get(ws[0], "workspaceFolderAbsoluteUri")) : null;
                var lastInput = ParseTime(Util.Get(s, "lastUserInputTime"));
                result.Add(new ExternalLive
                {
                    Id = id, Cwd = FromUri(uri), Title = title == null ? null : title.Trim(), Originator = null,
                    Model = ModelOf(root, id),
                    State = working ? "working" : "idle",
                    StatusAt = changed, LastActivity = Math.Max(changed, lastInput),
                });
            }
            return result;
        }

        static async Task<JToken> Ask(AntigravityProvider.Hub h)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + h.Port + ListCall))
                {
                    req.Headers.TryAddWithoutValidation("X-Codeium-Csrf-Token", h.Csrf);
                    req.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
                    req.Content = Util.Json(new JObject { { "metadata", new JObject { { "ideName", "antigravity" }, { "extensionName", "antigravity" }, { "locale", "en" } } } });
                    using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return null;
                        return Util.ParseJson(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    }
                }
            }
            catch { return null; }   // this hub is gone or busy: the others may still answer
        }

        /// <summary>ISO time (nanoseconds and all) to ms since the epoch; 0 if absent.</summary>
        static long ParseTime(JToken t)
        {
            var s = Util.Str(t);
            DateTimeOffset d;
            return !string.IsNullOrEmpty(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out d) ? d.ToUnixTimeMilliseconds() : 0;
        }

        /// <summary>file:///c%3A/Users/x/Repo or file:///c:/Users/x/Repo to a Windows path.</summary>
        public static string FromUri(string uri)
        {
            if (string.IsNullOrEmpty(uri)) return null;
            try
            {
                if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
                var p = Uri.UnescapeDataString(uri.Substring(7));          // "/c:/Users/x" (the IDE writes the drive colon as %3A)
                if (p.Length >= 3 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':') p = p.Substring(1);
                else if (!p.StartsWith("/")) p = "//" + p;                  // file://server/share
                p = p.Replace('/', '\\').TrimEnd('\\');
                return p.Length == 2 && p[1] == ':' ? p + "\\" : p;           // "c:" alone would mean "current dir on c:"
            }
            catch { return null; }
        }

        /// <summary>The model of the newest planner step of a conversation (from the tail of its transcript); remembered while the file is unchanged.</summary>
        static string ModelOf(string root, string id)
        {
            try
            {
                var path = Path.Combine(root, "brain", id, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(path)) return null;
                var fi = new FileInfo(path);
                var stamp = fi.Length + "/" + fi.LastWriteTimeUtc.Ticks;
                ModelCache c;
                lock (Models) { Models.TryGetValue(id, out c); }
                if (c != null && c.Stamp == stamp) return c.Model;
                string model = null;
                var lines = SessionMeta.TailLines(path, 384 * 1024);
                for (var i = lines.Length - 1; i >= 0 && model == null; i--)
                {
                    var line = lines[i];
                    if (line.Length < 20 || line.IndexOf("\"model\":", StringComparison.Ordinal) < 0) continue;
                    try { model = Util.Str(Util.Get(JObject.Parse(line), "model")); } catch { }
                }
                // a huge last step can push the planner line out of the window: keep what we knew
                if (model == null && c != null) model = c.Model;
                lock (Models) Models[id] = new ModelCache { Stamp = stamp, Model = model };
                return model;
            }
            catch { return null; }
        }
    }
}
