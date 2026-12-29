using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RunGame.Services;
using Xunit;

namespace RunGame.Tests
{
    public class AchievementTimerServiceTests
    {
        /// <summary>A clock that only moves, and only ticks, when a test says so.</summary>
        private sealed class ManualClock : TimeProvider
        {
            private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            private Timer? _timer;

            public override DateTimeOffset GetUtcNow() => _now;

            public DateTime In(double seconds) => _now.UtcDateTime.AddSeconds(seconds);

            public void Tick() => _timer!.Fire();

            public void Advance(double seconds)
            {
                _now += TimeSpan.FromSeconds(seconds);
                Tick();
            }

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
                _timer = new Timer(callback, state);

            private sealed class Timer(TimerCallback callback, object? state) : ITimer
            {
                // Fires after Dispose as well: a real callback can already be on its way by then.
                public void Fire() => callback(state);
                public bool Change(TimeSpan dueTime, TimeSpan period) => true;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        private readonly ManualClock _clock = new();
        private readonly FakeSteam _steam = new();
        private readonly StatsBatchWriter _writer;
        private readonly AchievementTimerService _service;
        private readonly List<string> _unlocked = new();
        private readonly List<string> _status = new();
        private readonly List<(string Id, string Reason)> _removed = new();

        public AchievementTimerServiceTests()
        {
            _writer = _steam.CreateWriter();
            _service = new AchievementTimerService(_writer, _clock) { SchedulingEnabled = true };
            _service.AchievementUnlocked += _unlocked.Add;
            _service.StatusUpdated += _status.Add;
            _service.ScheduleRemoved += (id, reason) => _removed.Add((id, reason));
        }

        private static AchievementState Ordinary(string id, bool achieved = false) => new(id, achieved, false, false);
        private static AchievementState Protected(string id) => new(id, false, true, false);
        private static AchievementState Completionist(string id) => new(id, false, false, true);

        /// <summary>Puts achievements into Steam and into the service's snapshot.</summary>
        private void Load(params AchievementState[] states)
        {
            foreach (var s in states) _steam.Has(s.Id, s.IsAchieved);
            _service.UpdateAchievementSnapshot(states);
        }

        private void Schedule(string id, double seconds) =>
            Assert.True(_service.ScheduleAchievement(id, _clock.In(seconds)));

        private void AssertNothingScheduled() => Assert.Empty(_service.GetAllScheduledAchievements());

        // ---- Committing ----

        [Fact]
        public void DueUnlock_IsCommittedOnceAndReported()
        {
            Load(Ordinary("A"));
            Schedule("A", 10);

            _clock.Advance(9.9);
            Assert.Equal(0, _steam.StoreCalls);

            _clock.Advance(0.1);
            _clock.Advance(1);

            Assert.Equal(["A=True"], _steam.Commits);
            Assert.Equal(["A"], _unlocked);
            Assert.StartsWith("Stored 1 achievement unlock to Steam", Assert.Single(_status));
            AssertNothingScheduled();
        }

        [Fact]
        public void PastTime_IsRefusedAndKeepsTheExistingSchedule()
        {
            Load(Ordinary("A"));
            Schedule("A", 10);

            Assert.False(_service.ScheduleAchievement("A", _clock.In(0)));

            Assert.Equal(_clock.In(10), _service.GetScheduledTime("A")!.Value.ToUniversalTime());
        }

        [Fact]
        public void LocalAndUnspecifiedTimes_MeanLocalTime()
        {
            var local = _clock.In(10).ToLocalTime();

            Assert.True(_service.ScheduleAchievement("A", local));
            Assert.True(_service.ScheduleAchievement("B", DateTime.SpecifyKind(local, DateTimeKind.Unspecified)));

            Assert.Equal(local, _service.GetScheduledTime("A"));
            Assert.Equal(local, _service.GetScheduledTime("B"));
        }

        [Fact]
        public void DistinctTimes_AreCommittedInOrder_AndTheSameTimeTogether()
        {
            Load(Ordinary("A"), Ordinary("B"), Ordinary("C"));
            Schedule("C", 3);
            Schedule("A", 1);
            Schedule("B", 3);

            _clock.Advance(10);

            Assert.Equal(["A=True", "B=True,C=True"], _steam.Commits);
        }

        [Fact]
        public void AlreadyUnlockedByTheGame_IsSettledWithoutAWrite()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.Has("A", true);

            _clock.Advance(1);

            Assert.Equal(0, _steam.StoreCalls);
            Assert.Equal(["A"], _unlocked);
            Assert.Contains("already unlocked", Assert.Single(_status));
            AssertNothingScheduled();
        }

        [Fact]
        public void SimulatedWrites_ReportTheUnlockWithoutTouchingSteam()
        {
            var writer = new StatsBatchWriter(new GameStatsService(_steam, 400, simulateWrites: true));
            var clock = new ManualClock();
            using var service = new AchievementTimerService(writer, clock) { SchedulingEnabled = true };
            service.AchievementUnlocked += _unlocked.Add;
            _steam.Has("A", false);
            service.ScheduleAchievement("A", clock.In(1));

            clock.Advance(1);

            Assert.Equal(["A"], _unlocked);
            Assert.Equal(0, _steam.StoreCalls);
            Assert.Empty(_steam.Pending);
        }

        [Fact]
        public void NotifyStatsReloaded_ReportsOnlyWhenSomethingIsScheduled()
        {
            _service.NotifyStatsReloaded();
            Assert.Empty(_status);

            Schedule("A", 30);
            Schedule("B", 20);
            _service.NotifyStatsReloaded();
            Assert.Equal("Stats reloaded. 2 timers active, next in 20s", Assert.Single(_status));
        }

        // ---- Failures ----

        [Fact]
        public void FailedCommit_IsNotReportedAsSuccess_AndIsRetriedLater()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.StoreFails = true;

            _clock.Advance(1);

            Assert.Empty(_unlocked);
            Assert.Contains("FAILED, retrying in 5s (attempt 1 of", Assert.Single(_status));
            Assert.NotNull(_service.GetScheduledTime("A"));

            // The timer ticks every 100 ms; Steam must not be asked that often.
            _clock.Advance(4.9);
            Assert.Equal(1, _steam.StoreCalls);

            _steam.StoreFails = false;
            _clock.Advance(0.1);
            Assert.Equal(["A=True"], _steam.Commits);
            Assert.Equal(["A"], _unlocked);
            AssertNothingScheduled();
        }

        [Fact]
        public void FailedCommit_LeavesNothingForTheNextStoreToCommit()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            _steam.StoreFails = true;
            _clock.Advance(1);
            _service.CancelSchedule("A");
            _steam.StoreFails = false;

            _writer.Write([new AchievementChange("B", true)], []);
            _clock.Advance(1000);

            Assert.Equal(["B=True"], _steam.Commits);
            Assert.Equal(false, _steam.Committed("A"));
        }

        [Fact]
        public void PersistentFailure_IsGivenUpAndReported()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.StoreFails = true;

            for (int i = 0; i < AchievementTimerService.MaxAttempts + 5; i++)
                _clock.Advance(3600);

            Assert.Equal(AchievementTimerService.MaxAttempts, _steam.StoreCalls);
            Assert.Empty(_unlocked);
            var (id, reason) = Assert.Single(_removed);
            Assert.Equal("A", id);
            Assert.Contains("still LOCKED", reason);
            AssertNothingScheduled();

            _steam.StoreFails = false;
            _steam.StoreStats();
            Assert.Equal([""], _steam.Commits);
        }

        [Fact]
        public void SeveralGivenUpTogether_AreAllNamedInEachReason()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 1);
            _steam.StoreFails = true;

            for (int i = 0; i < AchievementTimerService.MaxAttempts; i++)
                _clock.Advance(3600);

            // The status line shows only the last one.
            Assert.Equal(2, _removed.Count);
            Assert.All(_removed, r => Assert.Contains("'A', 'B'", r.Item2));
        }

        [Fact]
        public void RetryDelay_GrowsUpToALimit()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.StoreFails = true;
            _clock.Advance(1);

            foreach (int delay in new[] { 5, 10, 20, 40, 80, 160, 300 })
            {
                int before = _steam.StoreCalls;
                _clock.Advance(delay - 0.1);
                Assert.Equal(before, _steam.StoreCalls);
                _clock.Advance(0.1);
                Assert.Equal(before + 1, _steam.StoreCalls);
            }
        }

        [Fact]
        public void FailedCommit_HoldsBackLaterTimes_SoTheOrderIsKept()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 2);
            _steam.StoreFails = true;
            _clock.Advance(1);
            _steam.StoreFails = false;

            _clock.Advance(1);
            Assert.Empty(_steam.Commits);

            _clock.Advance(4);
            Assert.Equal(["A=True", "B=True"], _steam.Commits);
        }

        [Fact]
        public void RefusedAchievement_IsRetriedOnItsOwn()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 1);
            _steam.Refuses = (id, _) => id == "A";

            _clock.Advance(1);

            Assert.Equal(["B=True"], _steam.Commits);
            Assert.Equal(["B"], _unlocked);
            Assert.Null(_service.GetScheduledTime("B"));
            Assert.NotNull(_service.GetScheduledTime("A"));
            Assert.Contains("1 scheduled unlock(s) FAILED", _status[^1]);

            _steam.Refuses = (_, _) => false;
            _clock.Advance(5);
            Assert.Equal(["B=True", "A=True"], _steam.Commits);
        }

        // ---- Pausing, cancelling and rescheduling ----

        [Fact]
        public void Paused_KeepsSchedules_AndCatchesUpInOrder()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("B", 2);
            Schedule("A", 1);
            _service.SchedulingEnabled = false;

            _clock.Advance(10);
            Assert.Equal(0, _steam.StoreCalls);

            _service.SchedulingEnabled = true;
            _clock.Tick();
            Assert.Equal(["A=True", "B=True"], _steam.Commits);
        }

        [Fact]
        public void PausedInTheMiddleOfABacklog_StopsBeforeTheNextTime()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 2);
            _steam.OnStore = () => _service.SchedulingEnabled = false;

            _clock.Advance(10);

            Assert.Equal(["A=True"], _steam.Commits);
            Assert.Equal(["B"], _service.GetAllScheduledAchievements().Keys);
        }

        [Fact]
        public void CancelledInTheMiddleOfABacklog_IsNotUnlocked()
        {
            Load(Ordinary("A"), Ordinary("B"), Ordinary("C"));
            Schedule("A", 1);
            Schedule("B", 2);
            Schedule("C", 3);
            _steam.OnStore = () => _service.CancelSchedule("B");

            _clock.Advance(10);

            Assert.Equal(["A=True", "C=True"], _steam.Commits);
        }

        [Fact]
        public void CancelledWhileItsGroupIsBeingWritten_IsLeftOut()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 1);
            _steam.OnWrite = id => _service.CancelSchedule(id == "A" ? "B" : "A");

            _clock.Advance(1);

            Assert.Single(_steam.Commits);
            Assert.Single(_unlocked);
            AssertNothingScheduled();
        }

        [Fact]
        public void CancelledWhileItsCommitFails_IsNotRetried()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.StoreFails = true;
            _steam.OnStore = () => _service.CancelSchedule("A");

            _clock.Advance(1);
            _steam.StoreFails = false;
            _clock.Advance(3600);

            Assert.Empty(_steam.Commits);
            Assert.Empty(_unlocked);
        }

        [Fact]
        public void RescheduledWhileItsCommitRuns_KeepsTheNewSchedule()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.OnStore = () => Schedule("A", 100);

            _clock.Advance(1);

            Assert.Equal(_clock.In(100), _service.GetScheduledTime("A")!.Value.ToUniversalTime());
        }

        [Fact]
        public void RescheduledWhileItsCommitFails_StartsAfreshAtTheNewTime()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.StoreFails = true;
            _steam.OnStore = () => Schedule("A", 100);
            _clock.Advance(1);
            _steam.StoreFails = false;
            _steam.OnStore = null;

            _clock.Advance(99.9);
            Assert.Empty(_steam.Commits);
            _clock.Advance(0.1);
            Assert.Equal(["A=True"], _steam.Commits);
        }

        [Fact]
        public void Disposed_StopsABacklogAndIgnoresLateTicks()
        {
            Load(Ordinary("A"), Ordinary("B"));
            Schedule("A", 1);
            Schedule("B", 2);
            _steam.OnStore = _service.Dispose;

            _clock.Advance(10);
            _clock.Tick();

            Assert.Equal(["A=True"], _steam.Commits);
        }

        // ---- Completionists ----

        [Fact]
        public void Completionist_IsCommittedAfterTheOthers_EvenWithAnEarlierTime()
        {
            Load(Completionist("ALL"), Ordinary("A"), Ordinary("B", achieved: true), Protected("P"));
            Schedule("ALL", 1);
            Schedule("A", 1);

            _clock.Advance(1);

            Assert.Equal(["A=True", "ALL=True"], _steam.Commits);
            Assert.Empty(_removed);
        }

        [Fact]
        public void Completionist_WithOthersStillLocked_IsDroppedWithAReason()
        {
            Load(Completionist("ALL"), Ordinary("A"));
            Schedule("ALL", 1);

            _clock.Advance(1);

            Assert.Equal(0, _steam.StoreCalls);
            var (id, reason) = Assert.Single(_removed);
            Assert.Equal("ALL", id);
            Assert.Contains("1 achievement(s) still locked", reason);
            AssertNothingScheduled();
        }

        [Fact]
        public void Completionist_WithProtectionOff_IsUnlockedAnyway()
        {
            Load(Completionist("ALL"), Ordinary("A"));
            _service.ProtectionEnabled = false;
            Schedule("ALL", 1);

            _clock.Advance(1);

            Assert.Equal(["ALL=True"], _steam.Commits);
        }

        [Fact]
        public void TwoCompletionistsDueTogether_DoNotBlockEachOther()
        {
            Load(Completionist("ALL1"), Completionist("ALL2"), Ordinary("A", achieved: true));
            Schedule("ALL1", 1);
            Schedule("ALL2", 1);

            _clock.Advance(1);

            Assert.Equal(["ALL1=True,ALL2=True"], _steam.Commits);
        }

        [Fact]
        public void Completionist_IsBlockedByAnotherThatNobodyScheduled()
        {
            // The other one may be an ordinary achievement whose text merely looks like it.
            Load(Completionist("ALL"), Completionist("LOOKALIKE"));
            Schedule("ALL", 1);

            _clock.Advance(1);

            Assert.Empty(_steam.Commits);
            Assert.Equal("ALL", Assert.Single(_removed).Id);
        }

        [Fact]
        public void Completionist_WaitsWhileAnotherAchievementIsRetried()
        {
            Load(Completionist("ALL"), Ordinary("A"));
            Schedule("A", 1);
            Schedule("ALL", 1);
            _steam.Refuses = (id, _) => id == "A";

            _clock.Advance(1);
            Assert.Empty(_steam.Commits);
            Assert.Empty(_removed);

            _steam.Refuses = (_, _) => false;
            _clock.Advance(5);
            Assert.Equal(["A=True", "ALL=True"], _steam.Commits);
        }

        [Fact]
        public void Completionist_IsDroppedOnceTheOtherAchievementIsGivenUp()
        {
            Load(Completionist("ALL"), Ordinary("A"));
            Schedule("A", 1);
            Schedule("ALL", 1);
            _steam.Refuses = (id, _) => id == "A";

            for (int i = 0; i < AchievementTimerService.MaxAttempts; i++)
                _clock.Advance(3600);

            Assert.Equal(["A", "ALL"], _removed.Select(r => r.Id));
            Assert.Empty(_steam.Commits);
        }

        [Fact]
        public void CommitsByStore_CountForTheCompletionist()
        {
            Load(Completionist("ALL"), Ordinary("A"), Ordinary("B", achieved: true));
            Schedule("ALL", 1);
            _writer.Write([new AchievementChange("A", true)], []);
            _clock.Advance(1);
            Assert.Equal(["A=True", "ALL=True"], _steam.Commits);

            Load(Completionist("ALL"));
            Schedule("ALL", 1);
            _writer.Write([new AchievementChange("B", false)], []);
            _clock.Advance(1);
            Assert.Equal("ALL", Assert.Single(_removed).Id);
        }

        [Fact]
        public void SnapshotUpdate_WithAnUnreadableAchievement_KeepsItsLastKnownState()
        {
            Load(Completionist("ALL"), Ordinary("A"));
            _service.UpdateAchievementSnapshot([Completionist("ALL")]);
            Schedule("ALL", 1);

            _clock.Advance(1);

            Assert.Empty(_steam.Commits);
        }

        // ---- Sharing Steam's pending buffer with Store ----

        /// <summary>
        /// Starts a tick on another thread and returns once it has either finished or is blocked.
        /// </summary>
        private Thread TickOnAnotherThread()
        {
            var thread = new Thread(_clock.Tick) { IsBackground = true };
            thread.Start();
            SpinWait.SpinUntil(() => (thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            return thread;
        }

        [Fact]
        public void TickDuringStore_DoesNotCommitAHalfWrittenBatch()
        {
            Load(Ordinary("A"), Ordinary("B"), Ordinary("T"));
            Schedule("T", 1);
            _service.SchedulingEnabled = false;
            _clock.Advance(1);
            _service.SchedulingEnabled = true;
            Thread? tick = null;
            _steam.OnWrite = id => { if (id == "B") tick = TickOnAnotherThread(); };

            _writer.Write([new AchievementChange("A", true), new AchievementChange("B", true)], []);
            tick!.Join();

            Assert.Equal(["A=True,B=True", "T=True"], _steam.Commits);
        }

        [Fact]
        public void StoreThatLocksAnAchievementWhileTheTimerWaits_StopsTheCompletionist()
        {
            Load(Completionist("ALL"), Ordinary("A", achieved: true));
            Schedule("ALL", 1);
            _service.SchedulingEnabled = false;
            _clock.Advance(1);
            _service.SchedulingEnabled = true;

            Thread? tick = null;
            _writer.RunExclusive(() =>
            {
                tick = TickOnAnotherThread();
                _writer.Write([new AchievementChange("A", false)], []);
            });
            tick!.Join();

            Assert.Equal(["A=False"], _steam.Commits);
            Assert.Equal("ALL", Assert.Single(_removed).Id);
        }

        [Fact]
        public void PausedWhileTheTimerWaits_DoesNotUnlock()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _service.SchedulingEnabled = false;
            _clock.Advance(1);
            _service.SchedulingEnabled = true;

            Thread? tick = null;
            _writer.RunExclusive(() =>
            {
                tick = TickOnAnotherThread();
                _service.SchedulingEnabled = false;
            });
            tick!.Join();

            Assert.Empty(_steam.Commits);
            Assert.NotNull(_service.GetScheduledTime("A"));
        }

        [Fact]
        public void OverlappingTicks_DoNotCommitTwice()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            _steam.OnStore = _clock.Tick;

            _clock.Advance(1);

            Assert.Equal(1, _steam.StoreCalls);
        }

        [Fact]
        public void Events_AreRaisedWithNoLockHeld()
        {
            Load(Ordinary("A"));
            Schedule("A", 1);
            bool free = false;
            _service.AchievementUnlocked += _ =>
            {
                // The UI thread takes both locks; a handler that waits for it must not deadlock.
                var other = new Thread(() => _writer.RunExclusive(() => _service.CancelSchedule("A"))) { IsBackground = true };
                other.Start();
                free = other.Join(TimeSpan.FromSeconds(30));
            };

            _clock.Advance(1);

            Assert.True(free);
        }
    }
}
