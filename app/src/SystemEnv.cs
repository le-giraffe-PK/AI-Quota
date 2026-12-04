using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AIQuota
{
    /// <summary>Windows integration: user environment variables, startup entry, terminals.</summary>
    public static class SystemEnv
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        /// <summary>True when Windows apps use the light theme (Settings ▸ Personalization ▸ Colors). Dark if it cannot be read.</summary>
        public static bool SystemUsesLightTheme()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 1;
                }
            }
            catch { return false; }
        }

        /// <summary>The page's background colour for a theme setting ("auto" | "light" | "dark"); the window frame uses it so no dark edge shows around a light page.</summary>
        public static System.Drawing.Color ThemeBack(string pref)
        {
            var light = pref == "light" || (pref != "dark" && SystemUsesLightTheme());
            return light ? System.Drawing.Color.FromArgb(238, 241, 247) : System.Drawing.Color.FromArgb(11, 18, 32);
        }

        /// <summary>Reads a per-user environment variable straight from the registry (full Unicode, no reg.exe).</summary>
        public static string GetUser(string name)
        {
            using (var k = Registry.CurrentUser.OpenSubKey("Environment"))
            {
                var v = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                return string.IsNullOrEmpty(v) ? null : v;
            }
        }

        /// <summary>Sets (or deletes, when value is null) a per-user variable and tells open apps, like setx does.</summary>
        public static void SetUser(string name, string value)
        {
            using (var k = Registry.CurrentUser.OpenSubKey("Environment", true))
            {
                if (k == null) throw new InvalidOperationException("Cannot open HKCU\\Environment");
                if (value == null) k.DeleteValue(name, false);
                else k.SetValue(name, value, RegistryValueKind.String);
            }
            UIntPtr res;
            SendMessageTimeout((IntPtr)0xFFFF, 0x001A /* WM_SETTINGCHANGE */, UIntPtr.Zero, "Environment", 0x2 /* SMTO_ABORTIFHUNG */, 5000, out res);
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "AI Quota";

        /// <summary>Start with Windows: a per-user Run entry pointing at the real exe (works for any folder).</summary>
        public static void SetStartup(bool enable)
        {
            if (AppConfig.IsTestInstance) return; // a test copy must never change the real startup entry
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (enable) k.SetValue(RunName, "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --hidden", RegistryValueKind.String);
                    else k.DeleteValue(RunName, false);
                }
            }
            catch (Exception e) { Util.Log("startup: " + e.Message); }
        }

        public static string HomeClaudeDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }

        /// <summary>
        /// What CLAUDE_CONFIG_DIR must be for this profile, or null when the variable must be removed.
        /// Claude Code's own default folder (~\.claude) needs the variable unset (it keeps .claude.json one level up);
        /// this depends on where the folder really is, not on which profile happens to be marked "default".
        /// </summary>
        public static string ConfigDirFor(Profile p)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.Dir)) throw new InvalidOperationException("This account has no folder set.");
            var full = Path.GetFullPath(Util.Expand(p.Dir));
            return Util.NormPath(full) == Util.NormPath(HomeClaudeDir()) ? null : full;
        }

        /// <summary>Opens a terminal running <paramref name="command"/> with this profile's CLAUDE_CONFIG_DIR.</summary>
        public static void OpenTerminal(Profile p, string command)
        {
            var cfgDir = ConfigDirFor(p);
            var full = Path.GetFullPath(Util.Expand(p.Dir));
            Directory.CreateDirectory(full);
            // The title stays ASCII: Greek letters do not pass reliably through cmd.
            var title = Regex.Replace("Claude Code - " + Path.GetFileName(full), @"[^A-Za-z0-9 ._\-]", "");
            var psi = new ProcessStartInfo("cmd.exe", "/d /s /c start \"" + title + "\" cmd /d /k " + command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (cfgDir == null) psi.EnvironmentVariables.Remove("CLAUDE_CONFIG_DIR");
            else psi.EnvironmentVariables["CLAUDE_CONFIG_DIR"] = cfgDir;
            Process.Start(psi);
        }

        public static void OpenUrl(string url)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        public static void OpenFolder(string dir)
        {
            var d = Util.Expand(dir);
            Directory.CreateDirectory(d);
            Process.Start(new ProcessStartInfo(d) { UseShellExecute = true });
        }

        static readonly string[] PreferredHosts = { "Visual Studio Code", "Windows Terminal", "Claude", "PowerShell", "cmd" };

        /// <summary>Brings a visible VS Code or terminal window matching <paramref name="project"/> to the foreground.</summary>
        public static bool FocusWindowForProject(string project, string cwd)
        {
            var term = !string.IsNullOrWhiteSpace(project)
                ? project
                : (!string.IsNullOrWhiteSpace(cwd) ? Path.GetFileName(cwd.TrimEnd('\\', '/')) : null);
            if (string.IsNullOrWhiteSpace(term)) return false;

            IntPtr best = IntPtr.Zero;
            int bestRank = int.MaxValue;
            uint selfPid;
            using (var cur = Process.GetCurrentProcess()) selfPid = (uint)cur.Id;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == selfPid) return true;
                var len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;
                var sb = new System.Text.StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString();
                if (title.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) return true;

                int rank = PreferredHosts.Length;
                for (var i = 0; i < PreferredHosts.Length; i++)
                {
                    if (title.IndexOf(PreferredHosts[i], StringComparison.OrdinalIgnoreCase) >= 0) { rank = i; break; }
                }
                if (rank < bestRank) { bestRank = rank; best = hWnd; }
                return bestRank > 0;
            }, IntPtr.Zero);

            if (best == IntPtr.Zero) return false;
            if (IsIconic(best)) ShowWindow(best, 9 /* SW_RESTORE */);
            SetForegroundWindow(best);
            return true;
        }
    }
}
