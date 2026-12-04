using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// Local server (127.0.0.1) so the Chrome extension can show the same data.
    /// Three layers of protection:
    ///  1. Host must be the local address (DNS rebinding).
    ///  2. Origin must be a browser extension (or absent with Sec-Fetch-Site: none).
    ///  3. Everything except /pair needs the secret X-AQ-Token. The extension gets the token once from /pair,
    ///     which only works for 2 minutes after the user picks "Pair Chrome extension" in the tray.
    /// </summary>
    public class LocalServer
    {
        readonly QuotaService _svc;
        readonly int _port;
        HttpListener _l;
        long _pairingUntil;

        public LocalServer(QuotaService svc, int port) { _svc = svc; _port = port; }

        public void StartPairing()
        {
            _pairingUntil = Util.Now() + 120000;
            _svc.Notifier("Pair Chrome extension", "Open the AI Quota popup in Chrome within the next 2 minutes.");
        }

        public void Start()
        {
            try
            {
                _l = new HttpListener();
                _l.Prefixes.Add("http://127.0.0.1:" + _port + "/");
                _l.Start();
            }
            catch (Exception e) { Util.Log("Local server: " + e.Message); return; }
            Task.Run(Loop);
        }

        public void Stop() { try { _l?.Close(); } catch { } }

        async Task Loop()
        {
            while (_l != null && _l.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _l.GetContextAsync().ConfigureAwait(false); }
                catch (Exception e)
                {
                    // One failed accept (a client that hung up, a cancelled request...) must not stop the server.
                    // Only leave when the listener itself is gone.
                    if (e is ObjectDisposedException || !Listening()) break;
                    Util.Log("server accept: " + e.Message);
                    await Task.Delay(100).ConfigureAwait(false);
                    continue;
                }
                var t = Task.Run(() => Handle(ctx));
            }
        }

        bool Listening() { try { return _l != null && _l.IsListening; } catch { return false; } }

        bool TokenOk(HttpListenerRequest req)
        {
            var t = req.Headers["X-AQ-Token"];
            var secret = _svc.Cfg.ApiToken;
            if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(secret)) return false;
            var a = Encoding.UTF8.GetBytes(t); var b = Encoding.UTF8.GetBytes(secret);
            if (a.Length != b.Length) return false;
            var diff = 0; // constant-time compare
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            if (diff != 0) return false;
            // The token belongs to the extension that was paired: another extension holding a copy is refused.
            // (Installs paired before this check existed have no bound origin yet: bind to the first one that shows up.)
            var origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin))
            {
                var bound = _svc.Cfg.PairedOrigin;
                if (string.IsNullOrEmpty(bound)) { _svc.Cfg.PairedOrigin = origin; _svc.Cfg.Save(); }
                else if (bound != origin) return false;
            }
            return true;
        }

        static void Send(HttpListenerContext ctx, int status, string body = null)
        {
            try
            {
                ctx.Response.StatusCode = status;
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                }
            }
            catch { }
            finally { try { ctx.Response.Close(); } catch { } }
        }

        async Task Handle(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                var origin = req.Headers["Origin"] ?? "";
                var fromExt = origin.StartsWith("chrome-extension://") || origin.StartsWith("extension://");
                // Chrome sends no Origin header on an extension's GET, only Sec-Fetch-Site: none.
                var noOriginExtGet = origin == "" && req.Headers["Sec-Fetch-Site"] == "none";
                var hostOk = Regex.IsMatch(req.Headers["Host"] ?? "", "^(127\\.0\\.0\\.1|localhost):" + _port + "$");
                if (!hostOk || !(fromExt || noOriginExtGet)) { Send(ctx, 403); return; }

                if (origin != "") ctx.Response.AddHeader("Access-Control-Allow-Origin", origin);
                ctx.Response.AddHeader("Access-Control-Allow-Headers", "Content-Type, X-AQ-Token");
                ctx.Response.AddHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                var path = req.Url.AbsolutePath;

                if (req.HttpMethod == "OPTIONS") { Send(ctx, 204); return; }

                if (req.HttpMethod == "POST" && path == "/pair")
                {
                    if (Util.Now() >= _pairingUntil) { Send(ctx, 403); return; }
                    // A real extension request always carries its Origin: a bare local request is not accepted here.
                    if (!fromExt) { Send(ctx, 403); return; }
                    _pairingUntil = 0; // one-shot
                    _svc.Cfg.PairedOrigin = origin;
                    _svc.Cfg.Save();
                    var extId = origin.Substring(origin.IndexOf("://", StringComparison.Ordinal) + 3).TrimEnd('/');
                    _svc.Notifier("Chrome extension connected", "Paired with extension " + (extId.Length > 8 ? extId.Substring(0, 8) + "…" : extId) + ".");
                    Send(ctx, 200, new JObject { { "token", _svc.Cfg.ApiToken } }.ToString(Newtonsoft.Json.Formatting.None));
                    return;
                }
                if (!TokenOk(req)) { Send(ctx, 401); return; }

                if (req.HttpMethod == "GET" && path == "/data") { Send(ctx, 200, _svc.ToDataJson().ToString(Newtonsoft.Json.Formatting.None)); return; }
                if (req.HttpMethod == "POST" && path == "/refresh") { await _svc.RefreshAll(true).ConfigureAwait(false); Send(ctx, 200, "{}"); return; }
                if (req.HttpMethod == "POST" && path == "/session")
                {
                    // From the Claude Code hook command (AIQuota.exe --session-hook).
                    string sbody;
                    using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) sbody = sr.ReadToEnd();
                    JObject sj;
                    try { sj = JObject.Parse(sbody); } catch { Send(ctx, 400); return; }
                    _svc.SessionEvent(sj);
                    Send(ctx, 200, "{}");
                    return;
                }
                if (req.HttpMethod == "POST" && path == "/action")
                {
                    string body;
                    using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                    JObject j;
                    try { j = JObject.Parse(body); } catch { Send(ctx, 400); return; }
                    var r = await _svc.DoAction(Util.Str(j["id"]), Util.Str(j["act"])).ConfigureAwait(false);
                    Send(ctx, 200, r.ToString(Newtonsoft.Json.Formatting.None));
                    return;
                }
                Send(ctx, 404);
            }
            catch (Exception e) { Util.Log("server: " + e.Message); Send(ctx, 500); }
        }
    }
}
