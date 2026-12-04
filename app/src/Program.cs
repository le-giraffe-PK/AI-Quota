using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace AIQuota
{
    static class Program
    {
        /// <summary>
        /// Options: --hidden (start in the tray), --port N, --data-dir PATH, --devtools.
        /// --port and --data-dir let a test copy run next to the real one without touching its data.
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            var hidden = args.Contains("--hidden");
            var devtools = args.Contains("--devtools");
            var port = 47821;

            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--port") int.TryParse(args[i + 1], out port);
                if (args[i] == "--data-dir") { AppConfig.DataDir = Path.GetFullPath(args[i + 1]); AppConfig.IsTestInstance = true; }
            }

            // Claude Code hook command: forward the event to the running app and leave (no window, no instance check).
            if (args.Contains(HookNotify.Marker)) return HookNotify.Run(port);

            // One instance per data folder. A second launch just asks the first one to show itself.
            string id;
            using (var sha = SHA1.Create()) id = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(AppConfig.DataDir.ToLowerInvariant()))).Replace("-", "").Substring(0, 12);
            bool first;
            using (var mutex = new Mutex(true, "Local\\AIQuota.Single." + id, out first))
            {
                var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AIQuota.Show." + id);
                if (!first) { showEvt.Set(); return 0; }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Util.Log("UI exception: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Util.Log("Unhandled: " + e.ExceptionObject);

                var cfg = AppConfig.Load();
                var svc = new QuotaService(cfg);
                var server = new LocalServer(svc, port);
                var form = new MainForm(svc, server, devtools);

                var listener = new Thread(() => { while (showEvt.WaitOne()) { try { form.ShowWindow(); } catch { } } }) { IsBackground = true };
                listener.Start();

                // Make sure the window handle exists even when we start hidden in the tray.
                var h = form.Handle;
                SystemEnv.SetStartup(cfg.StartWithWindows);
                server.Start();
                var first1 = svc.RefreshAll();
                svc.RestartTimer();
                // Redraw the countdowns every minute while the widget is visible.
                var tick = new System.Windows.Forms.Timer { Interval = 60000 };
                tick.Tick += (s, e) => { if (form.Visible) svc.NudgeUi(); };
                tick.Start();

                if (!hidden) form.Show();
                Application.Run();
                Util.Log("Run() returned, exiting");
                server.Stop();
                // Exit right away: the WebView2 browser process ends with us, and nothing else needs flushing.
                Environment.Exit(0);
            }
            return 0;
        }
    }
}
