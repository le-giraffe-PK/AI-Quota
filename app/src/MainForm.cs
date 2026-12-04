using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// The widget window: a borderless form hosting WebView2 (the UI is plain HTML in www\),
    /// plus the tray icon. Buttons: pin on top, minimize, close.
    /// </summary>
    public class MainForm : Form
    {
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [StructLayout(LayoutKind.Sequential)]
        struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
        [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO fi);

        /// <summary>Flash the taskbar button until the user comes back to the window. Never steals focus.</summary>
        void FlashTaskbar()
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(new Action(() =>
            {
                if (ContainsFocus && Visible && WindowState != FormWindowState.Minimized) return; // already looking at it
                var fi = new FLASHWINFO { hwnd = Handle, dwFlags = 3 /* FLASHW_ALL */ | 12 /* FLASHW_TIMERNOFG */, uCount = uint.MaxValue };
                fi.cbSize = (uint)Marshal.SizeOf(fi);
                FlashWindowEx(ref fi);
            }));
        }

        const int WM_NCHITTEST = 0x84, WM_NCCALCSIZE = 0x83, WM_NCLBUTTONDOWN = 0xA1, WM_HOTKEY = 0x0312, HTCAPTION = 2;
        const int WS_MINIMIZEBOX = 0x20000, WS_SYSMENU = 0x80000, WS_THICKFRAME = 0x40000;
        const int HotkeyId = 1;
        const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;

        readonly QuotaService _svc;
        readonly LocalServer _server;
        readonly bool _devtools;
        WebView2 _web;
        NotifyIcon _tray;
        ContextMenuStrip _menu;
        Timer _boundsTimer;
        Timer _suspendTimer;
        bool _webReady;
        bool _dirty; // state changed while hidden: push it when shown again
        string _lastAlertSessionId;
        long _lastAlertAt;
        Icon _icon;

        public MainForm(QuotaService svc, LocalServer server, bool devtools)
        {
            _svc = svc; _server = server; _devtools = devtools;
            Text = "AI Quota";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = SystemEnv.ThemeBack(_svc.Cfg.Theme);   // the page then confirms the theme it really shows (message "theme")
            ShowInTaskbar = true;
            DoubleBuffered = true;
            _icon = LoadIcon();
            if (_icon != null) Icon = _icon;

            // A thin form border around the web view: it is the grip used to resize (the web view swallows the mouse).
            var scale = SystemScale();
            Padding = new Padding(Math.Max(4, (int)Math.Round(4 * scale)));
            MinimumSize = new Size((int)(300 * scale), (int)(240 * scale));

            Bounds = StartBounds(scale);
            TopMost = _svc.Cfg.AlwaysOnTop;

            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
            Controls.Add(_web);

            BuildTray();
            _svc.StateChanged += OnStateChanged;
            _svc.Notifier = Notify;
            _svc.AttentionRaised += FlashTaskbar;
            _svc.SessionAlertRaised += sid => { _lastAlertSessionId = sid; _lastAlertAt = Util.Now(); };

            _boundsTimer = new Timer { Interval = 600 };
            _boundsTimer.Tick += (s, e) => { _boundsTimer.Stop(); SaveBounds(); };
            _suspendTimer = new Timer { Interval = 5000 };
            _suspendTimer.Tick += (s, e) => { _suspendTimer.Stop(); SuspendWeb(); };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) => EnsureOnScreen();
        }

        // ---------- window geometry ----------
        static double SystemScale()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96.0;
        }

        static bool OnScreen(Rectangle r)
        {
            return Screen.AllScreens.Any(s =>
            {
                var i = Rectangle.Intersect(s.WorkingArea, r);
                return i.Width >= 100 && i.Height >= 60;
            });
        }

        Rectangle DefaultBounds(double scale)
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            int w = (int)(340 * scale), h = (int)(460 * scale), m = (int)(20 * scale);
            return new Rectangle(wa.Right - w - m, wa.Top + m, w, h);
        }

        Rectangle StartBounds(double scale)
        {
            var b = _svc.Cfg.Bounds;
            // Layout 3 = this C# version. Older saved sizes were in the Electron version's units: start fresh once.
            if (_svc.Cfg.Layout != 3) { _svc.Cfg.Layout = 3; _svc.Cfg.Bounds = null; _svc.Cfg.Save(); b = null; }
            if (b != null)
            {
                var r = new Rectangle(b.X, b.Y, b.Width, b.Height);
                if (OnScreen(r)) return r;
            }
            return DefaultBounds(scale);
        }

        /// <summary>If the display the widget was on is gone, bring it back to the primary screen.</summary>
        void EnsureOnScreen()
        {
            if (IsDisposed || InvokeRequired) { if (!IsDisposed) BeginInvoke(new Action(EnsureOnScreen)); return; }
            if (WindowState == FormWindowState.Normal && !OnScreen(Bounds)) Bounds = DefaultBounds(SystemScale());
        }

        void SaveBounds()
        {
            if (WindowState != FormWindowState.Normal || !Visible) return;
            _svc.Cfg.Bounds = new Bounds { X = Left, Y = Top, Width = Width, Height = Height };
            _svc.Cfg.Save();
        }

        protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); if (_boundsTimer != null) { _boundsTimer.Stop(); _boundsTimer.Start(); } }
        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); if (_boundsTimer != null) { _boundsTimer.Stop(); _boundsTimer.Start(); } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_THICKFRAME is required for Windows to allow resizing at all; WM_NCCALCSIZE below hides the frame it draws.
                cp.Style |= WS_MINIMIZEBOX | WS_SYSMENU | WS_THICKFRAME;
                return cp;
            }
        }

        /// <summary>Resize from the thin form border (the web view covers everything else).</summary>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            {
                if (!Visible || WindowState == FormWindowState.Minimized) ShowWindow();
                else HideToTray();
                return;
            }
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero) { m.Result = IntPtr.Zero; return; } // client area = whole window
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                var v = m.LParam.ToInt64();
                var pt = PointToClient(new Point((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF)));
                var g = Math.Max(Padding.Left, 6);
                bool l = pt.X < g, r = pt.X >= ClientSize.Width - g, t = pt.Y < g, b = pt.Y >= ClientSize.Height - g;
                int hit = t && l ? 13 : t && r ? 14 : b && l ? 16 : b && r ? 17 : l ? 10 : r ? 11 : t ? 12 : b ? 15 : 0;
                if (hit != 0) { m.Result = (IntPtr)hit; return; }
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int round = 2; DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4); // rounded corners on Windows 11
                int none = unchecked((int)0xFFFFFFFE); DwmSetWindowAttribute(Handle, 34 /* DWMWA_BORDER_COLOR */, ref none, 4); // no light outline: the widget blends into the desktop
            }
            catch { }
            try
            {
                if (!RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.Q))
                    Util.Log("Ctrl+Alt+Q hotkey already in use by another app");
            }
            catch { }
            BeginInvoke(new Action(InitWeb));
        }

        /// <summary>
        /// Closing by the user hides to tray when CloseToTray is enabled; otherwise (or on OS shutdown) it quits.
        /// </summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_quitting && e.CloseReason == CloseReason.UserClosing && _svc.Cfg.CloseToTray)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (!_quitting)
            {
                // Windows logoff / restart / shutdown (or Task Manager) must not be vetoed: cancelling makes WinForms answer
                // WM_QUERYENDSESSION with "no", and Windows then reports "AI Quota is preventing shutdown".
                var osEnding = e.CloseReason == CloseReason.WindowsShutDown
                            || e.CloseReason == CloseReason.TaskManagerClosing
                            || e.CloseReason == CloseReason.ApplicationExitCall;
                if (osEnding) Quit();
                else
                {
                    e.Cancel = true;
                    BeginInvoke(new Action(Quit));
                }
            }
            base.OnFormClosing(e);
        }

        // ---------- web view ----------
        async void InitWeb()
        {
            try
            {
                var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Quota", "webview");
                // Measured: no GPU process + GPU work in-process cuts memory from ~177 MB to ~121 MB. The UI is flat
                // colours and gradients (no blur), so software rendering is more than enough.
                var options = new CoreWebView2EnvironmentOptions("--disable-gpu --in-process-gpu");
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir, options);
                await _web.EnsureCoreWebView2Async(env);
                var core = _web.CoreWebView2;
                var s = core.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.AreDevToolsEnabled = _devtools;
                s.IsStatusBarEnabled = false;
                s.IsZoomControlEnabled = false;
                s.IsBuiltInErrorPageEnabled = false;
                s.AreBrowserAcceleratorKeysEnabled = _devtools;
                core.SetVirtualHostNameToFolderMapping("app.local", Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "www"), CoreWebView2HostResourceAccessKind.Allow);
                core.WebMessageReceived += OnMessage;
                // The widget is local UI only: never navigate away or open pop-ups.
                core.NavigationStarting += (a, ev) => { if (!ev.Uri.StartsWith("https://app.local/")) ev.Cancel = true; };
                core.NewWindowRequested += (a, ev) => ev.Handled = true;
                core.Navigate("https://app.local/widget.html");
                _webReady = true;
                if (!Visible || WindowState == FormWindowState.Minimized) { _suspendTimer?.Stop(); _suspendTimer?.Start(); }
            }
            catch (Exception ex)
            {
                Util.Log("WebView2: " + ex);
                MessageBox.Show(
                    "AI Quota needs the Microsoft Edge WebView2 Runtime (it is built into Windows 11 and recent Windows 10).\n\n" +
                    "Download: https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n" + ex.Message,
                    "AI Quota", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Quit();
            }
        }

        void Reply(int? id, JToken value)
        {
            if (id == null || !_webReady) return;
            _web.CoreWebView2.PostWebMessageAsJson(new JObject { { "reply", id }, { "value", value ?? JValue.CreateNull() } }.ToString(Newtonsoft.Json.Formatting.None));
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            JObject m;
            try { m = JObject.Parse(e.WebMessageAsJson); } catch { return; }
            var id = m["id"]?.Value<int?>();
            var a = m["a"] as JArray ?? new JArray();
            switch (Util.Str(m["m"]))
            {
                case "get-state": Reply(id, _svc.ToWidgetJson()); break;
                case "refresh": { var t = _svc.RefreshAll(true); Reply(id, null); break; }
                case "action":
                    _svc.DoAction(Util.Str(a[0]), Util.Str(a[1])).ContinueWith(t =>
                        BeginInvoke(new Action(() => Reply(id, t.Exception == null ? t.Result : new JObject { { "ok", false } }))));
                    break;
                case "pin": SetPin(a[0].Value<bool>()); Reply(id, null); break;
                case "minimize": WindowState = FormWindowState.Minimized; Reply(id, null); break;
                case "close":
                    if (_svc.Cfg.CloseToTray) { HideToTray(); Reply(id, null); }
                    else BeginInvoke(new Action(Quit)); // not inside the WebView2 callback
                    break;
                case "theme":
                {
                    // The page tells which theme it is showing; the frame (resize grip around the web view) follows it.
                    var back = SystemEnv.ThemeBack(a.Count > 0 && a[0].Value<bool>() ? "light" : "dark");
                    BackColor = back;
                    try { _web.DefaultBackgroundColor = back; } catch { }
                    break;
                }
                case "drag": ReleaseCapture(); SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero); break;
                case "save-config":
                    _svc.SaveConfig(a[0]);
                    TopMost = _svc.Cfg.AlwaysOnTop;
                    Reply(id, _svc.Cfg.ToPublic());
                    break;
                case "hooks": Reply(id, ClaudeHooks.Run(_svc.Cfg, Util.Str(a[0]) ?? "status")); break; // status | install | remove
                case "reorder":
                    var ids = (a[0] as JArray)?.Select(x => Util.Str(x)).Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new System.Collections.Generic.List<string>();
                    _svc.SetOrder(ids);
                    Reply(id, null);
                    break;
                case "open-folder": try { SystemEnv.OpenFolder(Util.Str(a[0])); } catch (Exception ex) { Util.Log(ex.Message); } Reply(id, null); break;
            }
        }

        // ---------- state -> UI ----------
        void OnStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(PushState)); } catch { }
        }

        void PushState()
        {
            if (IsDisposed) return;
            SetTrayText(_svc.TrayTooltip());
            if (!_webReady) return;
            if (!Visible || WindowState == FormWindowState.Minimized || _web.CoreWebView2.IsSuspended) { _dirty = true; return; } // no drawing while hidden
            _dirty = false;
            _web.CoreWebView2.PostWebMessageAsJson(new JObject { { "push", "state" }, { "state", _svc.ToWidgetJson() } }.ToString(Newtonsoft.Json.Formatting.None));
        }

        async void SuspendWeb()
        {
            if (!_webReady || IsDisposed || _quitting || (Visible && WindowState != FormWindowState.Minimized)) return;
            try
            {
                if (!_web.CoreWebView2.IsSuspended) await _web.CoreWebView2.TrySuspendAsync();
            }
            catch { }
        }

        void ResumeWeb()
        {
            _suspendTimer?.Stop();
            if (!_webReady || IsDisposed) return;
            try { if (_web.CoreWebView2.IsSuspended) _web.CoreWebView2.Resume(); } catch { }
        }

        public void HideToTray()
        {
            if (InvokeRequired) { BeginInvoke(new Action(HideToTray)); return; }
            Hide();
            _suspendTimer?.Stop();
            _suspendTimer?.Start();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) { ResumeWeb(); if (_dirty) PushState(); }
            else { _suspendTimer?.Stop(); _suspendTimer?.Start(); }
        }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) { _suspendTimer?.Stop(); _suspendTimer?.Start(); }
            else { ResumeWeb(); if (_dirty) PushState(); }
        }

        /// <summary>NotifyIcon.Text is limited to 63 chars by WinForms although Windows allows 127: lift it via reflection.</summary>
        void SetTrayText(string text)
        {
            if (text.Length > 127) text = text.Substring(0, 127);
            try
            {
                var t = typeof(NotifyIcon);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                t.GetField("text", flags).SetValue(_tray, text);
                if ((bool)t.GetField("added", flags).GetValue(_tray)) t.GetMethod("UpdateIcon", flags).Invoke(_tray, new object[] { true });
            }
            catch { _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text; }
        }

        // ---------- pin / show / quit ----------
        public void SetPin(bool on)
        {
            _svc.Cfg.AlwaysOnTop = on;
            TopMost = on;
            _svc.Cfg.Save();
            PushState();
        }

        public void ShowWindow()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ShowWindow)); return; }
            ResumeWeb();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            TopMost = _svc.Cfg.AlwaysOnTop;
            Activate();
            if (_dirty) PushState();
        }

        bool _quitting;
        public void Quit()
        {
            if (_quitting) return;
            _quitting = true;
            Util.Log("Quit requested");
            try { _suspendTimer?.Stop(); _suspendTimer?.Dispose(); } catch { }
            try { UnregisterHotKey(Handle, HotkeyId); } catch { }
            try { _server.Stop(); } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            Hide();
            Util.Log("Quit: calling ExitThread");
            Application.ExitThread(); // Program.Main then exits the process (no lingering WebView2 teardown)
        }

        // ---------- tray ----------
        Icon LoadIcon()
        {
            try
            {
                using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("AIQuota.icon.ico")) return s == null ? null : new Icon(s);
            }
            catch { return null; }
        }

        void Notify(string title, string body)
        {
            if (IsDisposed) return;
            _lastAlertSessionId = null;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_tray == null) return;
                    _tray.ShowBalloonTip(6000, title.Length > 63 ? title.Substring(0, 63) : title, body.Length > 255 ? body.Substring(0, 255) : body, ToolTipIcon.Info);
                }));
            }
            catch { }
        }

        void BuildTray()
        {
            _menu = new ContextMenuStrip();
            // Rebuilt every time it opens, so it always shows the current accounts and settings.
            _menu.Opening += (s, e) => RebuildMenu();
            _tray = new NotifyIcon
            {
                Icon = _icon != null ? new Icon(_icon, SystemInformation.SmallIconSize) : SystemIcons.Application,
                Text = "AI Quota",
                ContextMenuStrip = _menu,
                Visible = true,
            };
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (!Visible || WindowState == FormWindowState.Minimized) ShowWindow(); else HideToTray();
            };
            _tray.BalloonTipClicked += (s, e) =>
            {
                if (_lastAlertSessionId != null && Util.Now() - _lastAlertAt < 120000 && _svc.FocusSession(_lastAlertSessionId)) return;
                ShowWindow();
            };
        }

        void RebuildMenu()
        {
            _menu.Items.Clear();
            _menu.Items.Add("Show widget (Ctrl+Alt+Q)", null, (s, e) => ShowWindow());
            _menu.Items.Add("Refresh now", null, (s, e) => { var t = _svc.RefreshAll(true); });
            _menu.Items.Add(new ToolStripSeparator());
            var accounts = _svc.Accounts();
            foreach (var p in _svc.Cfg.ClaudeProfiles.ToList())
            {
                var prof = p;
                var item = new ToolStripMenuItem("Active Claude: " + prof.Name) { Checked = accounts.Any(a => a.Id == prof.Id && a.Active) };
                item.Click += (s, e) => { var t = _svc.DoAction(prof.Id, "activate"); };
                _menu.Items.Add(item);
            }
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("Pair Chrome extension (2 min)", null, (s, e) => _server.StartPairing());
            _menu.Items.Add(new ToolStripSeparator());
            var pin = new ToolStripMenuItem("Always on top") { Checked = _svc.Cfg.AlwaysOnTop, CheckOnClick = false };
            pin.Click += (s, e) => SetPin(!_svc.Cfg.AlwaysOnTop);
            _menu.Items.Add(pin);
            var start = new ToolStripMenuItem("Start with Windows") { Checked = _svc.Cfg.StartWithWindows };
            start.Click += (s, e) => { _svc.Cfg.StartWithWindows = !_svc.Cfg.StartWithWindows; _svc.Cfg.Save(); SystemEnv.SetStartup(_svc.Cfg.StartWithWindows); PushState(); };
            _menu.Items.Add(start);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("Exit", null, (s, e) => Quit());
        }
    }
}
