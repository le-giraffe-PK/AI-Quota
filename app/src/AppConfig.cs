using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace AIQuota
{
    public class Profile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Dir { get; set; }
    }

    public class ProviderCfg
    {
        public bool Enabled { get; set; } = true;
        public string Name { get; set; }
        public string Home { get; set; } = "";
    }

    public class Bounds
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public class ResetSeen
    {
        public int Available { get; set; }
        public long Since { get; set; }
    }

    /// <summary>Settings file: %APPDATA%\AI Quota\config.json (same file the old Electron version used).</summary>
    public class AppConfig
    {
        public List<Profile> ClaudeProfiles { get; set; } = new List<Profile>
        {
            new Profile { Id = "claude-1", Name = "Claude — Account 1", Dir = "%USERPROFILE%\\.claude" },
            new Profile { Id = "claude-2", Name = "Claude — Account 2", Dir = "%USERPROFILE%\\.claude-account2" },
        };
        public ProviderCfg Codex { get; set; } = new ProviderCfg { Name = "ChatGPT · Codex" };
        public ProviderCfg Antigravity { get; set; } = new ProviderCfg { Name = "Antigravity" };
        public int RefreshMinutes { get; set; } = 5;
        public bool AlwaysOnTop { get; set; } = true;
        public bool StartWithWindows { get; set; } = true;
        public bool CloseToTray { get; set; } = true;
        public bool Notify { get; set; } = true;
        /// <summary>Alert when an AI session needs me (permission, question) or finishes a long task.</summary>
        public bool NotifySessions { get; set; } = true;
        /// <summary>"auto" (follow Windows) | "light" | "dark".</summary>
        public string Theme { get; set; } = "auto";
        public List<string> Hidden { get; set; } = new List<string>();
        public List<string> CardOrder { get; set; } = new List<string>();
        public Bounds Bounds { get; set; }
        public int Layout { get; set; }
        public Dictionary<string, ResetSeen> ResetSeen { get; set; } = new Dictionary<string, ResetSeen>();
        public string ApiToken { get; set; }
        /// <summary>Origin (chrome-extension://id) of the extension that was paired; the token is only valid from it.</summary>
        public string PairedOrigin { get; set; }

        // Keys written by other versions are kept, not dropped.
        [JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; }

        // ---- storage ----
        public static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AI Quota");
        public static string File { get { return Path.Combine(DataDir, "config.json"); } }
        /// <summary>True for a copy started with --data-dir (tests): it must not touch the real Windows startup entry.</summary>
        public static bool IsTestInstance;

        /// <summary>Serializes saving, and any change to the lists/dictionaries that Save writes.</summary>
        public static readonly object Gate = new object();

        /// <summary>
        /// True when config.json exists but could not be read (locked, access denied) even after retrying. This copy then
        /// only holds defaults, so it must never be written over the user's real file.
        /// </summary>
        [JsonIgnore] public bool NoPersist { get; set; }

        public static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            ObjectCreationHandling = ObjectCreationHandling.Replace, // lists with defaults are replaced, not appended to
            Formatting = Formatting.Indented,
        };

        /// <param name="persist">
        /// False for the short-lived hook process: it only reads. It never writes config.json, so it can never
        /// overwrite settings or invent a new pairing token while the app is saving the file at the same moment.
        /// </param>
        public static AppConfig Load(bool persist = true)
        {
            AppConfig c = null;
            string text = null;
            var ioFailed = false;
            if (System.IO.File.Exists(File))
            {
                // The app may be replacing the file right now (File.Replace): a short wait and another try is enough.
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    try { text = Util.ReadAllTextShared(File); ioFailed = false; break; }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        ioFailed = true;
                        if (attempt < 5) System.Threading.Thread.Sleep(100 * (attempt + 1));
                        else Util.Log("config locked, using defaults without saving: " + e.Message);
                    }
                    catch (Exception e) { ioFailed = true; Util.Log("config unreadable: " + e.Message); break; }
                }
                if (text != null)
                {
                    try { c = JsonConvert.DeserializeObject<AppConfig>(text, Json); }
                    catch (Exception e) { Util.Log("config unreadable: " + e.Message); c = null; }
                    // A file that exists but cannot be used (truncated, hand-edited with a typo...) is never silently
                    // thrown away: keep a copy next to it, and keep the pairing token so the extension stays paired.
                    if (c == null && text.Trim().Length > 0)
                    {
                        try { System.IO.File.Copy(File, File + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); } catch { }
                    }
                }
            }
            var recovered = c == null;
            if (c == null) c = new AppConfig();
            if (ioFailed) c.NoPersist = true; // we know nothing about the real settings: leave the file alone
            if (recovered && text != null)
            {
                var tk = Regex.Match(text, "\"apiToken\"\\s*:\\s*\"([0-9a-fA-F]{16,})\"");
                if (tk.Success) c.ApiToken = tk.Groups[1].Value;
                var po = Regex.Match(text, "\"pairedOrigin\"\\s*:\\s*\"([^\"]+)\"");
                if (po.Success) c.PairedOrigin = po.Groups[1].Value;
            }
            if (c.ClaudeProfiles == null || c.ClaudeProfiles.Count == 0) c.ClaudeProfiles = new AppConfig().ClaudeProfiles;
            if (c.Codex == null) c.Codex = new ProviderCfg { Name = "ChatGPT · Codex" };
            if (c.Antigravity == null) c.Antigravity = new ProviderCfg { Name = "Antigravity" };
            c.Theme = NormTheme(c.Theme);
            if (c.Hidden == null) c.Hidden = new List<string>();
            if (c.CardOrder == null) c.CardOrder = new List<string>();
            if (c.ResetSeen == null) c.ResetSeen = new Dictionary<string, ResetSeen>();
            // The app is English-only now: translate the old Greek default names.
            foreach (var p in c.ClaudeProfiles)
                if (p.Name != null) p.Name = Regex.Replace(p.Name, "Λογαριασμός", "Account");
            if (string.IsNullOrEmpty(c.ApiToken))
            {
                var b = new byte[24];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
                c.ApiToken = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
                if (persist) c.Save(); // Save() itself refuses when the real file could not be read
            }
            return c;
        }

        public static string NormTheme(string t)
        {
            t = (t ?? "").Trim().ToLowerInvariant();
            return t == "light" || t == "dark" ? t : "auto";
        }

        /// <summary>Never throws: a locked config file must not stop refreshing or the UI.</summary>
        public void Save()
        {
            lock (Gate)
            {
                if (NoPersist) { Util.Log("saveCfg skipped: config.json could not be read, not overwriting it"); return; }
                try
                {
                    Directory.CreateDirectory(DataDir);
                    var tmp = File + ".tmp";
                    System.IO.File.WriteAllText(tmp, JsonConvert.SerializeObject(this, Json));
                    if (System.IO.File.Exists(File)) System.IO.File.Replace(tmp, File, null);
                    else System.IO.File.Move(tmp, File);
                }
                catch (Exception e) { Util.Log("saveCfg: " + e.Message); }
            }
        }

        /// <summary>The config as the widget sees it (no window bounds, no secret).</summary>
        public JObject ToPublic()
        {
            var o = JObject.FromObject(this, JsonSerializer.Create(Json));
            o.Remove("bounds");
            o.Remove("apiToken");
            o.Remove("pairedOrigin");
            return o;
        }
    }
}
