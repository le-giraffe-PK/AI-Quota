using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>The account is not signed in yet: shown as a neutral hint, not as a red error.</summary>
    public class NotConnected : Exception { public NotConnected(string m) : base(m) { } }

    /// <summary>The sign-in exists but is no longer valid.</summary>
    public class AuthError : Exception { public AuthError(string m) : base(m) { } }

    /// <summary>HTTP 429 rate limit: keep cached quota numbers and back off before retrying.</summary>
    public class RateLimitException : Exception
    {
        public long RetryAfterMs { get; private set; }
        public RateLimitException(string m, long retryAfterMs) : base(m) { RetryAfterMs = retryAfterMs; }
    }

    public class HttpResult
    {
        public bool Ok;
        public int Status;
        public JToken Body;
        public string Text;
        public int? RetryAfterSeconds;
    }

    /// <summary>Shared exponential 429 backoff (2m -> 4m -> 8m -> 16m -> 30m) keyed per provider/profile.</summary>
    public static class RateLimitBackoff
    {
        class State { public int Count; public long UntilMs; }
        static readonly ConcurrentDictionary<string, State> Map = new ConcurrentDictionary<string, State>(StringComparer.OrdinalIgnoreCase);

        public static void Check(string key, bool force)
        {
            if (force) { State ignored; Map.TryRemove(key, out ignored); return; }
            State s;
            if (Map.TryGetValue(key, out s))
            {
                var rem = s.UntilMs - Util.Now();
                if (rem > 0)
                    throw new RateLimitException("Rate limited — retrying in " + Logic.FmtDur(rem) + ".", rem);
            }
        }

        public static void Clear(string key) { State ignored; Map.TryRemove(key, out ignored); }

        public static RateLimitException Hit(string key, int? retryAfterSec, string providerName)
        {
            var s = Map.AddOrUpdate(key,
                _ => new State { Count = 1 },
                (_, prev) => new State { Count = Math.Min(prev.Count + 1, 10) });
            long expMs = 120000L * (1L << Math.Min(s.Count - 1, 4));
            if (expMs > 30L * 60000) expMs = 30L * 60000;
            long headerMs = retryAfterSec.HasValue && retryAfterSec.Value > 0 ? retryAfterSec.Value * 1000L : 0;
            var delayMs = Math.Max(expMs, headerMs);
            s.UntilMs = Util.Now() + delayMs;
            return new RateLimitException(providerName + " rate limited (429) — retrying in " + Logic.FmtDur(delayMs) + ".", delayMs);
        }
    }

    public static class Util
    {
        static readonly HttpClient Http = CreateClient();

        static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            return new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        }

        public static long Now() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        /// <summary>Expands %VARS% and a leading ~ (same behaviour as the old Node version).</summary>
        public static string Expand(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            if (p == "~" || p.StartsWith("~\\") || p.StartsWith("~/"))
                p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p.Substring(1);
            return Environment.ExpandEnvironmentVariables(p);
        }

        /// <summary>Full, case-insensitive-comparable path with no trailing separator.</summary>
        public static string NormPath(string p)
        {
            try { return Path.GetFullPath(Expand(p ?? "")).TrimEnd('\\', '/').ToLowerInvariant(); }
            catch { return (p ?? "").ToLowerInvariant(); }
        }

        /// <summary>Reads a file even while another program (Claude Code, Codex...) has it open.</summary>
        public static string ReadAllTextShared(string file)
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                return sr.ReadToEnd();
        }

        /// <summary>
        /// Parses JSON without turning date-looking strings into DateTime. Otherwise the time zone is lost,
        /// and a file we write back would have its timestamps silently reformatted.
        /// </summary>
        public static JToken ParseJson(string text)
        {
            using (var sr = new StringReader(text))
            using (var jr = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None })
                return JToken.ReadFrom(jr);
        }

        public static JObject ReadJson(string file)
        {
            return (JObject)ParseJson(ReadAllTextShared(file).TrimStart('﻿'));
        }

        /// <summary>
        /// Safe child lookup: null when the token is not an object, the key is missing, or the value is a JSON null.
        /// (token?["key"] only guards a C# null; indexing a JSON null or a string throws.)
        /// </summary>
        public static JToken Get(JToken t, string key)
        {
            var o = t as JObject;
            JToken v;
            if (o == null || !o.TryGetValue(key, out v) || v.Type == JTokenType.Null) return null;
            return v;
        }

        /// <summary>Safe write: temp file first, then swap, so a crash never leaves a half-written file.</summary>
        public static void WriteJson(string file, JToken obj)
        {
            var tmp = file + ".aq-tmp";
            try
            {
                File.WriteAllText(tmp, obj.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(tmp, file, null);
                else File.Move(tmp, file);
            }
            catch
            {
                try { File.Delete(tmp); } catch { } // do not leave a half-finished copy next to the real file
                throw;
            }
        }

        // ---- single-use refresh tokens must never be lost ----
        // The server rotates the refresh token the moment we use it. If writing the new tokens back fails (file held open by
        // Claude Code / Codex, an antivirus scan...), the file still has the revoked token. So the write is retried, and if it
        // still fails the new content is kept in memory (and in a side file) and written again on the next read.
        class PendingWrite { public JObject Json; public string StaleKey; }
        static readonly ConcurrentDictionary<string, PendingWrite> Pending = new ConcurrentDictionary<string, PendingWrite>(StringComparer.OrdinalIgnoreCase);

        /// <param name="staleKey">The refresh token the file holds right now (the one that was just used up).</param>
        /// <returns>True when the file was written.</returns>
        public static async Task<bool> WriteJsonRetry(string file, JObject obj, string staleKey)
        {
            Exception last = null;
            for (var i = 0; i < 6; i++)
            {
                try
                {
                    WriteJson(file, obj);
                    PendingWrite ignored; Pending.TryRemove(file, out ignored);
                    try { File.Delete(file + ".aq-pending"); } catch { }
                    return true;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    last = e;
                    if (i < 5) await Task.Delay(250 * (i + 1)).ConfigureAwait(false);
                }
            }
            Pending[file] = new PendingWrite { Json = (JObject)obj.DeepClone(), StaleKey = staleKey };
            Log("could not save refreshed sign-in to " + Path.GetFileName(file) + " (" + (last == null ? "?" : last.Message) + "); kept in memory, will retry");
            try { File.WriteAllText(file + ".aq-pending", obj.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false)); } catch { }
            return false;
        }

        /// <summary>
        /// If an earlier write failed and the file still holds the used-up token, returns the newer content (and tries to
        /// write it again). Returns null when nothing is pending or somebody else has updated the file since.
        /// </summary>
        /// <param name="currentKey">The refresh token in the file as it is now.</param>
        public static async Task<JObject> RecoverPending(string file, string currentKey)
        {
            PendingWrite p;
            if (!Pending.TryGetValue(file, out p)) return null;
            if (!string.Equals(currentKey, p.StaleKey, StringComparison.Ordinal))
            {
                Pending.TryRemove(file, out p); // Claude Code / Codex wrote its own newer tokens: theirs win
                try { File.Delete(file + ".aq-pending"); } catch { }
                return null;
            }
            await WriteJsonRetry(file, p.Json, p.StaleKey).ConfigureAwait(false);
            return p.Json;
        }

        public static long? ToMs(JToken v)
        {
            if (v == null || v.Type == JTokenType.Null) return null;
            if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float)
            {
                var n = v.Value<double>();
                return (long)(n < 1e12 ? n * 1000 : n);
            }
            if (v.Type == JTokenType.Date)
            {
                // Already parsed by someone: convert the value itself, not a culture-specific string.
                var val = ((JValue)v).Value;
                if (val is DateTimeOffset) return ((DateTimeOffset)val).ToUnixTimeMilliseconds();
                if (val is DateTime)
                {
                    var dt = (DateTime)val;
                    if (dt.Kind == DateTimeKind.Unspecified) dt = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                    return new DateTimeOffset(dt).ToUnixTimeMilliseconds();
                }
            }
            DateTimeOffset d;
            if (DateTimeOffset.TryParse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out d))
                return d.ToUnixTimeMilliseconds();
            return null;
        }

        public static string Str(JToken t) { return t == null || t.Type == JTokenType.Null ? null : t.ToString(); }

        public static string Capitalize(string s)
        {
            return string.IsNullOrEmpty(s) ? null : char.ToUpperInvariant(s[0]) + s.Substring(1);
        }

        public static async Task<HttpResult> FetchJson(string url, HttpMethod method = null, IDictionary<string, string> headers = null, HttpContent content = null)
        {
            using (var req = new HttpRequestMessage(method ?? HttpMethod.Get, url))
            {
                if (headers != null) foreach (var h in headers) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
                if (content != null) req.Content = content;
                using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    JToken body = null;
                    try { body = string.IsNullOrWhiteSpace(text) ? null : ParseJson(text); } catch { body = null; }
                    int? retryAfter = null;
                    var ra = resp.Headers.RetryAfter;
                    if (ra != null)
                    {
                        if (ra.Delta.HasValue) retryAfter = (int)Math.Ceiling(ra.Delta.Value.TotalSeconds);
                        else if (ra.Date.HasValue) retryAfter = (int)Math.Ceiling((ra.Date.Value - DateTimeOffset.UtcNow).TotalSeconds);
                    }
                    return new HttpResult { Ok = resp.IsSuccessStatusCode, Status = (int)resp.StatusCode, Body = body, Text = text, RetryAfterSeconds = retryAfter };
                }
            }
        }

        public static StringContent Json(JToken body)
        {
            return new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
        }

        public static void Log(string msg)
        {
            try { System.Diagnostics.Debug.WriteLine("[AI Quota] " + msg); } catch { }
            try
            {
                var dir = AppConfig.DataDir;
                Directory.CreateDirectory(dir);
                var f = Path.Combine(dir, "app.log");
                // Keep the log small.
                if (File.Exists(f) && new FileInfo(f).Length > 200 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("s") + " " + msg + Environment.NewLine);
            }
            catch { }
        }
    }
}
