using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AIQuota
{
    /// <summary>
    /// The core: collects quota data on a timer, keeps the state, detects bonus resets, raises notifications
    /// and runs the actions (activate account, open terminal, hide card...). No UI code in here.
    /// </summary>
    public class QuotaService
    {
        public AppConfig Cfg;
        public QuotaState State = new QuotaState();
        readonly object _stateLock = new object();

        /// <summary>Raised (on any thread) whenever State or Cfg-derived data changed.</summary>
        public event Action StateChanged;
        /// <summary>(title, body) -> show a desktop notification.</summary>
        public Action<string, string> Notifier = (t, b) => { };

        // ---------- refresh loop ----------
        // One refresh at a time. A refresh requested while one is running (account switch, settings save...)
        // is not lost: it runs once more right after. "Loading" is always released, even on an error.
        Task _run;
        bool _queued;
        bool _queuedForce;
        bool _nextForce;
        readonly object _runLock = new object();
        Timer _timer;

        public QuotaService(AppConfig cfg) { Cfg = cfg; StartSessionWatch(); }

        public Task RefreshAll(bool force = false)
        {
            lock (_runLock)
            {
                if (_run != null) { _queued = true; _queuedForce |= force; return _run; }
                _nextForce = force;
                _run = Task.Run(RunLoop);
                return _run;
            }
        }

        async Task RunLoop()
        {
            while (true)
            {
                bool force;
                lock (_runLock) { force = _nextForce; _nextForce = false; }
                SetLoading(true);
                try { await CollectAll(force).ConfigureAwait(false); }
                catch (Exception e) { Util.Log("refresh: " + e); SetLoading(false); }
                lock (_runLock)
                {
                    if (!_queued) { _run = null; return; }
                    _queued = false;
                    _nextForce = _queuedForce;
                    _queuedForce = false;
                }
            }
        }

        void SetLoading(bool on)
        {
            lock (_stateLock) State.Loading = on;
            Raise();
        }

        /// <summary>Ask the UI to redraw (countdowns) without new data.</summary>
        public void NudgeUi() { Raise(); }

        void Raise() { try { StateChanged?.Invoke(); } catch (Exception e) { Util.Log("StateChanged: " + e.Message); } }

        public void RestartTimer()
        {
            if (_timer != null) _timer.Dispose();
            // Clamped to 1 minute .. 24 hours, so a silly value in the settings can never overflow.
            long ms = Math.Min(Math.Max(1, Cfg.RefreshMinutes), 24 * 60) * 60000L;
            _timer = new Timer(_ => { var t = RefreshAll(); }, null, ms, ms);
        }

        // ---------- helpers ----------
        string ActiveClaudeId()
        {
            // No variable set means Claude Code uses its own default folder (~\.claude), whatever profile is marked "default".
            var v = SystemEnv.GetUser("CLAUDE_CONFIG_DIR");
            var n = Util.NormPath(v ?? SystemEnv.HomeClaudeDir());
            return Cfg.ClaudeProfiles.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Dir) && Util.NormPath(p.Dir) == n)?.Id;
        }

        static bool HasLogin(string dir) { try { return File.Exists(ClaudeProvider.CredFile(dir)); } catch { return false; } }

        async Task<Account> Safe(Account b, Func<Task<ProviderResult>> fn)
        {
            try
            {
                var r = await fn().ConfigureAwait(false);
                b.Windows = r.Windows; b.Plan = r.Plan; b.Detail = r.Detail; b.Tip = r.Tip; b.ResetCredits = r.ResetCredits;
                b.UpdatedAt = r.UpdatedAt ?? Util.Now();
                b.Error = null;
            }
            catch (NotConnected e)
            {
                // Not signed in yet: a neutral hint, not a red error.
                b.Windows = new List<Win>(); b.UpdatedAt = null; b.Error = null; b.Tip = e.Message;
            }
            catch (RateLimitException e)
            {
                // 429 rate limit: keep cached numbers and show a calm tip while backing off.
                Account prev;
                lock (_stateLock) prev = State.Accounts.FirstOrDefault(a => a.Id == b.Id);
                b.Windows = prev?.Windows ?? new List<Win>();
                b.UpdatedAt = prev?.UpdatedAt; b.Plan = prev?.Plan; b.Detail = prev?.Detail; b.ResetCredits = prev?.ResetCredits;
                b.Error = null;
                b.Tip = e.Message;
            }
            catch (Exception e)
            {
                // Keep the last known numbers when the network fails temporarily.
                Account prev;
                lock (_stateLock) prev = State.Accounts.FirstOrDefault(a => a.Id == b.Id);
                b.Windows = prev?.Windows ?? new List<Win>();
                b.UpdatedAt = prev?.UpdatedAt; b.Plan = prev?.Plan; b.Detail = prev?.Detail; b.ResetCredits = prev?.ResetCredits;
                b.Error = e.Message;
            }
            return b;
        }

        async Task CollectAll(bool force)
        {
            var cfg = Cfg;
            var active = ActiveClaudeId();
            var jobs = new List<Task<Account>>();
            var canon = new List<string>(); // the default card order: Claude profiles, Codex, Antigravity
            foreach (var p in cfg.ClaudeProfiles.ToList())
            {
                var hasLogin = HasLogin(p.Dir);
                var isActive = p.Id == active;
                canon.Add(p.Id);
                var acc = new Account { Id = p.Id, Provider = "claude", Name = p.Name, Source = "PC", Active = isActive };
                if (!isActive && hasLogin) acc.Actions.Add(new ActionDef { Id = "activate", Label = "Make active", Primary = true });
                acc.Actions.Add(new ActionDef { Id = "terminal", Label = "Open Claude" });
                if (!hasLogin) acc.Actions.Add(new ActionDef { Id = "login", Label = "Sign in", Primary = true });
                var prof = p;
                jobs.Add(Safe(acc, () => ClaudeProvider.Fetch(prof, force)));
            }
            if (cfg.Codex.Enabled)
            {
                canon.Add("codex");
                var acc = new Account { Id = "codex", Provider = "codex", Name = cfg.Codex.Name, Source = "PC" };
                acc.Actions.Add(new ActionDef { Id = "web-codex", Label = "Usage page" });
                var cc = cfg.Codex;
                jobs.Add(Safe(acc, () => CodexProvider.Fetch(cc, force)));
            }
            // Antigravity only shows up when it is installed on this PC.
            if (cfg.Antigravity.Enabled && AntigravityProvider.IsInstalled())
            {
                canon.Add("antigravity");
                var acc = new Account { Id = "antigravity", Provider = "antigravity", Name = cfg.Antigravity.Name, Source = "PC" };
                var ac = cfg.Antigravity;
                jobs.Add(Safe(acc, () => AntigravityProvider.Fetch(ac)));
            }
            // What was shown before this refresh: bonus resets are found by comparing against it.
            List<Account> prevAccounts;
            lock (_stateLock) prevAccounts = State.Accounts.ToList();

            // Each account is published the moment its own job is done, so a slow provider (the Antigravity CLI can take
            // 20 s, an endpoint up to 15 s) never keeps the fast ones waiting behind "updating...".
            var all = await Task.WhenAll(jobs.Select(async job =>
            {
                var a = await job.ConfigureAwait(false);
                try { PublishOne(a, prevAccounts, canon); }
                catch (Exception e) { Util.Log("publish " + a.Id + ": " + e); }
                return a;
            })).ConfigureAwait(false);

            // Accounts that are no longer configured (disabled provider, removed profile) leave the list now.
            var ids = new HashSet<string>(all.Select(a => a.Id));
            lock (_stateLock)
                State = new QuotaState
                {
                    Accounts = ApplyOrder(State.Accounts.Where(x => ids.Contains(x.Id)).OrderBy(x => CanonIdx(canon, x.Id)).ToList(), Cfg.CardOrder),
                    UpdatedAt = Util.Now(),
                    Loading = false,
                };
            Raise();
            MaybeNotify();
        }

        readonly object _publishLock = new object();

        static int CanonIdx(List<string> canon, string id) { var i = canon.IndexOf(id); return i < 0 ? int.MaxValue : i; }

        /// <summary>Puts one finished account into the state (replacing its older entry) and tells the UI.</summary>
        void PublishOne(Account a, List<Account> prevAccounts, List<string> canon)
        {
            lock (_publishLock)
            {
                // Always the current settings object: a settings save during the refresh replaces Cfg, and writing an
                // older snapshot back would silently undo it.
                var cur = Cfg;
                a.Hidden = cur.Hidden.Contains(a.Id);
                DetectResets(prevAccounts, new List<Account> { a });

                // Remember when we first saw the current number of free resets (OpenAI gives no expiry date).
                if (a.ResetCredits != null)
                {
                    ResetSeen s;
                    var changed = false;
                    lock (AppConfig.Gate)
                    {
                        if (!cur.ResetSeen.TryGetValue(a.Id, out s) || s.Available != a.ResetCredits.Available)
                        {
                            s = new ResetSeen { Available = a.ResetCredits.Available, Since = Util.Now() };
                            cur.ResetSeen[a.Id] = s;
                            changed = true;
                        }
                    }
                    // ResetSeen is the same dictionary in every settings object, so saving whatever Cfg is right now
                    // includes this change and still keeps settings the user saved in the meantime.
                    if (changed) Cfg.Save();
                    a.ResetCredits.Since = s.Since;
                }

                lock (_stateLock)
                {
                    var list = State.Accounts.ToList();
                    var i = list.FindIndex(x => x.Id == a.Id);
                    if (i >= 0) list[i] = a; else list.Add(a);
                    list = list.OrderBy(x => CanonIdx(canon, x.Id)).ToList(); // stable: ties keep their place
                    State = new QuotaState { Accounts = ApplyOrder(list, cur.CardOrder), UpdatedAt = Util.Now(), Loading = State.Loading };
                }
            }
            Raise();
        }

        // ---------- bonus resets ----------
        // 1) OpenAI gives Codex "reset credits": shown on the card, we notify when they increase.
        // 2) Claude has no such field. We detect a bonus reset when a limit's percentage drops sharply
        //    although its reset time had not been reached (so it was not the normal reset).
        readonly Dictionary<string, KeyValuePair<long, string>> _resetNotes = new Dictionary<string, KeyValuePair<long, string>>();

        void DetectResets(List<Account> prev, List<Account> next)
        {
            var now = Util.Now();
            foreach (var a in next)
            {
                var p = prev.FirstOrDefault(x => x.Id == a.Id);
                if (p == null || !string.IsNullOrEmpty(a.Error)) continue;
                // Re-logging into a folder with a different account is not a bonus reset.
                if (!string.IsNullOrEmpty(p.Detail) && !string.IsNullOrEmpty(a.Detail) &&
                    !string.Equals(p.Detail, a.Detail, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var w in a.Windows)
                {
                    var pw = p.Windows.FirstOrDefault(x => x.Key == w.Key);
                    if (pw == null || !pw.ResetsAt.HasValue || pw.ResetsAt.Value < now) continue; // already expired normally
                    if (pw.UsedPct - w.UsedPct >= 15)
                    {
                        var text = w.Label + ": bonus reset (" + Math.Round(pw.UsedPct) + "% → " + Math.Round(w.UsedPct) + "% used).";
                        _resetNotes[a.Id] = new KeyValuePair<long, string>(now, text);
                        if (Cfg.Notify) Notifier("🎁 " + a.Name + ": bonus limit reset", text);
                    }
                }
                var before = p.ResetCredits?.Available;
                var cur = a.ResetCredits?.Available;
                if (before.HasValue && cur.HasValue && cur > before && Cfg.Notify)
                    Notifier("🎁 " + a.Name + ": new free reset", "You now have " + cur + " free limit resets.");
            }
            foreach (var a in next)
            {
                KeyValuePair<long, string> n;
                if (_resetNotes.TryGetValue(a.Id, out n) && now - n.Key < 24L * 3600000) a.ResetNotice = n.Value;
            }
        }

        // ---------- notifications ----------
        readonly HashSet<string> _notified = new HashSet<string>();

        void MaybeNotify()
        {
            if (!Cfg.Notify) return;
            List<Account> accounts;
            lock (_stateLock) accounts = State.Accounts.ToList();
            var alerts = Logic.WasteAlerts(accounts);
            if (_notified.Count > 500)
            {
                var activeResets = new HashSet<string>(alerts.Select(a => a.W.ResetsAt.ToString()));
                _notified.RemoveWhere(k => !activeResets.Any(r => k.Contains(":" + r + ":")));
            }
            foreach (var x in alerts)
            {
                var key = x.Acc.Id + ":" + x.W.Key + ":" + x.W.ResetsAt + ":" + Logic.WasteStage(x.Ms);
                if (!_notified.Add(key)) continue;
                Notifier("⚡ " + x.Acc.Name + ": don't waste your tokens",
                    "You've used only " + Math.Round(100 - x.L) + "% of the weekly limit and the rest is lost in " + Logic.FmtDur(x.Ms) + ".");
            }
        }

        // ---------- AI sessions (fed by Claude Code hooks) ----------
        // A hook event arrives through POST /session. We keep one entry per session and alert on the transitions that
        // need the user: a permission/question prompt, or a long task that just finished.
        const long FinishedAfterMs = 60000;       // "finished" alert only for tasks that ran at least this long
        const long ForgetAfterMs = 12L * 3600000; // a session that sent nothing for 12 h is gone (crashed terminal...)
        readonly Dictionary<string, SessionInfo> _sessions = new Dictionary<string, SessionInfo>();
        readonly Dictionary<string, long> _ended = new Dictionary<string, long>(); // session id -> when its SessionEnd was fired
        readonly object _sessLock = new object();

        /// <summary>Raised when a session needs attention (the window flashes in the taskbar).</summary>
        public event Action AttentionRaised;
        /// <summary>Raised with the session ID whenever a session alert notification is sent.</summary>
        public event Action<string> SessionAlertRaised;

        public void SessionEvent(JObject j)
        {
            var id = Util.Str(j["sessionId"]);
            var ev = Util.Str(j["event"]);
            var type = Util.Str(j["notificationType"]);
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(ev)) return;
            if (ev == "Notification" && type == "auth_success") return; // "you signed in" is not a request for you

            var now = Util.Now();
            // When the hook fired (its process start). Without it (older hook) the arrival time is the best we have.
            var evTs = Util.ToMs(Util.Get(j, "ts")) ?? now;
            if (evTs > now + 60000) evTs = now; // a clock gone wrong must not freeze the session behind a "future" event
            string alertTitle = null, alertBody = null;
            lock (_sessLock)
            {
                SessionInfo s;
                // Forget end markers of sessions that are long gone.
                if (_ended.Count > 200) foreach (var k in _ended.Where(x => now - x.Value > ForgetAfterMs).Select(x => x.Key).ToList()) _ended.Remove(k);
                long endedAt;
                if (_ended.TryGetValue(id, out endedAt))
                {
                    // A late event of a session that already ended must not bring it back as "working" for 12 hours.
                    // A newer event (the same session resumed) clears the marker.
                    if (evTs <= endedAt) return;
                    _ended.Remove(id);
                }
                if (ev == "SessionEnd")
                {
                    SessionInfo cur;
                    if (_sessions.TryGetValue(id, out cur) && evTs < cur.EventTs) return; // end of an older run: the session restarted since
                    _sessions.Remove(id);
                    _ended[id] = evTs;
                    goto changed;
                }
                string next;
                switch (ev)
                {
                    case "SessionStart": case "Stop": next = "idle"; break;
                    case "UserPromptSubmit": case "PostToolUse": next = "working"; break;
                    case "Notification": next = type == "idle_prompt" ? "idle" : "attention"; break;
                    default: return;
                }
                if (!_sessions.TryGetValue(id, out s)) { s = new SessionInfo { Id = id, State = null, Since = now, EventTs = evTs }; _sessions[id] = s; }
                // Async hook processes can arrive out of order (e.g. Stop before the PostToolUse fired just before it).
                // An event older than the one already applied is stale: dropping it keeps the state right.
                if (evTs < s.EventTs) return;
                s.EventTs = evTs;
                s.Tool = Clip(Util.Str(j["tool"]) ?? "Claude", 40);
                s.Account = Clip(Util.Str(j["account"]) ?? s.Tool, 80);
                // The hook's cwd follows every "cd" Claude does (a session started in AI-Quota that cds into a scratch "repo" folder
                // would be renamed "repo", and focusing its window would look for the wrong one). The first folder seen is the
                // session's folder; the registry sync corrects it if we only joined the session late.
                var cwdNow = Clip(Util.Str(j["cwd"]), 300);
                if (string.IsNullOrEmpty(s.Root)) s.Root = cwdNow;
                s.Cwd = s.Root ?? cwdNow;
                s.Project = Clip(SessionMeta.ProjectName(s.Cwd) ?? Util.Str(j["project"]), 80);
                var tp = Clip(Util.Str(j["transcriptPath"]), 400);
                if (!string.IsNullOrEmpty(tp)) s.TranscriptPath = tp;
                s.LastEvent = now;

                var prev = s.State;
                // The whole turn, from the prompt to Stop: a permission pause in the middle does not restart the clock.
                if (ev == "UserPromptSubmit" || (next == "working" && s.TurnStart == 0)) s.TurnStart = evTs;
                var workedFor = ev == "Stop" && s.TurnStart > 0 ? Math.Max(0, evTs - s.TurnStart) : 0;
                if (next == "idle") s.TurnStart = 0;
                if (prev != next) { s.State = next; s.Since = now; }
                s.Message = next == "working" ? null : Clip(Util.Str(j["message"]), 300) ?? (next == "attention" ? "Waiting for you" : "Waiting for your next prompt");

                var who = s.Account + (string.IsNullOrEmpty(s.Project) ? "" : " — " + s.Project);
                if (next == "attention" && (prev != "attention" || ev == "Notification"))
                { alertTitle = "🔔 " + who + " needs you"; alertBody = s.Message; }
                else if (ev == "Stop" && workedFor >= FinishedAfterMs)
                { alertTitle = "✅ " + who + " finished"; alertBody = "Done after " + Logic.FmtDur(workedFor) + ", waiting for your next prompt."; }
            }
        changed:
            Raise();
            // A new reply or title lands in the transcript around these events: pick it up now, not at the next 4 s tick.
            if (ev == "SessionStart" || ev == "Stop") Task.Run(() => SyncSessions());
            if (alertTitle != null && Cfg.NotifySessions)
            {
                Notifier(alertTitle, alertBody ?? "");
                try { AttentionRaised?.Invoke(); } catch { }
                try { SessionAlertRaised?.Invoke(id); } catch { }
            }
        }

        public bool FocusSession(string id)
        {
            string project = null, cwd = null;
            lock (_sessLock)
            {
                SessionInfo s;
                if (_sessions.TryGetValue(id, out s)) { project = s.Project; cwd = s.Cwd; }
            }
            return (project != null || cwd != null) && SystemEnv.FocusWindowForProject(project, cwd);
        }

        static string Clip(string s, int n) { return s == null ? null : s.Length > n ? s.Substring(0, n) : s; }

        /// <summary>"dismiss" = I saw it (needs-you becomes idle). "forget" = remove the entry.</summary>
        void SessionAction(string id, string act)
        {
            lock (_sessLock)
            {
                if (act == "forget-session")
                {
                    // Tombstone it: a session Claude Code still lists as alive must not come straight back from the registry.
                    // It returns when it does something new (a later hook event or a status change).
                    var t = Util.Now();
                    if (id == "all") { foreach (var k in _sessions.Keys.ToList()) _ended[k] = t; _sessions.Clear(); }
                    else if (_sessions.Remove(id)) _ended[id] = t;
                }
                else foreach (var s in _sessions.Values.Where(x => (id == "all" || x.Id == id) && x.State == "attention").ToList())
                { s.State = "idle"; s.Since = Util.Now(); s.Message = "Waiting for your next prompt"; }
            }
            Raise();
        }

        public List<SessionInfo> Sessions()
        {
            var now = Util.Now();
            lock (_sessLock)
            {
                // A session whose process we can see is alive however quiet it is; only hook-only sessions can be "crashed terminals".
                foreach (var k in _sessions.Where(x => x.Value.Pid == 0 && x.Value.Source == null && now - x.Value.LastEvent > ForgetAfterMs).Select(x => x.Key).ToList()) _sessions.Remove(k);
                Func<SessionInfo, int> rank = s => s.State == "attention" ? 0 : s.State == "working" ? 1 : 2;
                return _sessions.Values.OrderBy(rank).ThenByDescending(s => s.LastEvent).Select(s => new SessionInfo
                {
                    Id = s.Id, Tool = s.Tool, Account = s.Account, Project = s.Project, Cwd = s.Cwd,
                    State = s.State, Message = s.Message, Since = s.Since, LastEvent = s.LastEvent,
                    Title = s.Title ?? Clip(s.LastPrompt, 90), Model = s.Model, Entry = s.Entry, Tokens = s.Tokens, ContextPct = s.ContextPct,
                }).ToList();
            }
        }

        // ---------- reconciling the hooks with what Claude Code itself records ----------
        // Hooks only tell us about events that happen while this app runs. Claude Code also keeps a file per live process
        // (<config dir>\sessions\<pid>.json: session id, folder, busy/idle) and a transcript per session (title, model).
        // Reading both finds sessions that started before the app, drops sessions whose process is gone, and fills in
        // the title and model that no hook payload carries.
        Timer _sessTimer;

        public void StartSessionWatch()
        {
            if (_sessTimer == null) _sessTimer = new Timer(_ => SyncSessions(true), null, 1500, 4000);
        }

        class MetaJob { public string Id, ProfileDir, Root, Path, Stamp; }

        /// <summary>
        /// Caller holds _sessLock. Adds / updates the open conversations of a tool without hooks (source "codex" | "antigravity"),
        /// drops the ones that closed (after two misses). Returns true if anything changed.
        /// </summary>
        bool ApplyExternal(string source, string tool, List<ExternalLive> live, long now)
        {
            var prefix = source + ":";
            var changed = false;
            var seen = new HashSet<string>();
            foreach (var c in live)
            {
                var id = prefix + c.Id;
                seen.Add(id); _extEndedMisses.Remove(id);
                long endedAt;
                if (_ended.TryGetValue(id, out endedAt) && Math.Max(c.StatusAt, c.LastActivity) <= endedAt) continue; // removed with the X button, nothing new since
                _ended.Remove(id);
                SessionInfo s;
                if (!_sessions.TryGetValue(id, out s)) { s = new SessionInfo { Id = id, Tool = tool, Source = source, Since = c.StatusAt > 0 ? c.StatusAt : now }; _sessions[id] = s; changed = true; }
                s.Misses = 0;
                var project = Clip(SessionMeta.ProjectName(c.Cwd), 80);
                var title = Clip(c.Title, 140);
                var entry = c.Originator == "codex_vscode" ? "codex-vscode" : Clip(c.Originator, 40);
                if (s.State != c.State) { s.State = c.State; s.Since = c.StatusAt > 0 ? c.StatusAt : now; changed = true; }
                s.Message = c.State == "working" ? null : "Waiting for your next prompt";
                if (s.Title != title || s.Model != c.Model || s.Project != project || s.Tokens != c.Tokens || s.ContextPct != c.ContextPct || s.Entry != entry) changed = true;
                s.Account = tool; s.Title = title; s.Model = c.Model; s.Project = project; s.Entry = entry;
                s.Root = c.Cwd; s.Cwd = c.Cwd; s.Tokens = c.Tokens; s.ContextPct = c.ContextPct;
                s.LastEvent = Math.Max(c.LastActivity, c.StatusAt);
            }
            foreach (var s in _sessions.Values.Where(x => x.Source == source && !seen.Contains(x.Id)).ToList())
            {
                // Closed (or no longer listed). Two misses in a row before dropping, like the Claude registry.
                // No tombstone: it may be reopened to read an old conversation, whose last event predates any tombstone.
                if (++s.Misses < 2) continue;
                _sessions.Remove(s.Id); changed = true;
            }
            // A conversation removed with the X button stays hidden while it is still listed and quiet. Once it has really gone
            // (two syncs without it), forget the tombstone so that opening it again lists it again.
            foreach (var k in _ended.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !seen.Contains(k)).ToList())
            {
                int m; _extEndedMisses.TryGetValue(k, out m);
                if (++m >= 2) { _ended.Remove(k); _extEndedMisses.Remove(k); } else _extEndedMisses[k] = m;
            }
            return changed;
        }

        readonly Dictionary<string, int> _extEndedMisses = new Dictionary<string, int>();

        /// <summary>Caller holds _sessLock. The tool is switched off: its rows and tombstones go at once.</summary>
        bool ClearExternal(string source)
        {
            var prefix = source + ":";
            var ids = _sessions.Values.Where(x => x.Source == source).Select(x => x.Id).ToList();
            foreach (var id in ids) _sessions.Remove(id);
            foreach (var k in _ended.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _ended.Remove(k);
            foreach (var k in _extEndedMisses.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) _extEndedMisses.Remove(k);
            return ids.Count > 0;
        }

        readonly object _syncGate = new object();

        /// <summary>Reconciles now. A caller that asks explicitly waits for a run already in progress, so its request is never lost;
        /// the background timer passes <paramref name="skipIfBusy"/> and simply tries again on its next tick.</summary>
        public void SyncSessions(bool skipIfBusy = false)
        {
            if (skipIfBusy) { if (!Monitor.TryEnter(_syncGate)) return; }
            else Monitor.Enter(_syncGate);
            try
            {
                var changed = false;
                List<RegistryEntry> reg = null;
                try { reg = SessionMeta.ReadRegistry(Cfg.ClaudeProfiles.ToList()); }
                catch (Exception e) { Util.Log("session registry: " + e.Message); }

                // Codex and Antigravity have no hooks: their open conversations are read from their own files / local server
                // (CodexSessions, AntigravitySessions). null = unreadable, keep what we have.
                List<ExternalLive> codex = null, agy = null;
                var codexOn = Cfg.Codex == null || Cfg.Codex.Enabled;
                var agyOn = Cfg.Antigravity == null || Cfg.Antigravity.Enabled;
                if (codexOn) codex = CodexSessions.ReadLive(CodexProvider.HomeDir(Cfg.Codex));
                if (agyOn) agy = AntigravitySessions.ReadLive();

                var jobs = new List<MetaJob>();
                lock (_sessLock)
                {
                    var now = Util.Now();
                    if (!codexOn) changed |= ClearExternal("codex");
                    else if (codex != null) changed |= ApplyExternal("codex", "Codex", codex, now);
                    if (!agyOn) changed |= ClearExternal("antigravity");
                    else if (agy != null) changed |= ApplyExternal("antigravity", "Antigravity", agy, now);
                    if (reg != null)
                    {
                        var alive = new HashSet<int>(reg.Select(r => r.Pid));
                        foreach (var e in reg)
                        {
                            long endedAt;
                            if (_ended.TryGetValue(e.SessionId, out endedAt) && e.StatusAt <= endedAt) continue; // closed or removed by the user
                            var busy = e.Status == "busy";
                            SessionInfo s;
                            if (!_sessions.TryGetValue(e.SessionId, out s))
                            {
                                s = new SessionInfo
                                {
                                    Id = e.SessionId, Tool = "Claude", Account = Clip(e.ProfileName, 80),
                                    State = busy ? "working" : "idle", Since = e.StatusAt > 0 ? e.StatusAt : now,
                                    LastEvent = Math.Max(e.UpdatedAt, e.StatusAt), EventTs = e.StatusAt,
                                    TurnStart = busy ? e.StatusAt : 0,
                                    Message = busy ? null : "Waiting for your next prompt",
                                };
                                _sessions[e.SessionId] = s;
                                _ended.Remove(e.SessionId);
                                changed = true;
                            }
                            else if (s.State != "attention" && e.StatusAt > s.EventTs + 3000)
                            {
                                // Claude Code's own busy/idle is newer than the last hook we applied (a lost or late hook): believe it.
                                // "attention" is never overridden: the registry does not say whether Claude waits for a permission.
                                var want = busy ? "working" : "idle";
                                if (s.State != want)
                                {
                                    s.State = want; s.Since = e.StatusAt; s.EventTs = e.StatusAt;
                                    s.Message = busy ? null : "Waiting for your next prompt";
                                    s.TurnStart = busy ? e.StatusAt : 0;
                                    changed = true;
                                }
                            }
                            s.LastEvent = Math.Max(s.LastEvent, Math.Max(e.UpdatedAt, e.StatusAt));
                            s.Pid = e.Pid; s.Misses = 0; s.ProfileDir = e.ProfileDir;
                            var acct = Clip(e.ProfileName, 80);
                            if (!string.IsNullOrEmpty(acct) && s.Account != acct) { s.Account = acct; changed = true; }
                            var entry = Clip(e.Entrypoint, 40);
                            if (s.Entry != entry) { s.Entry = entry; changed = true; }
                            // The registry's folder is the one the session started in, so it wins over whatever the hooks saw first.
                            if (!string.IsNullOrEmpty(e.Cwd) && s.Root != e.Cwd)
                            {
                                s.Root = e.Cwd; s.Cwd = e.Cwd; s.Project = Clip(SessionMeta.ProjectName(e.Cwd), 80);
                                changed = true;
                            }
                        }
                        // A pid we matched before that is no longer listed: the process ended without a SessionEnd (crash, killed terminal).
                        // Two misses in a row, because a file that is being rewritten is briefly unreadable.
                        foreach (var s in _sessions.Values.Where(x => x.Pid > 0 && !alive.Contains(x.Pid)).ToList())
                        {
                            if (++s.Misses < 2) continue;
                            _sessions.Remove(s.Id); _ended[s.Id] = now; changed = true;
                        }
                    }
                    foreach (var s in _sessions.Values)
                        if (!string.IsNullOrEmpty(s.TranscriptPath) || !string.IsNullOrEmpty(s.ProfileDir))
                            jobs.Add(new MetaJob { Id = s.Id, ProfileDir = s.ProfileDir, Root = s.Root, Path = s.TranscriptPath, Stamp = s.MetaStamp });
                }

                // File reads happen outside the lock; an unchanged transcript (same length and timestamp) is skipped.
                var results = new List<Tuple<MetaJob, string, string, TranscriptMeta>>();
                foreach (var jb in jobs)
                {
                    try
                    {
                        var path = jb.Path ?? SessionMeta.FindTranscript(jb.ProfileDir, jb.Id, jb.Root);
                        if (path == null || !File.Exists(path)) continue;
                        var fi = new FileInfo(path);
                        var stamp = fi.Length + "/" + fi.LastWriteTimeUtc.Ticks;
                        if (stamp == jb.Stamp && path == jb.Path) continue;
                        results.Add(Tuple.Create(jb, path, stamp, SessionMeta.ReadTranscript(path)));
                    }
                    catch { }
                }
                if (results.Count > 0)
                    lock (_sessLock)
                        foreach (var r in results)
                        {
                            SessionInfo s;
                            if (!_sessions.TryGetValue(r.Item1.Id, out s)) continue;
                            s.TranscriptPath = r.Item2; s.MetaStamp = r.Item3;
                            var m = r.Item4;
                            if (m.Title != null && m.Title != s.Title) { s.Title = m.Title; changed = true; }
                            if (m.LastPrompt != null && m.LastPrompt != s.LastPrompt) { s.LastPrompt = m.LastPrompt; changed = true; }
                            if (m.Model != null && m.Model != s.Model) { s.Model = m.Model; changed = true; }
                        }
                if (changed) Raise();
            }
            catch (Exception e) { Util.Log("session sync: " + e.Message); }
            finally { Monitor.Exit(_syncGate); }
        }

        public int AttentionCount() { return Sessions().Count(s => s.State == "attention"); }

        // ---------- views of the state ----------
        /// <summary>JSON for the widget: state + public config.</summary>
        public JObject ToWidgetJson()
        {
            JObject o;
            lock (_stateLock) o = JObject.FromObject(State, Newtonsoft.Json.JsonSerializer.Create(AppConfig.Json));
            o["cfg"] = Cfg.ToPublic();
            o["sessions"] = JArray.FromObject(Sessions(), Newtonsoft.Json.JsonSerializer.Create(AppConfig.Json));
            return o;
        }

        /// <summary>JSON for the Chrome extension (/data).</summary>
        public JObject ToDataJson()
        {
            JObject o;
            lock (_stateLock) o = JObject.FromObject(State, Newtonsoft.Json.JsonSerializer.Create(AppConfig.Json));
            o["app"] = "ai-quota-desktop";
            o["sessions"] = JArray.FromObject(Sessions(), Newtonsoft.Json.JsonSerializer.Create(AppConfig.Json));
            return o;
        }

        public string TrayTooltip()
        {
            List<Account> accounts;
            lock (_stateLock) accounts = State.Accounts.ToList();
            var best = Logic.RecommendBest(accounts);
            var lines = accounts.Where(a => !a.Hidden).Select(a =>
            {
                string u;
                if (!string.IsNullOrEmpty(a.Error)) u = "⚠";
                else if (a.Windows.Count == 0) u = "–";
                else u = Math.Round(a.Windows.Max(w => Logic.Used(Logic.Normalize(w)))) + "% used";
                return a.Name + ": " + u;
            });
            var need = AttentionCount();
            var s = (need > 0 ? "🔔 " + need + " session" + (need > 1 ? "s need" : " needs") + " you\n" : "") +
                "AI Quota" + (best != null ? " — suggested: " + best.Acc.Name : "") + "\n" + string.Join("\n", lines);
            return s.Length > 127 ? s.Substring(0, 127) : s;
        }

        public List<Account> Accounts() { lock (_stateLock) return State.Accounts.ToList(); }

        // ---------- actions ----------
        public async Task<JObject> DoAction(string id, string act)
        {
            var p = Cfg.ClaudeProfiles.FirstOrDefault(x => x.Id == id);
            if (act == "hide" || act == "unhide")
            {
                Cfg.Hidden = act == "hide" ? Cfg.Hidden.Union(new[] { id }).ToList() : Cfg.Hidden.Where(x => x != id).ToList();
                Cfg.Save();
                lock (_stateLock) foreach (var a in State.Accounts) a.Hidden = Cfg.Hidden.Contains(a.Id);
                Raise();
                return new JObject { { "ok", true } };
            }
            if (act == "dismiss-session" || act == "forget-session") { SessionAction(id, act); return new JObject { { "ok", true } }; }
            if (act == "focus-session") { return new JObject { { "ok", FocusSession(id) } }; }
            if (act == "web-codex") { SystemEnv.OpenUrl("https://chatgpt.com/codex"); return new JObject { { "ok", true } }; }
            if (p == null) return new JObject { { "ok", false } };
            if (string.IsNullOrWhiteSpace(p.Dir))
            {
                Notifier("No folder set", "Choose a folder for “" + p.Name + "” in Settings first.");
                return new JObject { { "ok", false } };
            }

            if (act == "activate")
            {
                var value = SystemEnv.ConfigDirFor(p);
                await Task.Run(() => SystemEnv.SetUser("CLAUDE_CONFIG_DIR", value)).ConfigureAwait(false);
                lock (_stateLock) foreach (var a in State.Accounts) if (a.Provider == "claude") a.Active = a.Id == id;
                Raise();
                var t = RefreshAll();
                Notifier("Active Claude: " + p.Name, "Applies to every new terminal. For VS Code, restart VS Code.");
                return new JObject { { "ok", true } };
            }
            if (act == "terminal") { SystemEnv.OpenTerminal(p, "claude"); return new JObject { { "ok", true } }; }
            if (act == "login")
            {
                ClaudeProvider.ForgetEmail(p.Dir); // the account in this folder may be about to change
                var credFile = ClaudeProvider.CredFile(p.Dir);
                var hadFile = File.Exists(credFile);
                var prevWrite = hadFile ? File.GetLastWriteTimeUtc(credFile) : DateTime.MinValue;
                SystemEnv.OpenTerminal(p, "claude /login");
                var watcher = Task.Run(async () =>
                {
                    for (var i = 0; i < 90; i++)
                    {
                        await Task.Delay(2000).ConfigureAwait(false);
                        try
                        {
                            if (File.Exists(credFile) && (!hadFile || File.GetLastWriteTimeUtc(credFile) != prevWrite))
                            {
                                await Task.Delay(500).ConfigureAwait(false);
                                var _ = RefreshAll(true);
                                break;
                            }
                        }
                        catch { }
                    }
                });
                return new JObject { { "ok", true } };
            }
            return new JObject { { "ok", false } };
        }

        static List<Account> ApplyOrder(List<Account> accounts, List<string> order)
        {
            if (order == null || order.Count == 0 || accounts.Count < 2) return accounts;
            var rank = new Dictionary<string, int>();
            for (var i = 0; i < order.Count; i++)
                if (!string.IsNullOrEmpty(order[i]) && !rank.ContainsKey(order[i])) rank[order[i]] = i;
            return accounts
                .Select((a, i) => new { a, r = a.Id != null && rank.ContainsKey(a.Id) ? rank[a.Id] : order.Count + i })
                .OrderBy(x => x.r)
                .Select(x => x.a)
                .ToList();
        }

        public void SetOrder(List<string> visibleIds)
        {
            var next = new List<string>();
            var seen = new HashSet<string>();
            if (visibleIds != null)
                foreach (var id in visibleIds)
                    if (!string.IsNullOrEmpty(id) && seen.Add(id)) next.Add(id);
            if (Cfg.CardOrder != null)
                foreach (var id in Cfg.CardOrder)
                    if (!string.IsNullOrEmpty(id) && seen.Add(id)) next.Add(id);
            Cfg.CardOrder = next;
            Cfg.Save();
            lock (_stateLock) State.Accounts = ApplyOrder(State.Accounts, next);
            Raise();
        }

        /// <summary>Applies the settings sent by the widget.</summary>
        public void SaveConfig(JToken payload)
        {
            var next = payload.ToObject<AppConfig>(Newtonsoft.Json.JsonSerializer.Create(AppConfig.Json));
            next.Theme = AppConfig.NormTheme(next.Theme);
            // Things the widget never sees must survive the round trip.
            next.Bounds = Cfg.Bounds;
            next.ApiToken = Cfg.ApiToken;
            next.PairedOrigin = Cfg.PairedOrigin;
            next.ResetSeen = Cfg.ResetSeen;
            next.NoPersist = Cfg.NoPersist; // a settings file that could not be read stays protected
            next.Layout = Cfg.Layout;
            next.CardOrder = Cfg.CardOrder;
            if (next.ClaudeProfiles == null || next.ClaudeProfiles.Count == 0) next.ClaudeProfiles = Cfg.ClaudeProfiles;
            if (next.Hidden == null) next.Hidden = Cfg.Hidden;
            if (next.Codex == null) next.Codex = Cfg.Codex;
            if (next.Antigravity == null) next.Antigravity = Cfg.Antigravity;
            lock (AppConfig.Gate) { Cfg = next; }
            Cfg.Save();
            SystemEnv.SetStartup(Cfg.StartWithWindows);
            RestartTimer();
            var t = RefreshAll();
        }
    }
}
