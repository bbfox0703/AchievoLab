using AnSAM.Services;
using Xunit;

namespace AnSAM.Tests
{
    public class AppIdLaunchTests
    {
        [Theory]
        [InlineData("730", 730)]
        [InlineData(" 730 ", 730)]
        [InlineData("2147483647", int.MaxValue)]
        public void TryParseAppId_Valid(string input, int expected)
        {
            Assert.True(AppIdLaunch.TryParseAppId(input, out var appId));
            Assert.Equal(expected, appId);
        }

        [Theory]
        [InlineData("2147483648")] // would wrap to a negative int
        [InlineData("4000000000")]
        [InlineData("0")]
        [InlineData("-5")]
        [InlineData("+5")]
        [InlineData("7 30")]
        [InlineData("1,000")]
        [InlineData("abc")]
        [InlineData("")]
        [InlineData(null)]
        public void TryParseAppId_Invalid(string? input)
        {
            Assert.False(AppIdLaunch.TryParseAppId(input, out _));
        }

        [Fact]
        public void DescribeResult_ReportsLaunchFailureEvenWhenSaved()
        {
            var text = AppIdLaunch.DescribeResult(730, "Achievement manager not found", AddUserGameResult.Saved, steamInitialized: true);

            Assert.DoesNotContain("Launched", text);
            Assert.Contains("Achievement manager not found", text);
            Assert.Contains("saved to usergames.xml", text);
        }

        [Fact]
        public void DescribeResult_SeparatesNotOwnedFromNotSavedAndNotChecked()
        {
            var notOwned = AppIdLaunch.DescribeResult(730, null, AddUserGameResult.NotOwned, steamInitialized: true);
            var notChecked = AppIdLaunch.DescribeResult(730, null, AddUserGameResult.NotOwned, steamInitialized: false);
            var notSaved = AppIdLaunch.DescribeResult(730, null, AddUserGameResult.OwnedButNotSaved, steamInitialized: true);

            Assert.StartsWith("Launched App ID 730", notOwned);
            Assert.Contains("don't own", notOwned);
            Assert.Contains("not verified", notChecked);
            Assert.DoesNotContain("don't own", notSaved);
            Assert.Contains("could not be saved", notSaved);
        }
    }
}
