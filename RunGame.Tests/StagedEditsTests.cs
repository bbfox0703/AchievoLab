using System;
using RunGame.Models;
using RunGame.Services;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class StagedEditsTests
    {
        [Fact]
        public void Ticks_AreRestoredById()
        {
            var edits = StagedEdits.Capture(
                [Achievement("UP", desired: true), Achievement("DOWN", achieved: true, desired: false), Achievement("SAME")], []);
            var up = Achievement("UP");
            var down = Achievement("DOWN", achieved: true);
            var same = Achievement("SAME");

            edits.ApplyTo([same, down, up], []);

            Assert.True(up.DesiredAchieved);
            Assert.False(down.DesiredAchieved);
            Assert.False(same.IsModified);
        }

        [Fact]
        public void Tick_IsDroppedWhenSteamsStateHasChanged()
        {
            // The timer unlocked it in the meantime. The old untick must not become a lock.
            var unticked = Achievement("A");
            unticked.ScheduledUnlockTime = new DateTime(2026, 1, 1);
            var edits = StagedEdits.Capture([unticked, Achievement("B", achieved: true, desired: false)], []);
            var a = Achievement("A", achieved: true);
            var b = Achievement("B");

            edits.ApplyTo([a, b], []);

            Assert.False(a.IsModified);
            Assert.False(b.IsModified);
        }

        [Fact]
        public void UntickedRowWithATimer_StaysUnticked()
        {
            var row = Achievement("A");
            row.ScheduledUnlockTime = new DateTime(2026, 1, 1);
            var edits = StagedEdits.Capture([row], []);

            // The reload ticks every row that has a timer.
            var fresh = Achievement("A", desired: true);
            edits.ApplyTo([fresh], []);

            Assert.False(fresh.DesiredAchieved);
        }

        [Fact]
        public void ProtectedRows_AreNotStaged()
        {
            var edits = StagedEdits.Capture([Achievement("A", desired: true)], [IntStat("i", 1, 2)]);
            var a = Achievement("A", permission: 1);
            var stat = IntStat("i", 1, 1);
            stat.Permission = 1;

            edits.ApplyTo([a], [stat]);

            Assert.False(a.IsModified);
            Assert.False(stat.IsModified);
        }

        [Fact]
        public void StatisticEdits_AreRestoredUnlessSteamsValueHasChanged()
        {
            var edits = StagedEdits.Capture([],
                [IntStat("i", 1, 2), FloatStat("f", 1f, 2.5f), IntStat("changed", 1, 2), FloatStat("changedF", 1f, 2f)]);
            var i = IntStat("i", 1, 1);
            var f = FloatStat("f", 1f, 1f);
            var changed = IntStat("changed", 7, 7);
            var changedF = FloatStat("changedF", 7f, 7f);

            edits.ApplyTo([], [i, f, changed, changedF]);

            Assert.Equal(2, i.IntValue);
            Assert.Equal(2.5f, f.FloatValue);
            Assert.False(changed.IsModified);
            Assert.False(changedF.IsModified);
        }

        [Fact]
        public void UnreadableStatisticInput_IsNotCarriedOver()
        {
            var stat = IntStat("i", 100, 1);
            Assert.Throws<FormatException>(() => stat.Value = "");
            var fresh = IntStat("i", 100, 100);

            StagedEdits.Capture([], [stat]).ApplyTo([], [fresh]);

            Assert.False(fresh.IsModified);
        }

        [Fact]
        public void CapturedStatistics_DoNotFollowTheOldRow()
        {
            var old = IntStat("i", 1, 2);
            var edits = StagedEdits.Capture([], [old]);
            old.IntValue = 50;
            var fresh = IntStat("i", 1, 1);

            edits.ApplyTo([], [fresh]);

            Assert.Equal(2, fresh.IntValue);
        }
    }
}
