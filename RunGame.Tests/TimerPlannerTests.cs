using System;
using System.Collections.Generic;
using System.Linq;
using RunGame.Models;
using RunGame.Services;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class TimerPlannerTests
    {
        private static readonly DateTime Noon = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Unspecified);

        [Fact]
        public void SelectForScheduling_LeavesExistingTimersAlone()
        {
            var timed = Achievement("A", desired: true);
            var added = Achievement("B", desired: true);

            var batch = TimerPlanner.SelectForScheduling([timed, added], a => a == timed, out int unchanged);

            Assert.Same(added, Assert.Single(batch));
            Assert.Equal(1, unchanged);
        }

        [Fact]
        public void SelectForScheduling_WithOnlyTimedRows_ReschedulesThem()
        {
            var ticked = new[] { Achievement("A", desired: true), Achievement("B", desired: true) };

            Assert.Equal(ticked, TimerPlanner.SelectForScheduling(ticked, _ => true, out int unchanged));
            Assert.Equal(0, unchanged);
        }

        [Fact]
        public void SelectForScheduling_WithNoTimers_TakesEverything()
        {
            var ticked = new[] { Achievement("A", desired: true), Achievement("B", desired: true) };

            Assert.Equal(ticked, TimerPlanner.SelectForScheduling(ticked, _ => false, out int unchanged));
            Assert.Equal(0, unchanged);
        }

        private static string? Conflict(
            AchievementInfo[] all, string[] batch, DateTime time, Dictionary<string, DateTime>? timers = null) =>
            TimerPlanner.FindOrderConflict(all, batch.ToHashSet(), time,
                id => timers != null && timers.TryGetValue(id, out var t) ? t : null);

        [Theory]
        [InlineData(-60, true)]
        [InlineData(0, false)]  // the completionist is committed last anyway
        [InlineData(60, false)]
        public void CompletionistInTheBatch_MustNotComeBeforeAnExistingTimer(int offsetSeconds, bool conflicts)
        {
            var all = new[] { Achievement("A"), Achievement("B"), Completionist("ALL") };
            var timers = new Dictionary<string, DateTime> { ["A"] = Noon, ["B"] = Noon.AddHours(-1) };

            var conflict = Conflict(all, ["ALL"], Noon.AddSeconds(offsetSeconds), timers);

            Assert.Equal(conflicts, conflict != null);
            if (conflicts)
            {
                Assert.Contains("\"ALL\"", conflict);
                Assert.Contains("\"A\" at 2026-01-01 12:00:00.0", conflict);
            }
        }

        [Theory]
        [InlineData(60, true)]
        [InlineData(0, false)]
        [InlineData(-60, false)]
        public void OrdinaryAchievementInTheBatch_MustNotComeAfterAScheduledCompletionist(int offsetSeconds, bool conflicts)
        {
            var all = new[] { Achievement("A"), Completionist("ALL") };
            var timers = new Dictionary<string, DateTime> { ["ALL"] = Noon, ["A"] = Noon.AddHours(-1) };

            Assert.Equal(conflicts, Conflict(all, ["A"], Noon.AddSeconds(offsetSeconds), timers) != null);
        }

        [Fact]
        public void MovingEverythingTogether_IsNoConflict()
        {
            var all = new[] { Achievement("A"), Completionist("ALL") };
            var timers = new Dictionary<string, DateTime> { ["A"] = Noon.AddHours(5), ["ALL"] = Noon.AddHours(5) };

            Assert.Null(Conflict(all, ["A", "ALL"], Noon, timers));
        }

        [Fact]
        public void ExistingConflict_IsNotBlamedOnAnUnrelatedBatch()
        {
            var all = new[] { Achievement("A"), Achievement("B"), Completionist("ALL") };
            var timers = new Dictionary<string, DateTime> { ["ALL"] = Noon, ["A"] = Noon.AddHours(1) };

            Assert.Null(Conflict(all, ["B"], Noon.AddHours(-1), timers));
        }

        [Fact]
        public void UnlockedProtectedAndUntimedAchievements_DoNotMatter()
        {
            var all = new[]
            {
                Achievement("DONE", achieved: true), Achievement("PROTECTED", permission: 1), Achievement("UNTIMED"), Completionist("ALL")
            };
            var timers = new Dictionary<string, DateTime> { ["DONE"] = Noon.AddHours(1), ["PROTECTED"] = Noon.AddHours(1) };

            Assert.Null(Conflict(all, ["ALL"], Noon, timers));
            Assert.Null(Conflict(all, [], Noon));
        }

        [Fact]
        public void TimesOfDifferentKind_AreComparedAsTheSameInstant()
        {
            var all = new[] { Achievement("A"), Completionist("ALL") };
            var timers = new Dictionary<string, DateTime> { ["A"] = Noon.ToUniversalTime() };

            Assert.Null(Conflict(all, ["ALL"], Noon, timers));
            Assert.NotNull(Conflict(all, ["ALL"], Noon.AddMilliseconds(-100), timers));
        }
    }
}
