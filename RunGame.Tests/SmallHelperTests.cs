using System.IO;
using RunGame.Services;
using Xunit;
using static RunGame.Tests.Rows;

namespace RunGame.Tests
{
    public class AppIdArgumentTests
    {
        [Theory]
        [InlineData("1", 1L)]
        [InlineData("1295480", 1295480L)]
        [InlineData("4294967295", 4294967295L)]
        public void ValidId_IsAccepted(string argument, long expected)
        {
            Assert.True(AppIdArgument.TryParse(argument, out long id));
            Assert.Equal(expected, id);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("0")]
        [InlineData("-5")]
        [InlineData("+5")]
        [InlineData(" 480")]
        [InlineData("1,000")]
        [InlineData("0x1E0")]
        [InlineData("abc")]
        [InlineData("4294967776")] // 480 after a cast to uint
        public void AnythingElse_IsRefused(string? argument)
        {
            Assert.False(AppIdArgument.TryParse(argument, out long id));
            Assert.Equal(0, id);
        }
    }

    public class StatusTextTests
    {
        [Theory]
        [InlineData(3, "No connection")]
        [InlineData(8, "Invalid parameter")]
        [InlineData(21, "Not logged on")]
        [InlineData(5, "Steam error 5")]
        [InlineData(9, "Steam error 9")]
        public void DescribeSteamResult_UsesSteamsMeaning(int result, string expected) =>
            Assert.Contains(expected, StatusText.DescribeSteamResult(result));

        [Fact]
        public void DescribeStoreRejection_SaysThatNothingWasKept()
        {
            Assert.Contains("REJECTED", StatusText.DescribeStoreRejection(8));
            Assert.Contains("put back", StatusText.DescribeStoreRejection(8));
            Assert.Contains("Timed out", StatusText.DescribeStoreRejection(16));
        }

        [Fact]
        public void DescribeStagedChanges_CountsTimersApart()
        {
            var timed = Achievement("T");
            var rows = new[]
            {
                timed, Achievement("A", desired: true), Achievement("B", achieved: true, desired: false),
                Achievement("P", desired: true, permission: 1)
            };

            string text = StatusText.DescribeStagedChanges("Unticked 3", rows, a => a == timed);

            Assert.Contains("1 to unlock, 1 to lock", text);
            Assert.Contains("1 scheduled timer(s) remain active", text);
            Assert.Equal("Reset. No pending changes.", StatusText.DescribeStagedChanges("Reset", [timed], _ => false));
        }
    }

    public class AchievementIconCacheKeyTests
    {
        [Fact]
        public void OrdinaryId_KeepsItsFileName()
        {
            Assert.Equal("ACH_WIN.1 성공_achieved", AchievementIconService.GetCacheKey("ACH_WIN.1 성공", true));
            Assert.Equal("ACH_WIN_locked", AchievementIconService.GetCacheKey("ACH_WIN", false));
        }

        [Theory]
        [InlineData("WHO_DID_IT?")]
        [InlineData("ACT1/BOSS")]
        [InlineData("Economy:Rich")]
        [InlineData(@"..\..\evil")]
        public void IdWithForbiddenCharacters_GetsAUsableStableName(string id)
        {
            string key = AchievementIconService.GetCacheKey(id, false);

            Assert.Equal(-1, key.IndexOfAny(Path.GetInvalidFileNameChars()));
            Assert.Equal(key, AchievementIconService.GetCacheKey(id, false));
            Assert.NotEqual(key, AchievementIconService.GetCacheKey(id, true));
        }

        [Fact]
        public void IdsThatDifferOnlyInForbiddenCharacters_StayApart()
        {
            string key = AchievementIconService.GetCacheKey("A?B", false);

            Assert.NotEqual(key, AchievementIconService.GetCacheKey("A*B", false));
            Assert.NotEqual(key, AchievementIconService.GetCacheKey("A_B", false));
            // Fixed value: a hash that changes between runs would download every icon again.
            Assert.Equal("A_B_" + ExpectedHash + "_locked", key);
        }

        private const string ExpectedHash = "FF6DAC4E";
    }

    public class MouseMoverServiceTests
    {
        [Fact]
        public void InputSize_MatchesTheNative64BitLayout() => Assert.Equal(40, MouseMoverService.InputSize);
    }
}
