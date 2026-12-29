using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace CommonUtilities
{
    /// <summary>
    /// Provides CLEAN SLATE language switching logic for ItemsControl-based game lists.
    /// This approach prevents container recycling issues by completely resetting the UI.
    /// </summary>
    public static class CleanSlateLanguageSwitcher
    {
        /// <summary>
        /// Performs a CLEAN SLATE language switch for an ItemsControl containing IImageLoadableItem items.
        /// </summary>
        /// <typeparam name="T">The type of items in the collection (must implement IImageLoadableItem).</typeparam>
        /// <param name="itemsControl">The ItemsControl to reset.</param>
        /// <param name="items">The collection of items.</param>
        /// <param name="newLanguage">The new language to switch to.</param>
        /// <param name="allItems">
        /// All items including those a filter currently hides, when <paramref name="items"/> is a filtered view.
        /// They are reset too; otherwise hidden items would reappear with the previous language's cover.
        /// </param>
        /// <returns>A task representing the asynchronous operation.</returns>
        public static async Task SwitchLanguageAsync<T>(
            ItemsControl itemsControl,
            IEnumerable<T> items,
            string newLanguage,
            IEnumerable<T>? allItems = null) where T : IImageLoadableItem
        {
            try
            {
                AppLogger.LogDebug($"Starting CLEAN SLATE language switch to {newLanguage}");

                if (itemsControl == null)
                {
                    AppLogger.LogDebug("ERROR: itemsControl is null");
                    throw new ArgumentNullException(nameof(itemsControl));
                }

                AppLogger.LogDebug("Parameters validated, finding ScrollViewer...");

                // STEP 1: Scroll to top (prevents crash when unbinding at bottom of list)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // Both apps put the ItemsControl inside the ScrollViewer, not the other way round
                    var scrollViewer = itemsControl.FindAncestorOfType<ScrollViewer>()
                        ?? itemsControl.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

                    if (scrollViewer != null)
                    {
                        scrollViewer.Offset = new Avalonia.Vector(0, 0);
                        AppLogger.LogDebug("Scrolled to top");
                    }
                });
                await Task.Delay(100);

                // STEP 2: Unbind ItemsControl from collection (prevents crashes during reset)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    itemsControl.ItemsSource = null;
                    AppLogger.LogDebug("Unbound ItemsControl ItemsSource");
                });
                await Task.Delay(100);

                // STEP 3: Reset all items to clean state
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // Snapshot: resetting an item notifies the UI, which may change the collection
                    var itemsToReset = (allItems ?? items).ToList();
                    foreach (var item in itemsToReset)
                    {
                        item.IconUri = ImageLoadingHelper.GetNoIconPath();
                        item.ClearLoadingState();
                    }
                    AppLogger.LogDebug($"Reset {itemsToReset.Count} items to no_icon");
                });
                await Task.Delay(100);

                // STEP 4: Rebind ItemsControl (forces container recreation)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    itemsControl.ItemsSource = items;
                    AppLogger.LogDebug("Rebound ItemsControl ItemsSource - containers will recreate");
                });

                AppLogger.LogDebug($"CLEAN SLATE language switch complete.");
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error during CLEAN SLATE language switch: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                if (ex.InnerException != null)
                {
                    AppLogger.LogDebug($"Inner exception: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
                }
                throw;
            }
        }
    }
}
