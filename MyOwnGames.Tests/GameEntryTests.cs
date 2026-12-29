using System;
using System.Collections.Generic;
using System.IO;
using CommonUtilities;
using Xunit;

namespace MyOwnGames.Tests
{
    public class GameEntryTests
    {
        private static GameEntry Entry(string language) => new()
        {
            AppId = 440,
            NameEn = "Team Fortress 2",
            LocalizedNames = { ["tchinese"] = "絕地要塞 2" },
            CurrentLanguage = language,
            IconUri = ImageLoadingHelper.GetNoIconPath()
        };

        private static string CoverPath(string language) => Path.Combine(Path.GetTempPath(), "ImageCache", language, "440.jpg");

        private static Func<int, string, string?> Cached(params string[] languages) =>
            (_, language) => Array.IndexOf(languages, language) >= 0 ? CoverPath(language) : null;

        [Theory]
        [InlineData(null, true)]
        [InlineData("  ", true)]
        [InlineData("fortress", true)]
        [InlineData("要塞", true)]
        [InlineData("44", true)]
        [InlineData("portal", false)]
        public void MatchesKeyword_LooksAtNamesAndAppId(string? keyword, bool expected)
        {
            Assert.Equal(expected, Entry("tchinese").MatchesKeyword(keyword));
        }

        [Fact]
        public void CachedCover_InTheLanguage_NeedsNothingMore()
        {
            var entry = Entry("tchinese");

            Assert.Equal(CoverNeed.None, entry.ShowCachedCover(Cached("english", "tchinese")));
            Assert.Contains("/tchinese/", entry.IconUri);
        }

        [Fact]
        public void EnglishCover_IsStillUpgradedWhenLoadingStartsAgain()
        {
            var entry = Entry("tchinese");

            Assert.Equal(CoverNeed.Upgrade, entry.ShowCachedCover(Cached("english")));
            Assert.Contains("/english/", entry.IconUri);

            // Loading was cancelled before it got to this game, and a new pass begins
            Assert.Equal(CoverNeed.Upgrade, entry.ShowCachedCover(Cached("english")));
            Assert.Equal(CoverNeed.None, entry.ShowCachedCover(Cached("english", "tchinese")));
            Assert.Contains("/tchinese/", entry.IconUri);
        }

        [Fact]
        public void NoCachedCover_IsMissing_AndThePlaceholderDoesNotCountAsOne()
        {
            var entry = Entry("tchinese");

            Assert.False(entry.TrySetCover(ImageLoadingHelper.GetNoIconPath(), "tchinese"));
            Assert.False(entry.TrySetCover(null, "tchinese"));
            Assert.False(entry.IsCoverFromLanguage("tchinese"));
            Assert.Equal(CoverNeed.Missing, entry.ShowCachedCover(Cached()));
        }

        [Fact]
        public void LateCovers_DoNotReplaceABetterOne()
        {
            var entry = Entry("tchinese");

            Assert.True(entry.TrySetCover(CoverPath("tchinese"), "tchinese"));
            Assert.False(entry.TrySetCover(CoverPath("english"), "english"));
            Assert.False(entry.TrySetCover(CoverPath("japanese"), "japanese"));

            Assert.Contains("/tchinese/", entry.IconUri);
        }

        [Fact]
        public void EnglishName_ArrivingLater_UpdatesTheTile()
        {
            var entry = Entry("japanese");
            var changed = new List<string?>();
            entry.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            entry.NameEn = "TF2";

            Assert.Contains(nameof(GameEntry.DisplayName), changed);
            Assert.Equal("TF2", entry.DisplayName);
        }
    }
}
