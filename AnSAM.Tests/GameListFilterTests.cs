using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using AnSAM.Services;
using Xunit;

public class GameListFilterTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData("傳送", true)]
    [InlineData("PORTAL", true)]
    [InlineData("40", true)]
    [InlineData("half", false)]
    public void Matches_LooksAtBothTitlesAndTheAppId(string keyword, bool expected) =>
        Assert.Equal(expected, GameListFilter.Matches("傳送門", "Portal", 400, keyword));

    [Fact]
    public void Matches_CopesWithMissingTitles()
    {
        Assert.False(GameListFilter.Matches(null, null, 400, "portal"));
        Assert.True(GameListFilter.Matches(null, null, 400, "400"));
    }

    [Theory]
    [InlineData("abcde", "bd")]
    [InlineData("bd", "abcde")]
    [InlineData("abc", "")]
    [InlineData("", "abc")]
    [InlineData("abc", "abc")]
    [InlineData("abc", "cab")]
    public void Sync_EndsWithExactlyTheWantedItemsInOrder(string before, string after)
    {
        var items = "abcde".ToDictionary(c => c, c => c.ToString());
        var visible = new List<string>(before.Select(c => items[c]));

        GameListFilter.Sync(visible, after.Select(c => items[c]));

        Assert.Equal(after, string.Concat(visible));
    }

    [Fact]
    public void Sync_LeavesAnUnchangedListAlone()
    {
        var visible = new ObservableCollection<string> { "a", "b" };
        int changes = 0;
        visible.CollectionChanged += (_, _) => changes++;

        GameListFilter.Sync(visible, visible.ToArray());

        Assert.Equal(0, changes);
    }
}
