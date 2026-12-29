using System;
using System.Collections.Generic;
using System.Linq;
using CommonUtilities;
using RunGame.Models;
using RunGame.Services;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class StatsBatchWriterTests
    {
        private static AchievementChange Unlock(string id) => new(id, true);
        private static AchievementChange Lock(string id) => new(id, false);

        [Fact]
        public void Write_CommitsEverythingWithOneStoreStats()
        {
            var steam = new FakeSteam().Has("A", false).Has("B", true).Has("i", 1).Has("f", 1.5f);
            var writer = steam.CreateWriter();
            var committed = new List<AchievementChange>();
            writer.AchievementsCommitted += committed.AddRange;

            var result = writer.Write([Unlock("A"), Lock("B")], [IntStat("i", 1, 2), FloatStat("f", 1.5f, 2.5f)]);

            Assert.True(result.Succeeded);
            Assert.Equal([Unlock("A"), Lock("B")], result.Applied);
            Assert.Equal(2, result.StatisticsWritten);
            Assert.Equal(0, result.AlreadyInState);
            Assert.Empty(result.Rejected);
            Assert.Equal(["A=True,B=False,f=2.5,i=2"], steam.Commits);
            Assert.Equal(result.Applied, committed);
        }

        [Fact]
        public void Write_AchievementAlreadyInTheRequestedState_IsReportedButNotWritten()
        {
            var steam = new FakeSteam().Has("A", true);

            var result = steam.CreateWriter().Write([Unlock("A")], []);

            Assert.True(result.Succeeded);
            Assert.Equal([Unlock("A")], result.Applied);
            Assert.Equal(1, result.AlreadyInState);
            Assert.Equal(0, steam.StoreCalls);
            Assert.Empty(steam.Pending);
        }

        [Fact]
        public void Write_RefusedAchievement_AbandonsTheBatchAndLeavesNothingPending()
        {
            var steam = new FakeSteam().Has("A", false).Has("B", false).Has("C", false);
            steam.Refuses = (id, _) => id == "B";
            var writer = steam.CreateWriter();
            writer.AchievementsCommitted += _ => Assert.Fail("nothing was committed");

            var result = writer.Write([Unlock("A"), Unlock("B"), Unlock("C")], []);

            Assert.False(result.Succeeded);
            Assert.Contains("'B'", result.Failure);
            Assert.Empty(result.Applied);
            Assert.Equal(0, steam.StoreCalls);
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_UnreadableAchievement_IsRefusedBecauseItCouldNotBeUndone()
        {
            var steam = new FakeSteam().Has("A", false);

            var result = steam.CreateWriter().Write([Unlock("A"), Unlock("UNKNOWN")], []);

            Assert.False(result.Succeeded);
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_SkipRejected_StoresTheRestAndNamesTheRefusedOnes()
        {
            var steam = new FakeSteam().Has("A", false).Has("B", false).Has("C", false);
            steam.Refuses = (id, _) => id == "B";

            var result = steam.CreateWriter().Write([Unlock("A"), Unlock("B"), Unlock("C")], [], skipRejected: true);

            Assert.True(result.Succeeded);
            Assert.Equal([Unlock("A"), Unlock("C")], result.Applied);
            Assert.Equal(["B"], result.Rejected);
            Assert.Equal(["A=True,C=True"], steam.Commits);
        }

        [Fact]
        public void Write_StillWanted_IsAskedRightBeforeEachWrite()
        {
            var steam = new FakeSteam().Has("A", false).Has("B", false);
            bool cancelled = false;
            steam.OnWrite = _ => cancelled = true;

            var result = steam.CreateWriter().Write([Unlock("A"), Unlock("B")], [], stillWanted: _ => !cancelled);

            Assert.Equal([Unlock("A")], result.Applied);
            Assert.Equal(["A=True"], steam.Commits);
        }

        [Fact]
        public void Write_FailedCommit_TakesAchievementsAndStatisticsBack()
        {
            var steam = new FakeSteam { StoreFails = true }.Has("A", false).Has("B", true).Has("i", 1).Has("f", 1.5f);
            var writer = steam.CreateWriter();
            writer.AchievementsCommitted += _ => Assert.Fail("nothing was committed");

            var result = writer.Write([Unlock("A"), Lock("B")], [IntStat("i", 1, 2), FloatStat("f", 1.5f, 2.5f)]);

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.StatisticsWritten);
            steam.StoreFails = false;
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_RefusedStatistic_TakesEarlierChangesBack()
        {
            var steam = new FakeSteam().Has("A", false).Has("i", 1).Has("j", 1);
            steam.Refuses = (id, _) => id == "j";

            var result = steam.CreateWriter().Write([Unlock("A")], [IntStat("i", 1, 2), IntStat("j", 1, 2)]);

            Assert.False(result.Succeeded);
            Assert.Contains("(j)", result.Failure);
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_StatisticThatBreaksItsRules_IsNotWritten()
        {
            var steam = new FakeSteam().Has("A", false).Has("i", 5);
            var stat = IntStat("i", 5, 4);
            stat.IsIncrementOnly = true;

            var result = steam.CreateWriter().Write([Unlock("A")], [stat]);

            Assert.Contains("increment-only", result.Failure);
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_StatisticChangedSinceItWasLoaded_IsNotOverwritten()
        {
            var steam = new FakeSteam().Has("i", 7).Has("f", 7f);

            Assert.Contains("has changed", steam.CreateWriter().Write([], [IntStat("i", 1, 2)]).Failure);
            Assert.Contains("has changed", steam.CreateWriter().Write([], [FloatStat("f", 1f, 2f)]).Failure);
            Assert.Equal(0, steam.StoreCalls);
        }

        [Fact]
        public void Write_AfterAnUndoThatSteamRefused_WritesNothingUntilItIsUndone()
        {
            var steam = new FakeSteam { StoreFails = true }.Has("A", false).Has("B", false);
            steam.Refuses = (id, value) => id == "A" && value.Equals(false);
            var writer = steam.CreateWriter();
            Assert.False(writer.Write([Unlock("A")], []).Succeeded);
            steam.StoreFails = false;

            // A's abandoned unlock is still pending, so any commit would include it.
            var blocked = writer.Write([Unlock("B")], []);
            Assert.False(blocked.Succeeded);
            Assert.Contains("(A)", blocked.Failure);
            Assert.Empty(steam.Commits);

            steam.Refuses = (_, _) => false;
            Assert.True(writer.Write([Unlock("B")], []).Succeeded);
            Assert.Equal(["B=True"], steam.Commits);
        }

        [Fact]
        public void Write_AfterAReloadDroppedTheAbandonedValue_DoesNotWriteTheOldOne()
        {
            var steam = new FakeSteam { StoreFails = true }.Has("A", false).Has("i", 100).Has("f", 1f);
            steam.Refuses = (id, value) => (id == "i" && value.Equals(100)) || (id == "f" && value.Equals(1f));
            var writer = steam.CreateWriter();
            Assert.False(writer.Write([], [IntStat("i", 100, 500), FloatStat("f", 1f, 5f)]).Succeeded);

            // The user plays on, and the stats are loaded again.
            steam.Reload();
            steam.Has("i", 120).Has("f", 2f);
            steam.Refuses = (_, _) => false;
            steam.StoreFails = false;

            Assert.True(writer.Write([Unlock("A")], []).Succeeded);
            Assert.Equal(["A=True"], steam.Commits);
            Assert.Equal(120, steam.Committed("i"));
            Assert.Equal(2f, steam.Committed("f"));
        }

        [Theory]
        [InlineData(true, "B=True")] // The game has really unlocked A since: it must stay unlocked.
        [InlineData(false, "B=True")] // A is still the abandoned change: it is taken back.
        public void Write_AbandonedUnlock_IsTakenBackOnlyWhileItIsStillOurs(bool gameUnlockedIt, string expected)
        {
            var steam = new FakeSteam { StoreFails = true }.Has("A", false).Has("B", false);
            steam.Refuses = (id, value) => id == "A" && value.Equals(false);
            var writer = steam.CreateWriter();
            Assert.False(writer.Write([Unlock("A")], []).Succeeded);

            if (gameUnlockedIt)
            {
                steam.Reload();
                steam.Has("A", true);
            }
            steam.Refuses = (_, _) => false;
            steam.StoreFails = false;

            Assert.True(writer.Write([Unlock("B")], []).Succeeded);
            Assert.Equal([expected], steam.Commits);
            Assert.Equal(gameUnlockedIt, steam.Committed("A"));
        }

        [Fact]
        public void Write_ExceptionHalfway_IsAFailureThatLeavesNothingPending()
        {
            var steam = new FakeSteam().Has("A", false).Has("B", false);
            steam.OnWrite = id => { if (id == "B") throw new InvalidOperationException("pipe broken"); };

            var result = steam.CreateWriter().Write([Unlock("A"), Unlock("B")], []);

            Assert.Contains("pipe broken", result.Failure);
            AssertNextStoreCommitsNothing(steam);
        }

        [Fact]
        public void Write_Simulated_SucceedsWithoutTouchingSteam()
        {
            var steam = new FakeSteam().Has("A", false).Has("i", 1);
            var writer = new StatsBatchWriter(new GameStatsService(steam, 400, simulateWrites: true));

            var result = writer.Write([Unlock("A")], [IntStat("i", 1, 2)]);

            Assert.True(result.Succeeded);
            Assert.Equal([Unlock("A")], result.Applied);
            Assert.Equal(0, steam.StoreCalls);
            Assert.Empty(steam.Pending);
        }

        [Fact]
        public void GameStatsService_ByDefault_SimulatesWritesInDebugBuildsOnly()
        {
            var steam = new FakeSteam().Has("A", false);

            Assert.True(new StatsBatchWriter(new GameStatsService(steam, 400)).Write([Unlock("A")], []).Succeeded);

            Assert.Equal(AppLogger.IsDebugMode ? 0 : 1, steam.StoreCalls);
        }

        /// <summary>The next StoreStats from anywhere commits whatever a failed batch left behind.</summary>
        private static void AssertNextStoreCommitsNothing(FakeSteam steam)
        {
            Assert.True(steam.StoreStats());
            Assert.Equal([""], steam.Commits);
        }
    }
}
