using System;
using Unity.Services.Analytics;
using UnityEngine;

namespace StackSurge.Meta
{
    /// <summary>
    /// Gameplay events for Unity Analytics, used to set achievement and challenge goals from what players
    /// really reach. Sent only while <see cref="AnalyticsConsent.IsCollecting"/>, so the consent rules apply.
    /// Unity drops a custom event that isn't defined in the dashboard (Analytics > Event Manager), so the
    /// event and every parameter below must be created there, with the same names and types (runCompleted is a boolean, the rest are integers).
    /// </summary>
    public static class GameplayAnalytics
    {
        public const string RunEndedEvent = "runEnded";

        /// <summary>One event per finished run: completed (game over) or ended early from the pause menu.</summary>
        public static void RunEnded(RunStats run, int streak)
        {
            if (!AnalyticsConsent.IsCollecting) return;
            try
            {
                AnalyticsService.Instance.RecordEvent(new CustomEvent(RunEndedEvent)
                {
                    { "runCompleted", run.Completed },
                    { "runScore", run.Score },
                    { "runSeconds", Mathf.FloorToInt(run.SecondsAlive) },
                    { "longestChain", run.LongestChain },
                    { "combos", run.Combos },
                    { "chainsMade", run.ChainsMade },
                    { "rowClears", run.RowsCleared },
                    { "perfectClears", run.PerfectClears },
                    { "bombs", run.Bombs },
                    { "match5s", run.Match5s },
                    { "dailyStreak", streak },
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GameplayAnalytics] runEnded not recorded: " + ex.Message);
            }
        }
    }
}
