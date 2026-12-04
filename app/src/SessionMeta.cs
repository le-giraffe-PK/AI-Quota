using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>What we can learn about a session from its transcript (a JSONL file Claude Code appends to).</summary>
    public class TranscriptMeta
    {
        /// <summary>The conversation's own title (latest "ai-title" line), e.g. "Sessions section and best Claude account".</summary>
        public string Title;
        /// <summary>The last thing the user typed ("last-prompt" line). Used when no title was generated yet.</summary>
        public string LastPrompt;
        /// <summary>Model id of the newest assistant message, e.g. "claude-sonnet-5-5". Follows /model switches.</summary>
        public string Model;
    }

    /// <summary>One live Claude Code process, from its own registry file (~/.claude/sessions/&lt;pid&gt;.json).</summary>
    public class RegistryEntry
    {
        public int Pid;
        public string SessionId;
        public string Cwd;
        public string Status;          // "busy" | "idle" (anything else is treated as idle)
        public string Entrypoint;      // "claude-vscode", "cli", ...
        public long StatusAt;          // when Status last changed (ms since epoch)
        public long UpdatedAt;
        public string ProfileDir;      // the Claude config folder this file was found in
        public string ProfileName;     // our name for that account
    }

    /// <summary>
    /// Reads two things Claude Code writes next to its own data. Neither is a documented interface, so every read is
    /// defensive: a missing, half-written or reshaped file just yields "nothing known" and the hook data keeps working.
    /// </summary>
    public static class SessionMeta
    {
        // Big assistant lines and API blobs can push the interesting lines far from the end, so look at a generous tail.
        const int TailBytes = 768 * 1024;

        // ---------- registry: which Claude Code processes are alive right now ----------
        public static List<RegistryEntry> ReadRegistry(IEnumerable<Profile> profiles)
        {
            var list = new List<RegistryEntry>();
            foreach (var p in profiles)
            {
                string dir, sdir;
                try
                {
                    if (string.IsNullOrWhiteSpace(p.Dir)) continue;
                    dir = Path.GetFullPath(Util.Expand(p.Dir));
                    sdir = Path.Combine(dir, "sessions");
                    if (!Directory.Exists(sdir)) continue;
                }
                catch { continue; }

                string[] files;
                try { files = Directory.GetFiles(sdir, "*.json"); } catch { continue; }
                foreach (var f in files)
                {
                    try
                    {
                        var o = Util.ReadJson(f);
                        var id = Util.Str(Util.Get(o, "sessionId"));
                        int pid;
                        // Not Util.ToMs: it reads a small number as seconds and would turn a pid into nonsense.
                        if (!int.TryParse(Util.Str(Util.Get(o, "pid")), out pid) || pid <= 0 || string.IsNullOrEmpty(id)) continue;
                        var e = new RegistryEntry
                        {
                            Pid = pid,
                            SessionId = id,
                            Cwd = Util.Str(Util.Get(o, "cwd")),
                            Status = Util.Str(Util.Get(o, "status")),
                            Entrypoint = Util.Str(Util.Get(o, "entrypoint")),
                            UpdatedAt = Util.ToMs(Util.Get(o, "updatedAt")) ?? 0,
                            ProfileDir = dir,
                            ProfileName = string.IsNullOrWhiteSpace(p.Name) ? "Claude" : p.Name,
                        };
                        e.StatusAt = Util.ToMs(Util.Get(o, "statusUpdatedAt")) ?? e.UpdatedAt;
                        if (!IsAlive(pid, Util.Str(Util.Get(o, "procStart")))) continue; // left behind by a crashed process
                        list.Add(e);
                    }
                    catch { /* half-written file: next round */ }
                }
            }
            return list;
        }

        /// <summary>
        /// The process exists and is the same one that wrote the file. "procStart" is a Windows FILETIME; comparing it with the
        /// process start time protects against a recycled pid. If it cannot be compared, a live pid is accepted.
        /// </summary>
        public static bool IsAlive(int pid, string procStartFileTime)
        {
            try
            {
                using (var proc = Process.GetProcessById(pid))
                {
                    if (proc.HasExited) return false;
                    long ft;
                    if (!string.IsNullOrEmpty(procStartFileTime) && long.TryParse(procStartFileTime, out ft))
                    {
                        var diffMs = Math.Abs((proc.StartTime.ToFileTimeUtc() - ft) / 10000L);
                        if (diffMs > 10000) return false;
                    }
                    return true;
                }
            }
            catch (ArgumentException) { return false; }   // no such process
            catch { return true; }                          // cannot tell (access denied): do not drop a possibly live session
        }

        // ---------- transcript ----------
        /// <summary>Claude Code stores a session at &lt;config dir&gt;\projects\&lt;cwd with every non-alphanumeric turned into '-'&gt;\&lt;id&gt;.jsonl.</summary>
        public static string FindTranscript(string profileDir, string sessionId, string cwd)
        {
            try
            {
                if (string.IsNullOrEmpty(profileDir) || string.IsNullOrEmpty(sessionId)) return null;
                var projects = Path.Combine(profileDir, "projects");
                if (!Directory.Exists(projects)) return null;
                if (!string.IsNullOrEmpty(cwd))
                {
                    var guess = Path.Combine(projects, Regex.Replace(cwd, "[^A-Za-z0-9]", "-"), sessionId + ".jsonl");
                    if (File.Exists(guess)) return guess;
                }
                foreach (var d in Directory.GetDirectories(projects))
                {
                    var f = Path.Combine(d, sessionId + ".jsonl");
                    if (File.Exists(f)) return f;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Reads the tail of the transcript and returns the newest title, last prompt and model. Never throws.</summary>
        public static TranscriptMeta ReadTranscript(string path)
        {
            var m = new TranscriptMeta();
            try
            {
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var start = Math.Max(0, fs.Length - TailBytes);
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[fs.Length - start];
                    var read = 0;
                    while (read < buf.Length) { var n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
                    text = Encoding.UTF8.GetString(buf, 0, read);
                    if (start > 0) { var nl = text.IndexOf('\n'); text = nl >= 0 ? text.Substring(nl + 1) : ""; } // first line is cut in half
                }
                var lines = text.Split('\n');
                for (var i = lines.Length - 1; i >= 0 && (m.Title == null || m.Model == null); i--)
                {
                    var line = lines[i];
                    if (line.Length < 10) continue;
                    // Cheap pre-filter: most lines are huge tool results we do not need to parse.
                    var isTitle = m.Title == null && line.Contains("\"ai-title\"");
                    var isPrompt = m.LastPrompt == null && line.Contains("\"last-prompt\"");
                    var isAssistant = m.Model == null && line.Contains("\"model\"") && line.Contains("\"assistant\"");
                    if (!isTitle && !isPrompt && !isAssistant) continue;
                    JObject o;
                    try { o = JObject.Parse(line); } catch { continue; }
                    var type = Util.Str(o["type"]);
                    if (isTitle && type == "ai-title") m.Title = Clean(Util.Str(o["aiTitle"]));
                    else if (isPrompt && type == "last-prompt") m.LastPrompt = Clean(Util.Str(o["lastPrompt"]));
                    else if (isAssistant && type == "assistant")
                    {
                        var model = Util.Str(Util.Get(o["message"], "model"));
                        if (!string.IsNullOrEmpty(model) && !model.StartsWith("<", StringComparison.Ordinal)) m.Model = model; // "<synthetic>" is not a model
                    }
                }
            }
            catch { }
            return m;
        }

        /// <summary>The last <paramref name="bytes"/> of a text file as lines (the first, possibly cut, line is dropped). Empty on any error.</summary>
        public static string[] TailLines(string path, int bytes)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var start = Math.Max(0, fs.Length - bytes);
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[fs.Length - start];
                    var read = 0;
                    while (read < buf.Length) { var n = fs.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
                    var text = Encoding.UTF8.GetString(buf, 0, read);
                    if (start > 0) { var nl = text.IndexOf('\n'); text = nl >= 0 ? text.Substring(nl + 1) : ""; }
                    return text.Split('\n');
                }
            }
            catch { return new string[0]; }
        }

        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length > 140 ? s.Substring(0, 140) : s;
        }

        /// <summary>The folder name of a working directory, whatever the slash style.</summary>
        public static string ProjectName(string cwd)
        {
            if (string.IsNullOrWhiteSpace(cwd)) return null;
            var t = cwd.TrimEnd('\\', '/');
            var i = Math.Max(t.LastIndexOf('\\'), t.LastIndexOf('/'));
            return i >= 0 ? t.Substring(i + 1) : t;
        }
    }
}
