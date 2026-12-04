using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// Antigravity (Google's IDE + the "agy" command line tool).
    ///
    /// 1) Preferred: ask the Antigravity CLI itself: <c>agy -p /usage --output-format json</c>. It answers with the
    ///    5-hour and weekly limits per model group (the same numbers the IDE shows), also when the IDE is closed.
    ///    It is only run when agy already has a stored sign-in (we check that the Windows Credential Manager entry
    ///    exists, without using its secret), because an unsigned agy would open a browser.
    /// 2) Fallback: while the IDE runs, its local language server (127.0.0.1) can tell the 5-hour limit. Its port and
    ///    CSRF token are in ~\.gemini\antigravity\daemon\hub_*.json. Nothing leaves the machine, the token is never logged.
    ///
    /// The approach for 1) follows what the open-source PhoneBox agent does (QuotaMonitor.Antigravity.cs).
    /// </summary>
    public static class AntigravityProvider
    {
        const string Service = "/exa.language_server_pb.LanguageServerService/GetUserStatus";
        const string CredentialTarget = "gemini:antigravity"; // where agy keeps its sign-in (Windows Credential Manager)
        const long CliRetryMs = 5 * 60 * 1000;                // after a failed CLI run, wait before running it again (it is the only source of the weekly limits)
        const int CliTimeoutMs = 50000;                       // the CLI takes 4-20 s depending on load; a 20 s cap made slow runs fail and hid the weekly limits for 30 min

        static ProviderResult _lastCli;                       // last good CLI answer: the weekly limits are kept from it while the CLI is unavailable
        static long _lastCliAt;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
        [DllImport("advapi32.dll")]
        static extern void CredFree(IntPtr credential);

        static long _cliFailedAt;

        static string UserDir(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }
        internal static string Root { get { return Path.Combine(UserDir(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity"); } }

        public static bool IsInstalled()
        {
            try
            {
                return Directory.Exists(Root) || FindCli() != null ||
                       Directory.Exists(Path.Combine(UserDir(Environment.SpecialFolder.ApplicationData), "Antigravity"));
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- CLI

        static string FindCli()
        {
            var names = new List<string>();
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                if (!string.IsNullOrWhiteSpace(dir)) names.Add(Path.Combine(dir.Trim().Trim('"'), "agy.exe"));
            names.Add(Path.Combine(UserDir(Environment.SpecialFolder.UserProfile), ".gemini", "bin", "agy.exe"));
            names.Add(Path.Combine(UserDir(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"));
            foreach (var n in names)
            {
                try { if (File.Exists(n)) return n; } catch { }
            }
            return null;
        }

        /// <summary>True when agy has a stored sign-in. Presence only: the secret is freed unread.</summary>
        static bool CliSignedIn()
        {
            try
            {
                IntPtr p;
                if (!CredReadW(CredentialTarget, 1 /* CRED_TYPE_GENERIC */, 0, out p)) return false;
                CredFree(p);
                return true;
            }
            catch { return false; }
        }

        static async Task<string> RunCli(string exe, string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true"; // never let a status check update the tool
            psi.EnvironmentVariables["BROWSER"] = "false";                   // and never open a browser
            using (var p = Process.Start(psi))
            {
                p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync();
                var outTask = p.StandardOutput.ReadToEndAsync();
                var exited = await Task.Run(() => p.WaitForExit(timeoutMs)).ConfigureAwait(false);
                if (!exited) { try { p.Kill(); } catch { } return null; }
                // A child that inherited the pipe could keep it open: do not wait for it forever.
                if (await Task.WhenAny(outTask, Task.Delay(5000)).ConfigureAwait(false) != outTask) return null;
                var text = outTask.Result;
                return p.ExitCode == 0 && text.Length < (1 << 20) ? text : null;
            }
        }

        static string GroupPrefix(string name)
        {
            name = name ?? "";
            if (name.IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0) return "Gemini";
            if (name.IndexOf("Claude", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("GPT", StringComparison.OrdinalIgnoreCase) >= 0) return "Claude/GPT";
            return string.IsNullOrEmpty(name) ? "models" : name;
        }

        /// <summary>command.data.groups[].buckets[] { window: "5h" | "weekly", remaining_fraction, reset_time }</summary>
        static List<Win> ParseUsage(string json)
        {
            var root = Util.ParseJson(json) as JObject;
            if (root == null || Util.Str(Util.Get(root, "status")) != "SUCCESS") return null;
            var command = Util.Get(root, "command");
            if (Util.Str(Util.Get(command, "name")) != "usage") return null;
            var groups = Util.Get(Util.Get(command, "data"), "groups") as JArray;
            if (groups == null) return null;

            // Two groups can map to the same prefix ("Gemini 3 Pro", "Gemini 3 Flash"): one row per key, as in FromIde,
            // showing the worst usage and the earliest reset. Duplicate keys would break reset detection and the picker.
            var byKey = new Dictionary<string, Win>();
            var wins = new List<Win>();
            var gi = 0;
            foreach (var g in groups)
            {
                var prefix = GroupPrefix(Util.Str(Util.Get(g, "name")));
                var buckets = Util.Get(g, "buckets") as JArray;
                foreach (var b in buckets ?? new JArray())
                {
                    var window = Util.Str(Util.Get(b, "window")) ?? "";
                    var id = Util.Str(Util.Get(b, "id")) ?? "";
                    var weekly = window == "weekly" || id.IndexOf("weekly", StringComparison.OrdinalIgnoreCase) >= 0;
                    var fiveH = window == "5h" || id.IndexOf("5h", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!weekly && !fiveH) continue;
                    var frac = Util.Get(b, "remaining_fraction") ?? Util.Get(b, "remainingFraction");
                    if (frac == null) continue;                       // unknown usage must never look like "unused"
                    var f = frac.Value<double>();
                    if (f < 0 || f > 1) continue;
                    var reset = Util.ToMs(Util.Get(b, "reset_time") ?? Util.Get(b, "resetTime"));
                    if (reset.HasValue && reset.Value <= 0) reset = null; // 1970 = "window not started yet"
                    var used = Math.Round((1 - f) * 100);
                    var key = prefix + (weekly ? ":weekly" : ":5h");
                    Win existing;
                    if (byKey.TryGetValue(key, out existing))
                    {
                        if (used > existing.UsedPct) existing.UsedPct = used;
                        if (reset.HasValue && (!existing.ResetsAt.HasValue || reset.Value < existing.ResetsAt.Value)) existing.ResetsAt = reset;
                        continue;
                    }
                    var win = new Win
                    {
                        Key = key,
                        Label = (weekly ? "Weekly" : "5-hour") + " (" + prefix + ")",
                        Weekly = weekly,
                        Order = gi * 10 + (weekly ? 1 : 0),
                        UsedPct = used,
                        ResetsAt = reset,
                    };
                    byKey[key] = win;
                    wins.Add(win);
                }
                gi++;
            }
            return wins.OrderBy(w => w.Order).ToList();
        }

        static async Task<ProviderResult> FromCli()
        {
            var exe = FindCli();
            if (exe == null || !CliSignedIn()) return null;
            if (_cliFailedAt != 0 && Util.Now() - _cliFailedAt < CliRetryMs) return null;
            try
            {
                var text = await RunCli(exe, "-p /usage --output-format json --print-timeout 45s", CliTimeoutMs).ConfigureAwait(false);
                var wins = text == null ? null : ParseUsage(text);
                if (wins != null)
                {
                    _cliFailedAt = 0;
                    var good = new ProviderResult
                    {
                        Windows = wins,
                        Tip = wins.Count == 0 ? "No active usage yet (0% used)." : null,
                    };
                    _lastCli = good; _lastCliAt = Util.Now();
                    return good;
                }
                Util.Log("agy usage: no usable answer (timed out, failed or unexpected output)");
            }
            catch (Exception e) { Util.Log("agy usage: " + e.Message); }
            _cliFailedAt = Util.Now();
            return null;
        }

        // ---------------------------------------------------------------- running IDE (fallback)

        internal class Hub { public int Port; public string Csrf; }

        /// <summary>
        /// A hub file outlives a crash, and Windows reuses process ids. The process that wrote the file started before the
        /// file was last written; an unrelated program that got the same pid later started after it. The CSRF token is only
        /// sent to a port whose owner passes this check. The Process handle is always released.
        /// </summary>
        static bool IsHubProcessAlive(int pid, DateTime fileWrittenUtc)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return false;
                    return p.StartTime.ToUniversalTime() <= fileWrittenUtc.AddSeconds(5);
                }
            }
            catch { return false; }
        }

        internal static List<Hub> RunningHubs()
        {
            var list = new List<Hub>();
            var dir = Path.Combine(Root, "daemon");
            if (!Directory.Exists(dir)) return list;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("hub_*.json").OrderByDescending(x => x.LastWriteTimeUtc).Take(10))
            {
                try
                {
                    var j = Util.ReadJson(f.FullName);
                    var pid = Util.Get(j, "pid")?.Value<int>() ?? 0;
                    var port = Util.Get(j, "httpPort")?.Value<int>() ?? 0;
                    var csrf = Util.Str(Util.Get(j, "csrfToken"));
                    if (pid == 0 || port == 0 || string.IsNullOrEmpty(csrf)) continue;
                    if (!IsHubProcessAlive(pid, f.LastWriteTimeUtc)) continue; // that instance is gone (or its pid was reused)
                    list.Add(new Hub { Port = port, Csrf = csrf });
                }
                catch { /* half-written or foreign file: skip */ }
            }
            return list;
        }

        /// <summary>The IDE's local server reports one quota pool (the 5-hour limit).</summary>
        static async Task<ProviderResult> FromIde()
        {
            var hubs = RunningHubs();
            if (hubs.Count == 0) return null;
            JToken status = null;
            foreach (var h in hubs)
            {
                try
                {
                    var r = await Util.FetchJson("http://127.0.0.1:" + h.Port + Service, HttpMethod.Post,
                        new Dictionary<string, string> { { "X-Codeium-Csrf-Token", h.Csrf }, { "Connect-Protocol-Version", "1" } },
                        Util.Json(new JObject { { "metadata", new JObject { { "ideName", "antigravity" }, { "extensionName", "antigravity" }, { "locale", "en" } } } })).ConfigureAwait(false);
                    status = r.Ok ? Util.Get(r.Body, "userStatus") : null;
                    if (status != null) break;
                }
                catch { /* try the next instance */ }
            }
            if (status == null) return null;

            var now = Util.Now();
            var grouped = new Dictionary<string, Win>(); // (prefix + weekly) -> worst remaining + earliest reset
            var configs = Util.Get(Util.Get(status, "cascadeModelConfigData"), "clientModelConfigs") as JArray;
            foreach (var m in configs ?? new JArray())
            {
                var q = Util.Get(m, "quotaInfo");
                var frac = Util.Get(q, "remainingFraction");
                if (frac == null) continue;
                var f = frac.Value<double>();
                if (f < 0 || f > 1) continue;
                var resetStr = Util.Str(Util.Get(q, "resetTime"));
                var resets = string.IsNullOrEmpty(resetStr) ? null : Util.ToMs(new JValue(resetStr));
                if (resets.HasValue && resets.Value <= 0) resets = null;
                var weekly = resets.HasValue && resets.Value - now > 5.5 * 3600000;

                var modelName = Util.Str(Util.Get(m, "label")) ?? Util.Str(Util.Get(Util.Get(m, "modelOrAlias"), "model")) ?? "";
                var prefix = GroupPrefix(modelName);
                var key = prefix + (weekly ? ":weekly" : ":5h");
                var used = Math.Round((1 - f) * 100);
                var baseOrder = prefix == "Gemini" ? 0 : prefix == "Claude/GPT" ? 10 : 20;

                Win existing;
                if (!grouped.TryGetValue(key, out existing))
                {
                    grouped[key] = new Win
                    {
                        Key = key,
                        Label = prefix == "models" ? (weekly ? "Weekly limit" : "5-hour limit") : (weekly ? "Weekly" : "5-hour") + " (" + prefix + ")",
                        Weekly = weekly,
                        Order = baseOrder + (weekly ? 1 : 0),
                        UsedPct = used,
                        ResetsAt = resets,
                    };
                }
                else
                {
                    if (used > existing.UsedPct) existing.UsedPct = used;
                    if (resets.HasValue && (!existing.ResetsAt.HasValue || resets.Value < existing.ResetsAt.Value)) existing.ResetsAt = resets;
                }
            }
            var windows = grouped.Values.OrderBy(w => w.Order).ToList();
            if (windows.Count == 0) return null;
            return new ProviderResult { Windows = windows, Plan = Util.Str(Util.Get(Util.Get(status, "userTier"), "name")) };
        }

        /// <summary>
        /// The IDE only reports the 5-hour pool. While the CLI is unavailable, keep the weekly limits from its last good answer
        /// (they move slowly) as long as their reset is still ahead, and say so, instead of silently showing no weekly limit.
        /// </summary>
        internal static ProviderResult WithKnownWeekly(ProviderResult ide, ProviderResult last = null, long lastAt = 0, long now = 0)
        {
            last = last ?? _lastCli; lastAt = lastAt != 0 ? lastAt : _lastCliAt; now = now != 0 ? now : Util.Now();
            if (ide == null || last == null) return ide;
            var keep = last.Windows.Where(w => w.Weekly && (!w.ResetsAt.HasValue || w.ResetsAt.Value > now)
                                               && !ide.Windows.Any(x => x.Key == w.Key)).ToList();
            if (keep.Count == 0) return ide;
            ide.Windows = ide.Windows.Concat(keep).OrderBy(w => w.Order).ToList();
            var age = (now - lastAt) / 60000;
            ide.Tip = "Weekly limits are from the last CLI check " + (age < 1 ? "a moment" : age < 120 ? age + " min" : (age / 60) + " h") + " ago; 5-hour limits are live.";
            return ide;
        }

        // ---------------------------------------------------------------- entry point

        public static async Task<ProviderResult> Fetch(ProviderCfg cfg)
        {
            var cliTask = FromCli();
            var ideTask = FromIde(); // cheap (loopback), also gives the plan name
            await Task.WhenAll(cliTask, ideTask).ConfigureAwait(false);
            var cli = cliTask.Result;
            var ide = ideTask.Result;
            if (cli != null)
            {
                if (cli.Windows.Count == 0 && ide != null && ide.Windows.Count > 0) return ide;
                cli.Plan = ide?.Plan;
                return cli;
            }
            if (ide != null) return WithKnownWeekly(ide);

            var exe = FindCli();
            if (exe != null && !CliSignedIn())
                throw new NotConnected("The Antigravity CLI is not signed in. Run “agy” once and sign in to see its limits.");
            throw new NotConnected("Open Antigravity (or its “agy” CLI) to see its limits.");
        }
    }
}
