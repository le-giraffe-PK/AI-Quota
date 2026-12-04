using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// Claude: reads Claude Code's sign-in from each profile folder (&lt;folder&gt;\.credentials.json)
    /// and asks the same endpoint the /usage command uses.
    /// </summary>
    public static class ClaudeProvider
    {
        const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        static readonly string[] TokenUrls = { "https://console.anthropic.com/v1/oauth/token", "https://platform.claude.com/v1/oauth/token" };
        const string UA = "claude-code/2.0.0 (ai-quota-widget)";

        static readonly Dictionary<string, KeyValuePair<string, int>> Labels = new Dictionary<string, KeyValuePair<string, int>>
        {
            { "five_hour", new KeyValuePair<string, int>("5-hour limit", 0) },
            { "seven_day", new KeyValuePair<string, int>("Week — all models", 1) },
            { "seven_day_opus", new KeyValuePair<string, int>("Week — Opus", 2) },
            { "seven_day_sonnet", new KeyValuePair<string, int>("Week — Sonnet", 3) },
        };

        // The email is cached per profile folder so we do not ask on every refresh. The entry expires, and
        // is dropped on "Sign in", so a re-login with another account in the same folder shows the new email.
        static readonly ConcurrentDictionary<string, KeyValuePair<string, long>> EmailCache = new ConcurrentDictionary<string, KeyValuePair<string, long>>();
        const long EmailTtlMs = 30 * 60 * 1000;

        public static void ForgetEmail(string dir) { KeyValuePair<string, long> ignored; EmailCache.TryRemove(dir ?? "", out ignored); }

        class Creds { public string File; public JObject Json; public JObject O; }

        public static string CredFile(string dir) { return Path.Combine(Util.Expand(dir), ".credentials.json"); }

        /// <summary>The file's content, or the newer tokens we could not write into it earlier (see Util.WriteJsonRetry).</summary>
        static async Task<JObject> WithPending(string file, JObject json)
        {
            if (json == null) return null;
            var pend = await Util.RecoverPending(file, Util.Str(Util.Get(json["claudeAiOauth"], "refreshToken"))).ConfigureAwait(false);
            return pend ?? json;
        }

        static async Task<Creds> LoadCreds(string dir)
        {
            var file = CredFile(dir);
            if (!File.Exists(file))
                throw new NotConnected("This account is not signed in yet. Click “Sign in” and log in once.");
            var json = await WithPending(file, Util.ReadJson(file)).ConfigureAwait(false);
            var o = json["claudeAiOauth"] as JObject;
            if (o == null || string.IsNullOrEmpty(Util.Str(o["accessToken"])))
                throw new AuthError("This profile has no Claude subscription sign-in. Click “Sign in”.");
            return new Creds { File = file, Json = json, O = o };
        }

        static bool StillValid(JObject o)
        {
            return o != null && !string.IsNullOrEmpty(Util.Str(o["accessToken"])) && (o["expiresAt"]?.Value<long?>() ?? 0) > Util.Now() + 60000;
        }

        /// <summary>The refresh token the file itself holds right now (not a copy we kept in memory).</summary>
        static string FileRefreshKey(string file, string fallback)
        {
            try { return Util.Str(Util.Get(Util.ReadJson(file)["claudeAiOauth"], "refreshToken")) ?? fallback; } catch { return fallback; }
        }

        static async Task<JObject> ReadAll(string file)
        {
            JObject j;
            try { j = Util.ReadJson(file); } catch { return null; } // the file may be mid-write
            return await WithPending(file, j).ConfigureAwait(false);
        }

        /// <summary>
        /// Claude Code's refresh token is single-use. Always re-read the file and work from the newest copy,
        /// and write back only the claudeAiOauth key so nothing else Claude Code stored is lost.
        /// </summary>
        static async Task Refresh(Creds c)
        {
            var latest = await ReadAll(c.File).ConfigureAwait(false);
            var fresh = latest?["claudeAiOauth"] as JObject;
            if (fresh != null && !string.IsNullOrEmpty(Util.Str(fresh["accessToken"])) && Util.Str(fresh["accessToken"]) != Util.Str(c.O["accessToken"]))
            {
                c.Json = latest; c.O = fresh;
                if (StillValid(fresh)) return; // Claude Code already refreshed: use its token
            }
            var rt = Util.Str(c.O["refreshToken"]);
            if (string.IsNullOrEmpty(rt)) throw new AuthError("The sign-in expired. Click “Sign in” and run /login.");

            var usedAccess = Util.Str(c.O["accessToken"]);
            HttpResult last = null;
            foreach (var url in TokenUrls)
            {
                var r = await Util.FetchJson(url, HttpMethod.Post,
                    new Dictionary<string, string> { { "User-Agent", UA } },
                    Util.Json(new JObject { { "grant_type", "refresh_token" }, { "refresh_token", rt }, { "client_id", ClientId } })).ConfigureAwait(false);
                var newAccess = Util.Str(Util.Get(r.Body, "access_token"));
                if (r.Ok && !string.IsNullOrEmpty(newAccess))
                {
                    // If Claude Code wrote fresh tokens while we waited for the network, keep theirs.
                    var now = await ReadAll(c.File).ConfigureAwait(false);
                    var nowO = now?["claudeAiOauth"] as JObject;
                    if (nowO != null && Util.Str(nowO["accessToken"]) != usedAccess && StillValid(nowO))
                    {
                        c.Json = now; c.O = nowO; return;
                    }
                    var next = (JObject)(nowO ?? c.O).DeepClone();
                    next["accessToken"] = newAccess;
                    var newRefresh = Util.Str(r.Body["refresh_token"]);
                    if (!string.IsNullOrEmpty(newRefresh)) next["refreshToken"] = newRefresh;
                    var exp = r.Body["expires_in"];
                    if (exp != null && exp.Type != JTokenType.Null) next["expiresAt"] = Util.Now() + exp.Value<long>() * 1000;
                    var merged = (JObject)(now ?? c.Json).DeepClone();
                    merged["claudeAiOauth"] = next;
                    // Claude Code keeps working with the new tokens. A failed write is retried and never loses them.
                    await Util.WriteJsonRetry(c.File, merged, FileRefreshKey(c.File, Util.Str((nowO ?? c.O)["refreshToken"]))).ConfigureAwait(false);
                    c.Json = merged; c.O = next;
                    return;
                }
                last = r;
            }
            throw new AuthError("The sign-in expired (" + (last?.Status) + "). Click “Sign in” and run /login.");
        }

        static async Task<HttpResult> Call(Creds c, string url)
        {
            Func<Task<HttpResult>> doIt = () => Util.FetchJson(url, null, new Dictionary<string, string>
            {
                { "Authorization", "Bearer " + Util.Str(c.O["accessToken"]) },
                { "anthropic-beta", "oauth-2025-04-20" },
                { "User-Agent", UA },
            });
            var hasRefresh = !string.IsNullOrEmpty(Util.Str(c.O["refreshToken"]));
            var expiresAt = c.O["expiresAt"]?.Value<long?>();
            if (expiresAt.HasValue && expiresAt.Value < Util.Now() + 60000 && hasRefresh) await Refresh(c).ConfigureAwait(false);
            var r = await doIt().ConfigureAwait(false);
            // Only 401 means "bad token". A 403 is a permission/plan problem: refreshing would not help
            // (and would burn the single-use refresh token on every poll).
            if (r.Status == 401 && !string.IsNullOrEmpty(Util.Str(c.O["refreshToken"])))
            {
                await Refresh(c).ConfigureAwait(false);
                r = await doIt().ConfigureAwait(false);
            }
            return r;
        }

        public static async Task<ProviderResult> Fetch(Profile profile, bool force = false)
        {
            if (string.IsNullOrWhiteSpace(profile.Dir))
                throw new NotConnected("This account has no folder set. Choose one in Settings.");
            var backoffKey = "claude:" + Util.NormPath(profile.Dir);
            RateLimitBackoff.Check(backoffKey, force);
            var c = await LoadCreds(profile.Dir).ConfigureAwait(false);
            var r = await Call(c, "https://api.anthropic.com/api/oauth/usage").ConfigureAwait(false);
            if (r.Status == 429) throw RateLimitBackoff.Hit(backoffKey, r.RetryAfterSeconds, "Claude");
            if (!r.Ok)
            {
                // "error" may be an object with a message, or just a string.
                var err = Util.Get(r.Body, "error");
                var msg = err is JObject ? Util.Str(Util.Get(err, "message")) : Util.Str(err);
                throw new Exception(("Claude responded " + r.Status + ". " + msg).Trim());
            }
            RateLimitBackoff.Clear(backoffKey);

            var windows = new List<Win>();
            var body = r.Body as JObject;
            if (body != null)
            {
                foreach (var kv in body)
                {
                    var v = kv.Value as JObject;
                    var util = v?["utilization"];
                    if (util == null || (util.Type != JTokenType.Float && util.Type != JTokenType.Integer)) continue;
                    KeyValuePair<string, int> lab;
                    var known = Labels.TryGetValue(kv.Key, out lab);
                    windows.Add(new Win
                    {
                        Key = kv.Key,
                        Label = known ? lab.Key : kv.Key.Replace('_', ' '),
                        Weekly = kv.Key.StartsWith("seven_day"),
                        Order = known ? lab.Value : 9,
                        UsedPct = util.Value<double>(),
                        ResetsAt = Util.ToMs(v["resets_at"]),
                    });
                }
            }
            windows = windows.OrderBy(w => w.Order).ToList();

            string email = null;
            KeyValuePair<string, long> cached;
            if (EmailCache.TryGetValue(profile.Dir, out cached) && Util.Now() - cached.Value < EmailTtlMs) email = cached.Key;
            else
            {
                try
                {
                    var p = await Call(c, "https://api.anthropic.com/api/oauth/profile").ConfigureAwait(false);
                    var acct = Util.Get(p.Body, "account");
                    email = Util.Str(Util.Get(acct, "email_address")) ?? Util.Str(Util.Get(acct, "email"));
                    if (!string.IsNullOrEmpty(email)) EmailCache[profile.Dir] = new KeyValuePair<string, long>(email, Util.Now());
                }
                catch { /* optional */ }
            }

            return new ProviderResult { Windows = windows, Plan = Util.Capitalize(Util.Str(c.O["subscriptionType"])), Detail = email };
        }
    }
}
