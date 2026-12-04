using System;
using System.Collections.Generic;
using System.Linq;

namespace AIQuota
{
    // JSON is serialized with camelCase names, so these match what widget.js and the Chrome extension expect.

    public class Win
    {
        public string Key { get; set; }
        public string Label { get; set; }
        public bool Weekly { get; set; }
        public int Order { get; set; }
        public double UsedPct { get; set; }
        public long? ResetsAt { get; set; }
        public bool Refilled { get; set; }
    }

    public class ActionDef
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public bool Primary { get; set; }
    }

    public class ResetCredits
    {
        public int Available { get; set; }
        public int Applicable { get; set; }
        public long? Since { get; set; }
    }

    public class Account
    {
        public string Id { get; set; }
        public string Provider { get; set; }
        public string Name { get; set; }
        public string Detail { get; set; }
        public string Plan { get; set; }
        public string Source { get; set; }
        public bool Active { get; set; }
        public bool Hidden { get; set; }
        public long? UpdatedAt { get; set; }
        public string Error { get; set; }
        public string Tip { get; set; }
        public string ResetNotice { get; set; }
        public ResetCredits ResetCredits { get; set; }
        public List<Win> Windows { get; set; } = new List<Win>();
        public List<ActionDef> Actions { get; set; } = new List<ActionDef>();
    }

    public class QuotaState
    {
        public List<Account> Accounts { get; set; } = new List<Account>();
        public long? UpdatedAt { get; set; }
        public bool Loading { get; set; }
    }

    /// <summary>What a provider returns for one account.</summary>
    public class ProviderResult
    {
        public List<Win> Windows = new List<Win>();
        public string Plan;
        public string Detail;
        public string Tip;
        public long? UpdatedAt;
        public ResetCredits ResetCredits;
    }

    /// <summary>Shared quota rules (notifications, recommendation, durations). Same logic the UI uses.</summary>
    public static class Logic
    {
        public static double Used(Win w) { return Math.Max(0, Math.Min(100, w.UsedPct)); }
        public static double Left(Win w) { return 100 - Used(w); }

        /// <summary>A window past its reset time counts as refilled.</summary>
        public static Win Normalize(Win w)
        {
            if (w.ResetsAt.HasValue && w.ResetsAt.Value < Util.Now())
                return new Win { Key = w.Key, Label = w.Label, Weekly = w.Weekly, Order = w.Order, UsedPct = 0, ResetsAt = null, Refilled = true };
            return w;
        }

        public class Alert { public Account Acc; public Win W; public double L; public long Ms; }

        /// <summary>"Don't waste your tokens": a weekly limit that resets within 6 hours (<75% used) or 3 hours (<85% used).</summary>
        // (Same numbers as WASTE_* in shared/quota-ui.js.)
        public const long Waste6hMs = 6L * 3600000;
        public const double Waste6hBelowUsed = 75;
        public const long Waste3hMs = 3L * 3600000;
        public const double Waste3hBelowUsed = 85;

        public static bool IsWasting(Win w, long? ms)
        {
            if (!w.Weekly || !ms.HasValue || ms.Value <= 0) return false;
            var u = Used(w);
            return (ms.Value < Waste3hMs && u < Waste3hBelowUsed) || (ms.Value < Waste6hMs && u < Waste6hBelowUsed);
        }

        public static string WasteStage(long ms)
        {
            if (ms < 3600000L) return "last-hour";
            if (ms < Waste3hMs) return "3h";
            return "6h";
        }

        public static List<Alert> WasteAlerts(IEnumerable<Account> accounts)
        {
            var list = new List<Alert>();
            var now = Util.Now();
            foreach (var a in accounts)
            {
                if (a.Hidden || !string.IsNullOrEmpty(a.Error)) continue;
                foreach (var w0 in a.Windows)
                {
                    var w = Normalize(w0);
                    if (!w.Weekly || !w.ResetsAt.HasValue) continue;
                    var ms = w.ResetsAt.Value - now;
                    if (IsWasting(w, ms)) list.Add(new Alert { Acc = a, W = w, L = Left(w), Ms = ms });
                }
            }
            return list.OrderBy(x => x.Ms).ToList();
        }

        public class Best
        {
            public Account Acc;
            public double Score;
            public double Used;
            public bool Urgent;
            public long UrgentMs;
            public double UrgentLeft;
            public bool ClaudeOnly;
        }

        static List<Win> MainWindows(Account a)
        {
            var norm = a.Windows.Select(Normalize).ToList();
            var main = norm.Where(w => w.Key == null || !w.Key.StartsWith("seven_day_", StringComparison.Ordinal)).ToList();
            return main.Count > 0 ? main : norm;
        }

        static long? SoonestWeeklyReset(List<Win> wins)
        {
            long? best = null;
            foreach (var w in wins)
                if (w.Weekly && w.ResetsAt.HasValue && (!best.HasValue || w.ResetsAt.Value < best.Value)) best = w.ResetsAt.Value;
            return best;
        }

        /// <summary>Recommendation: prioritize burning soon-to-expire weekly quota when short-term headroom exists, else most headroom.</summary>
        public static Best RecommendBest(IEnumerable<Account> accounts)
        {
            var valid = accounts.Where(a => !a.Hidden && string.IsNullOrEmpty(a.Error) && a.Windows.Count > 0).ToList();
            if (valid.Count == 0) return null;
            var claudes = valid.Where(a => a.Provider == "claude").ToList();
            var claudeOnly = claudes.Count > 1;
            var pool = claudeOnly ? claudes : valid;

            var now = Util.Now();
            Best urgent = null;
            Best normal = null;

            foreach (var a in pool)
            {
                var wins = MainWindows(a);
                var score = wins.Min(w => Left(w));
                var soonestWeekly = SoonestWeeklyReset(wins);

                var shortOk = wins.Where(w => !w.Weekly).All(w => Left(w) >= 15);
                if (shortOk)
                {
                    Win urgentWin = null;
                    long urgentMs = long.MaxValue;
                    foreach (var w in wins)
                    {
                        if (!w.Weekly || !w.ResetsAt.HasValue) continue;
                        var ms = w.ResetsAt.Value - now;
                        if (IsWasting(w, ms) && ms < urgentMs) { urgentMs = ms; urgentWin = w; }
                    }
                    if (urgentWin != null)
                    {
                        var cand = new Best
                        {
                            Acc = a, Score = score, Used = 100 - score,
                            Urgent = true, UrgentMs = urgentMs, UrgentLeft = Left(urgentWin), ClaudeOnly = claudeOnly,
                        };
                        if (urgent == null || cand.UrgentMs < urgent.UrgentMs || (cand.UrgentMs == urgent.UrgentMs && cand.Score > urgent.Score))
                            urgent = cand;
                    }
                }

                var normCand = new Best { Acc = a, Score = score, Used = 100 - score, ClaudeOnly = claudeOnly };
                if (normal == null || normCand.Score > normal.Score ||
                    (Math.Abs(normCand.Score - normal.Score) < 0.01 && (soonestWeekly ?? long.MaxValue) < (SoonestWeeklyReset(MainWindows(normal.Acc)) ?? long.MaxValue)))
                    normal = normCand;
            }
            return urgent ?? normal;
        }

        public static Best Recommend(IEnumerable<Account> accounts) { return RecommendBest(accounts); }

        public static string FmtDur(long ms)
        {
            if (ms <= 0) return "now";
            var m = (long)Math.Round(ms / 60000.0);
            long d = m / 1440, h = (m % 1440) / 60, mm = m % 60;
            if (d > 0) return d + "d " + h + "h";
            if (h > 0) return h + "h " + mm + "m";
            return mm + "m";
        }
    }
}
