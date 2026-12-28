using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommonUtilities;
using Xunit;

public class CleanSlateLanguageSwitcherTests
{
    private sealed class Item : IImageLoadableItem
    {
        public int AppId { get; init; }
        public string IconUri { get; set; } = "old-language.jpg";
        public bool Cleared { get; private set; }

        public Task LoadCoverAsync(SharedImageService imageService, string? languageOverride = null, bool forceReload = false) => Task.CompletedTask;
        public void ClearLoadingState() => Cleared = true;
        public bool IsCoverFromLanguage(string language) => false;
    }

    [Fact]
    public void ItemsHiddenByAFilter_AreResetToo()
    {
        var all = Enumerable.Range(1, 3).Select(id => new Item { AppId = id }).ToList();
        var visible = all.Take(1).ToList();
        object? boundItems = null;
        Exception? failure = null;

        // Avalonia ties the dispatcher to one thread, so give it one of its own and pump it there
        var uiThread = new Thread(() =>
        {
            try
            {
                var control = new ItemsControl { ItemsSource = visible };
                var switching = CleanSlateLanguageSwitcher.SwitchLanguageAsync(control, visible, "japanese", all);
                while (!switching.IsCompleted)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(1);
                }
                switching.GetAwaiter().GetResult();
                boundItems = control.ItemsSource;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }) { IsBackground = true };
        uiThread.Start();
        Assert.True(uiThread.Join(TimeSpan.FromSeconds(30)));

        Assert.Null(failure);
        Assert.All(all, item => Assert.True(ImageLoadingHelper.IsNoIcon(item.IconUri) && item.Cleared));
        Assert.Same(visible, boundItems);
    }
}
