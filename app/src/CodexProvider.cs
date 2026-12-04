using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// ChatGPT / Codex: reads the Codex CLI sign-in (%USERPROFILE%\.codex\auth.json).
    /// 1) Asks the usage endpoint the Codex usage page uses.
    /// 2) If that fails, falls back to the limits Codex itself writes into its recent session files.
    /// </summary>
    public static class CodexProvider
    {
        const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

        public static string HomeDir(ProviderCfg cfg) { return Home(cfg); }

        static string Home(ProviderCfg cfg)
        {
            var h = cfg?.Home;
            if (string.IsNullOrWhiteSpace(h)) h = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(h)) h = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            return Util.Expand(h);
        }

        static string LabelFor(double? seconds, string fallback)
        {
            if (!seconds.HasValue || seconds.Value == 0) return fallback;
            if (seconds.Value <= 6 * 3600) return Math.Round(seconds.Value / 3600) + "-hour limit";
            if (seconds.Value >= 6 * 86400) return "Weekly limit";
            return Math.Round(seconds.Value / 86400) + "-day limit";
        }

        static Win FromWindow(JToken w, string key, string fallback)
        {
            if (w == null || w.Type != JTokenType.Object) return null;
            // Unknown usage must never look like "unused": without a number the window is skipped.
            var up = w["used_percent"];
            double used;
            if (up != null && (up.Type == JTokenType.Float || up.Type == JTokenType.Integer)) used = up.Value<double>();
            else if (up == null || !double.TryParse(Util.Str(up), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out used)) return null;
            if (double.IsNaN(used) || double.IsInfinity(used)) return null;

            double? secs = w["limit_window_seconds"]?.Value<double?>();
            if (secs == null && w["window_minutes"] != null && w["window_minutes"].Type != JTokenType.Null) secs = w["window_minutes"].Value<double>() * 60;
            var resetsAt = Util.ToMs(w["reset_at"] ?? w["resets_at"]);
            if (resetsAt == null && w["reset_after_seconds"] != null && w["reset_after_seconds"].Type != JTokenType.Null)
                resetsAt = Util.Now() + (long)(w["reset_after_seconds"].Value<double>() * 1000);
            if (resetsAt == null && w["resets_in_seconds"] != null && w["resets_in_seconds"].Type != JTokenType.Null)
                resetsAt = Util.Now() + (long)(w["resets_in_seconds"].Value<double>() * 1000);
            return new Win
            {
                Key = key,
                Label = LabelFor(secs, fallback),
                Weekly = secs.HasValue && secs.Value != 0 ? secs.Value >= 6 * 86400 : key == "secondary",
                UsedPct = used,
                ResetsAt = resetsAt,
            };
        }

        static JObject ReadTokens(string file, out JObject whole)
        {
            whole = null;
            try { whole = Util.ReadJson(file); } catch { return null; } // the file may be mid-write
            var t = whole["tokens"] as JObject;
            return t != null && !string.IsNullOrEmpty(Util.Str(t["access_token"])) ? t : null;
        }

        /// <summary>The file's content, or the newer tokens we could not write into it earlier (see Util.WriteJsonRetry).</summary>
        static async Task<JObject> WithPending(string file, JObject json)
        {
            if (json == null) return null;
            var pend = await Util.RecoverPending(file, Util.Str(Util.Get(json["tokens"], "refresh_token"))).ConfigureAwait(false);
            return pend ?? json;
        }

        /// <summary>The refresh token the file itself holds right now (not a copy we kept in memory).</summary>
        static string FileRefreshKey(string file, string fallback)
        {
            try { return Util.Str(Util.Get(Util.ReadJson(file)["tokens"], "refresh_token")) ?? fallback; } catch { return fallback; }
        }

        /// <summary>
        /// The refresh token is single-use and shared with the Codex CLI. So: look at the file first (the CLI may
        /// have refreshed already), and after the network call look again; write back only the keys we own.
        /// Returns the tokens that should be used from now on.
        /// </summary>
        static async Task<JObject> RefreshTokens(string file, JObject tokens)
        {
            var usedAccess = Util.Str(tokens["access_token"]);
            JObject whole;
            var latest = ReadTokens(file, out whole);
            var withPending = await WithPending(file, whole).ConfigureAwait(false);
            if (withPending != whole) { whole = withPending; latest = whole["tokens"] as JObject; }
            if (latest != null && Util.Str(latest["access_token"]) != usedAccess) return latest; // the CLI already refreshed

            var r = await Util.FetchJson("https://auth.openai.com/oauth/token", HttpMethod.Post, null,
                Util.Json(new JObject
                {
                    { "client_id", ClientId }, { "grant_type", "refresh_token" },
                    { "refresh_token", Util.Str(tokens["refresh_token"]) }, { "scope", "openid profile email" },
                })).ConfigureAwait(false);
            var access = Util.Str(Util.Get(r.Body, "access_token"));
            if (!r.Ok || string.IsNullOrEmpty(access)) throw new AuthError("The Codex sign-in expired. Run “codex login”.");

            // If the CLI wrote new tokens while we waited for the network, keep theirs.
            latest = ReadTokens(file, out whole);
            withPending = await WithPending(file, whole).ConfigureAwait(false);
            if (withPending != whole) { whole = withPending; latest = whole["tokens"] as JObject; }
            if (latest != null && Util.Str(latest["access_token"]) != usedAccess) return latest;

            var next = (JObject)(latest ?? tokens).DeepClone();
            next["access_token"] = access;
            if (!string.IsNullOrEmpty(Util.Str(Util.Get(r.Body, "refresh_token")))) next["refresh_token"] = r.Body["refresh_token"];
            if (!string.IsNullOrEmpty(Util.Str(Util.Get(r.Body, "id_token")))) next["id_token"] = r.Body["id_token"];
            var merged = whole != null ? (JObject)whole.DeepClone() : new JObject();
            merged["tokens"] = next;
            merged["last_refresh"] = DateTime.UtcNow.ToString("o");
            // A failed write is retried and never loses the new tokens (see Util.WriteJsonRetry).
            await Util.WriteJsonRetry(file, merged, FileRefreshKey(file, Util.Str((latest ?? tokens)["refresh_token"]))).ConfigureAwait(false);
            return next;
        }

        static string JwtEmail(string jwt)
        {
            try
            {
                var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
                part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
                var payload = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(part)));
                return Util.Str(payload["email"]);
            }
            catch { return null; }
        }

        static async Task<ProviderResult> FromApi(string dir, bool force)
        {
            var backoffKey = "codex:" + Util.NormPath(dir);
            RateLimitBackoff.Check(backoffKey, force);
            var file = Path.Combine(dir, "auth.json");
            if (!File.Exists(file)) throw new NotConnected("No Codex sign-in found. Install the Codex CLI and run “codex login”.");
            var json = await WithPending(file, Util.ReadJson(file)).ConfigureAwait(false);
            var tokens = json["tokens"] as JObject;
            if (tokens == null || string.IsNullOrEmpty(Util.Str(tokens["access_token"])))
                throw new AuthError("Codex is signed in with an API key, not a ChatGPT account.");

            Func<Task<HttpResult>> get = () =>
            {
                var h = new Dictionary<string, string>
                {
                    { "Authorization", "Bearer " + Util.Str(tokens["access_token"]) },
                    { "User-Agent", "codex_cli_rs (ai-quota-widget)" },
                    { "Accept", "application/json" },
                };
                if (!string.IsNullOrEmpty(Util.Str(tokens["account_id"]))) h["ChatGPT-Account-Id"] = Util.Str(tokens["account_id"]);
                return Util.FetchJson("https://chatgpt.com/backend-api/wham/usage", null, h);
            };
            var r = await get().ConfigureAwait(false);
            if (r.Status == 401 && !string.IsNullOrEmpty(Util.Str(tokens["refresh_token"])))
            {
                tokens = await RefreshTokens(file, tokens).ConfigureAwait(false);
                r = await get().ConfigureAwait(false);
            }
            if (r.Status == 429) throw RateLimitBackoff.Hit(backoffKey, r.RetryAfterSeconds, "ChatGPT · Codex");
            if (!r.Ok || r.Body == null) throw new Exception("ChatGPT responded " + r.Status);
            RateLimitBackoff.Clear(backoffKey);

            var rl = Util.Get(r.Body, "rate_limit");
            var windows = new[] { FromWindow(Util.Get(rl, "primary_window"), "primary", "5-hour limit"), FromWindow(Util.Get(rl, "secondary_window"), "secondary", "Weekly limit") }
                .Where(w => w != null).ToList();
            // The windows were there but none had a usable number: let Fetch fall back to the session files.
            if (windows.Count == 0 && (Util.Get(rl, "primary_window") != null || Util.Get(rl, "secondary_window") != null))
                throw new Exception("ChatGPT returned limits without usage numbers.");
            var plan = Util.Capitalize(Util.Str(Util.Get(r.Body, "plan_type")));
            var email = JwtEmail(Util.Str(tokens["id_token"]) ?? "");
            // Free resets from OpenAI: available = what you have, applicable = what can be applied right now.
            var rc = Util.Get(r.Body, "rate_limit_reset_credits");
            ResetCredits credits = null;
            if (rc != null && rc.Type == JTokenType.Object)
                credits = new ResetCredits { Available = rc["available_count"]?.Value<int?>() ?? 0, Applicable = rc["applicable_available_count"]?.Value<int?>() ?? 0 };
            return new ProviderResult { Windows = windows, Plan = plan, Detail = email, ResetCredits = credits };
        }

        /// <summary>Fallback: the newest "rate_limits" entry from Codex's own session files.</summary>
        static ProviderResult FromSessions(string dir)
        {
            var root = Path.Combine(dir, "sessions");
            if (!Directory.Exists(root)) return null;
            var files = new DirectoryInfo(root).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(5).ToList();
            foreach (var f in files)
            {
                var lines = Util.ReadAllTextShared(f.FullName).Trim().Split('\n').Reverse();
                foreach (var line in lines)
                {
                    if (!line.Contains("rate_limits")) continue;
                    try
                    {
                        var j = (JObject)Util.ParseJson(line);
                        var rl = j["payload"]?["rate_limits"] ?? j["rate_limits"] ?? j["msg"]?["rate_limits"];
                        if (rl == null) continue;
                        var ts = Util.ToMs(j["timestamp"]) ?? new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        // "resets_in_seconds" counts from the moment the line was written.
                        Func<JToken, JToken> fix = (w) =>
                        {
                            if (w is JObject o && o["resets_in_seconds"] != null && o["resets_at"] == null)
                            {
                                var c = (JObject)o.DeepClone();
                                c["resets_at"] = ts + (long)(o["resets_in_seconds"].Value<double>() * 1000);
                                return c;
                            }
                            return w;
                        };
                        var windows = new[] { FromWindow(fix(rl["primary"]), "primary", "5-hour limit"), FromWindow(fix(rl["secondary"]), "secondary", "Weekly limit") }
                            .Where(w => w != null).ToList();
                        if (windows.Count > 0) return new ProviderResult { Windows = windows, UpdatedAt = ts };
                    }
                    catch { /* next line */ }
                }
            }
            return null;
        }

        public static async Task<ProviderResult> Fetch(ProviderCfg cfg, bool force = false)
        {
            var dir = Home(cfg);
            try { return await FromApi(dir, force).ConfigureAwait(false); }
            catch (RateLimitException) { throw; }
            catch
            {
                var s = FromSessions(dir);
                if (s != null) { s.Detail = "from the latest session"; return s; }
                throw;
            }
        }
    }
}
