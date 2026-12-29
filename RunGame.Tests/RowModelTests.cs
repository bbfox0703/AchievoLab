using System;
using System.Collections.Generic;
using System.Globalization;
using RunGame.Models;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class RowModelTests
    {
        [Fact]
        public void IsAchieved_KeepsAnIconThatAHandlerLoadsSynchronously()
        {
            // Never drawn, so it needs no rendering platform.
            var icon = (Avalonia.Media.Imaging.Bitmap)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(Avalonia.Media.Imaging.Bitmap));
            var row = Rows.Achievement("A");
            row.PropertyChanged += (_, e) =>
            {
                // What happens when the coloured icon is already cached.
                if (e.PropertyName == nameof(AchievementInfo.IsAchieved)) row.IconImage = icon;
            };

            row.IsAchieved = true;

            Assert.Same(icon, row.IconImage);
        }

        private static void WithCulture(string name, Action action)
        {
            var previous = CultureInfo.CurrentCulture;
            // The user's own regional settings must not change the outcome.
            CultureInfo.CurrentCulture = new CultureInfo(name, useUserOverride: false);
            try
            {
                action();
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("12a")]
        [InlineData("1.5")]
        [InlineData("99999999999")]
        public void IntStat_UnreadableInput_IsFlaggedAndReportedToTheBinding(string text)
        {
            var stat = IntStat("i", 100, 100);
            var changed = new List<string?>();
            stat.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            Assert.Throws<FormatException>(() => stat.Value = text);

            Assert.True(stat.HasInvalidInput);
            Assert.Equal(100, stat.IntValue);
            Assert.Contains(nameof(StatInfo.HasInvalidInput), changed);
        }

        [Fact]
        public void IntStat_ReadableInput_ClearsTheFlagEvenWhenTheNumberIsUnchanged()
        {
            var stat = IntStat("i", 100, 100);
            Assert.Throws<FormatException>(() => stat.Value = "x");

            stat.Value = "100";

            Assert.False(stat.HasInvalidInput);
            Assert.False(stat.IsModified);
        }

        [Fact]
        public void FloatStat_ReadsTheUsersDecimalSeparator()
        {
            var stat = FloatStat("f", 0f, 0f);

            WithCulture("de-DE", () => stat.Value = "1,5");
            Assert.Equal(1.5f, stat.FloatValue);

            WithCulture("en-US", () =>
            {
                stat.Value = "2.5";
                Assert.Equal(2.5f, stat.FloatValue);
                // As a thousands separator this would silently become 15.
                Assert.Throws<FormatException>(() => stat.Value = "1,5");
            });
            Assert.True(stat.HasInvalidInput);
            Assert.Equal(2.5f, stat.FloatValue);
        }

        [Theory]
        [InlineData("")]
        [InlineData("NaN")]
        [InlineData("1e99")]
        public void FloatStat_UnreadableInput_IsFlagged(string text)
        {
            var stat = FloatStat("f", 1f, 1f);

            WithCulture("en-US", () => Assert.Throws<FormatException>(() => stat.Value = text));

            Assert.True(stat.HasInvalidInput);
            Assert.Equal(1f, stat.FloatValue);
        }

        [Fact]
        public void AchievementInfo_UnlockTime_NotifiesTheList()
        {
            var row = Achievement("A");
            var changed = new List<string?>();
            row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            row.UnlockTime = new DateTime(2026, 1, 1);
            row.UnlockTime = new DateTime(2026, 1, 1);

            Assert.Equal([nameof(AchievementInfo.UnlockTime)], changed);
        }

        [Theory]
        [InlineData(false, false, false, "Locked")]
        [InlineData(true, true, false, "Unlocked")]
        [InlineData(false, true, true, "Locked → Unlocked")]
        [InlineData(true, false, true, "Unlocked → Locked")]
        public void StagedChange_ShowsBothStates_AndCanBeDiscarded(bool achieved, bool desired, bool modified, string status)
        {
            var row = Rows.Achievement("A", achieved, desired);
            Assert.Equal(modified, row.IsModified);
            Assert.Equal(status, row.StatusText);

            row.ResetStaging();

            Assert.False(row.IsModified);
            Assert.Equal(achieved, row.IsAchieved);
        }

        [Fact]
        public void Ticking_UpdatesTheStatusButLeavesTheIconAlone()
        {
            var row = Rows.Achievement("A");
            var changed = new List<string?>();
            row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            row.DesiredAchieved = true;
            row.DesiredAchieved = true;

            Assert.Equal(new[] { "DesiredAchieved", "IsModified", "StatusText" }, changed);
        }
    }
}
