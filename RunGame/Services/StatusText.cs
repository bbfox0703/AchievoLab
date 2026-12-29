using System;
using System.Collections.Generic;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// Wording for the status bar.
    /// </summary>
    public static class StatusText
    {
        /// <summary>
        /// Describes a Steam EResult code.
        /// </summary>
        public static string DescribeSteamResult(int result) => result switch
        {
            1 => "Success",
            2 => "Steam reported a failure - you may have no statistics for this game",
            3 => "No connection to Steam",
            8 => "Invalid parameter",
            10 => "Steam is busy",
            15 => "Access denied",
            16 => "Timed out",
            20 => "Steam service unavailable",
            21 => "Not logged on to Steam",
            _ => $"Steam error {result}"
        };

        /// <summary>
        /// Describes a refusal by Steam's servers that arrived after a Store had been accepted.
        /// </summary>
        public static string DescribeStoreRejection(int result) =>
            result == 8
                ? "Steam REJECTED the last stored changes: a value broke one of the game's rules and was put back."
                : $"Steam REJECTED the last stored changes ({DescribeSteamResult(result)}).";

        /// <summary>
        /// Describes what is staged after a bulk change of the checkboxes. Rows with a timer are
        /// counted apart: Store skips them, and unticking one does not cancel its timer.
        /// </summary>
        public static string DescribeStagedChanges(
            string prefix, IEnumerable<AchievementInfo> achievements, Func<AchievementInfo, bool> hasTimer)
        {
            int toUnlock = 0, toLock = 0, timers = 0;
            foreach (var a in achievements)
            {
                if (hasTimer(a))
                    timers++;
                else if (a.IsModified && !a.IsProtected)
                {
                    if (a.DesiredAchieved) toUnlock++;
                    else toLock++;
                }
            }

            string text = toUnlock + toLock == 0
                ? $"{prefix}. No pending changes."
                : $"{prefix}. Pending: {toUnlock} to unlock, {toLock} to lock — press Store to apply.";

            return timers == 0
                ? text
                : $"{text} {timers} scheduled timer(s) remain active — use Reset All Timers to cancel.";
        }
    }
}
