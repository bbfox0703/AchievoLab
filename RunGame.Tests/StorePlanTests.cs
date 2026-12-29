using System;
using System.Collections.Generic;
using System.Linq;
using RunGame.Models;
using RunGame.Services;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class StorePlanTests
    {
        private static StorePlan Create(
            AchievementInfo[] all, StatInfo[]? stats = null, bool statsEnabled = true,
            string[]? timers = null, bool protect = true, AchievementInfo[]? visible = null) =>
            StorePlan.Create(all, visible ?? all, stats ?? [], statsEnabled,
                a => timers?.Contains(a.Id) == true, protect);

        [Fact]
        public void NothingChanged_IsRefused()
        {
            var plan = Create([Achievement("A"), Achievement("B", achieved: true)], [IntStat("i", 1, 1)]);

            Assert.Contains("No changes to store", plan.Refusal);
            Assert.DoesNotContain("only stored while", plan.Refusal);
        }

        [Fact]
        public void StatisticsAlone_CanBeStoredAndAreListedWithOldAndNewValue()
        {
            var plan = Create([Achievement("A")], [IntStat("i", 1, 2), FloatStat("f", 0.125f, 0.25f), IntStat("same", 3, 3)]);

            Assert.Null(plan.Refusal);
            Assert.Empty(plan.Achievements);
            Assert.Equal(["i", "f"], plan.Statistics.Select(s => s.Id));
            Assert.Contains("2 statistic(s) will be CHANGED", plan.Confirmation);
            Assert.Contains("i: 1 → 2", plan.Confirmation);
            Assert.Contains($"f: {0.125f} → {0.25f}", plan.Confirmation);
            Assert.DoesNotContain("UNLOCKED", plan.Confirmation);
        }

        [Fact]
        public void StatisticsWithoutOptIn_AreNeitherStoredNorListed()
        {
            var stats = new StatInfo[] { IntStat("i", 1, 2) };

            var plan = Create([Achievement("A", desired: true)], stats, statsEnabled: false);
            Assert.Empty(plan.Statistics);
            Assert.DoesNotContain("statistic", plan.Confirmation, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("only stored while", Create([Achievement("A")], stats, statsEnabled: false).Refusal);
        }

        [Fact]
        public void Confirmation_ListsEveryChangeAndNothingElse()
        {
            var all = Enumerable.Range(0, 60).Select(i => Achievement($"UP{i:00}", desired: true))
                .Append(Achievement("DOWN", achieved: true, desired: false))
                .Append(Achievement("UNTOUCHED"))
                .Append(Achievement("PROTECTED", desired: true, permission: 1))
                .ToArray();

            var plan = Create(all);

            Assert.Equal(61, plan.Achievements.Count);
            Assert.All(plan.Achievements, c => Assert.Contains($"\n{c.Id}: ", plan.Confirmation));
            Assert.Contains("60 locked achievement(s) will be UNLOCKED", plan.Confirmation);
            Assert.Contains("1 unlocked achievement(s) will be LOCKED", plan.Confirmation);
            Assert.Contains(new AchievementChange("DOWN", false), plan.Achievements);
            Assert.DoesNotContain("UNTOUCHED", plan.Confirmation);
            Assert.DoesNotContain("PROTECTED", plan.Confirmation);
        }

        [Fact]
        public void Plan_IsNotAffectedByLaterEditsOfTheRows()
        {
            var a = Achievement("A", desired: true);
            var stat = IntStat("i", 1, 2);
            var plan = Create([a, Achievement("B")], [stat]);

            a.DesiredAchieved = false;
            stat.IntValue = 99;

            Assert.Equal([new AchievementChange("A", true)], plan.Achievements);
            Assert.Equal(2, Assert.IsType<IntStatInfo>(Assert.Single(plan.Statistics)).IntValue);
        }

        [Fact]
        public void HiddenRows_AreStoredAndPointedOut()
        {
            var shown = Achievement("A", desired: true);
            var hidden = Achievement("B", desired: true);

            var plan = Create([shown, hidden], visible: [shown]);

            Assert.Equal(2, plan.Achievements.Count);
            Assert.Contains("1 of these achievements are not visible", plan.Confirmation);
            Assert.DoesNotContain("not visible", Create([shown, hidden]).Confirmation);
        }

        [Fact]
        public void UnreadableStatisticInput_RefusesTheWholeStore()
        {
            // Backspacing 100 to an empty box leaves 1 behind, which counts as modified. Replacing it
            // with "x" in one go leaves 100, which does not.
            var modified = IntStat("i", 100, 1);
            Assert.Throws<FormatException>(() => modified.Value = "");
            var unmodified = IntStat("j", 100, 100);
            Assert.Throws<FormatException>(() => unmodified.Value = "x");

            foreach (var stat in new[] { modified, unmodified })
            {
                var plan = Create([Achievement("A", desired: true)], [stat]);
                Assert.Contains($"({stat.Id})", plan.Refusal);
                Assert.Empty(plan.Achievements);
                Assert.Null(Create([Achievement("A", desired: true)], [stat], statsEnabled: false).Refusal);
            }
        }

        [Fact]
        public void InvalidStatistic_RefusesTheWholeStoreWithTheReason()
        {
            var stat = IntStat("i", 5, 4);
            stat.IsIncrementOnly = true;

            var plan = Create([Achievement("A", desired: true)], [stat]);

            Assert.Contains("increment-only", plan.Refusal);
            Assert.Empty(plan.Achievements);
            Assert.Empty(plan.Statistics);
        }

        [Fact]
        public void ProtectedAndReadOnlyStatistics_AreLeftOut()
        {
            var isProtected = IntStat("p", 1, 2);
            isProtected.Permission = 2;
            var readOnly = FloatStat("r", 1, 2);
            readOnly.IsReadOnly = true;

            Assert.NotNull(Create([], [isProtected, readOnly]).Refusal);
        }

        [Fact]
        public void AchievementWithTimer_IsSkippedButDoesNotBlockTheRest()
        {
            var timed = Achievement("T", desired: true);

            var plan = Create([timed, Achievement("A", desired: true)], timers: ["T"]);
            Assert.Equal([new AchievementChange("A", true)], plan.Achievements);
            Assert.Contains("active timer (T)", plan.Confirmation);

            Assert.Contains("active timers: T", Create([timed], timers: ["T"]).Refusal);

            var statsOnly = Create([timed], [IntStat("i", 1, 2)], timers: ["T"]);
            Assert.Null(statsOnly.Refusal);
            Assert.Empty(statsOnly.Achievements);
            Assert.Single(statsOnly.Statistics);
        }

        [Fact]
        public void Completionist_WaitsForAnAchievementThatOnlyHasATimer()
        {
            var all = new[]
            {
                Achievement("T", desired: true), Achievement("A", desired: true), Completionist("ALL", desired: true)
            };

            var plan = Create(all, timers: ["T"]);

            Assert.Empty(plan.Completionists);
            Assert.Equal([new AchievementChange("A", true)], plan.Achievements);
            Assert.Contains("completionist achievement(s) (ALL) will be SKIPPED", plan.Confirmation);
            Assert.Contains("1 still locked", plan.Confirmation);
        }

        [Fact]
        public void Completionist_AloneAndTooEarly_IsRefusedUnlessProtectionIsOff()
        {
            var all = new[] { Achievement("A"), Completionist("ALL", desired: true) };

            Assert.Contains("Completionist protection is ON", Create(all).Refusal);
            Assert.Equal([new AchievementChange("ALL", true)], Create(all, protect: false).Completionists);
        }

        [Fact]
        public void Completionist_WithEverythingElseInTheBatch_IsPlannedLast()
        {
            var plan = Create([Completionist("ALL", desired: true), Achievement("A", desired: true), Achievement("B", achieved: true)]);

            Assert.Equal([new AchievementChange("A", true)], plan.Achievements);
            Assert.Equal([new AchievementChange("ALL", true)], plan.Completionists);
            Assert.Contains("\nALL: ", plan.Confirmation);
            Assert.Contains("2 locked achievement(s) will be UNLOCKED", plan.Confirmation);
        }

        // ---- Executing a plan ----

        [Fact]
        public void Execute_CommitsTheCompletionistAfterEverythingElse()
        {
            var steam = new FakeSteam().Has("A", false).Has("ALL", false).Has("i", 1);
            var plan = Create([Completionist("ALL", desired: true), Achievement("A", desired: true)], [IntStat("i", 1, 2)]);

            var result = StoreRunner.Execute(plan, steam.CreateWriter());

            Assert.Null(result.Failure);
            Assert.Equal(["A=True,i=2", "ALL=True"], steam.Commits);
            Assert.Equal(["A", "ALL"], result.Achievements.Select(c => c.Id));
            Assert.Equal(1, result.StatisticsWritten);
        }

        [Fact]
        public void Execute_WhenTheFirstStepFails_DoesNotTouchTheCompletionist()
        {
            var steam = new FakeSteam { StoreFails = true }.Has("A", false).Has("ALL", false);
            var plan = Create([Completionist("ALL", desired: true), Achievement("A", desired: true)]);

            var result = StoreRunner.Execute(plan, steam.CreateWriter());

            Assert.StartsWith("Store failed.", result.Failure);
            Assert.Empty(result.Achievements);
            Assert.Equal(1, steam.StoreCalls);
        }

        [Fact]
        public void Execute_WhenOnlyTheCompletionistFails_ReportsWhatWasStoredAndWhatWasNot()
        {
            var steam = new FakeSteam().Has("A", false).Has("ALL", false);
            steam.Refuses = (id, _) => id == "ALL";
            var plan = Create([Completionist("ALL", desired: true), Achievement("A", desired: true)]);

            var result = StoreRunner.Execute(plan, steam.CreateWriter());

            Assert.Equal([new AchievementChange("A", true)], result.Achievements);
            Assert.Contains("NOT ALL", result.Failure);
            Assert.Equal(["A=True"], steam.Commits);
        }

        [Fact]
        public void Execute_WhenALoneCompletionistFails_DoesNotClaimAnythingWasStored()
        {
            var steam = new FakeSteam { StoreFails = true }.Has("ALL", false);

            var result = StoreRunner.Execute(Create([Completionist("ALL", desired: true)]), steam.CreateWriter());

            Assert.StartsWith("Store failed.", result.Failure);
            Assert.Empty(result.Achievements);
        }
    }
}
