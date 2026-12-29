using RunGame.Models;
using RunGame.Services;
using Xunit;

namespace RunGame.Tests
{
    public class AchievementFilterTests
    {
        private static AchievementInfo Row(bool achieved = false) => new()
        {
            Id = "ACH_WIN_01",
            Name = "首勝",
            Description = "贏得一場比賽",
            EnglishName = "First Victory",
            EnglishDescription = "Win a match",
            IsAchieved = achieved,
        };

        [Theory]
        [InlineData("", true)]
        [InlineData("首勝", true)]
        [InlineData("一場", true)]
        [InlineData("first vic", true)]
        [InlineData("A MATCH", true)]
        [InlineData("ach_win", true)]
        [InlineData("defeat", false)]
        public void Search_LooksAtBothLanguagesAndTheId(string text, bool expected) =>
            Assert.Equal(expected, AchievementFilter.Matches(Row(), text, lockedOnly: false, unlockedOnly: false));

        [Theory]
        [InlineData(false, false, true, true)]
        [InlineData(true, false, true, false)]
        [InlineData(false, true, false, true)]
        [InlineData(true, true, true, true)]
        public void Toggles_SelectByWhatSteamHolds(bool lockedOnly, bool unlockedOnly, bool showsLocked, bool showsUnlocked)
        {
            var stagedForUnlock = Row();
            stagedForUnlock.DesiredAchieved = true;

            Assert.Equal(showsLocked, AchievementFilter.Matches(stagedForUnlock, "", lockedOnly, unlockedOnly));
            Assert.Equal(showsUnlocked, AchievementFilter.Matches(Row(achieved: true), "", lockedOnly, unlockedOnly));
        }

        [Fact]
        public void SearchAndToggles_MustBothMatch()
        {
            Assert.True(AchievementFilter.Matches(Row(), "first", lockedOnly: true, unlockedOnly: false));
            Assert.False(AchievementFilter.Matches(Row(), "first", lockedOnly: false, unlockedOnly: true));
            Assert.False(AchievementFilter.Matches(Row(), "defeat", lockedOnly: true, unlockedOnly: false));
        }
    }
}
