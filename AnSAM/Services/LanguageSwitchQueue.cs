using System;
using System.Threading;
using System.Threading.Tasks;

namespace AnSAM.Services
{
    /// <summary>
    /// Runs language switches one at a time so that the last selection wins.
    /// </summary>
    public sealed class LanguageSwitchQueue
    {
        private readonly SemaphoreSlim _lock = new(1, 1);

        /// <summary>
        /// Waits for a running switch, then switches to the language selected at that moment.
        /// Does nothing if that language is already applied.
        /// </summary>
        /// <param name="getSelected">Reads the current selection.</param>
        /// <param name="getApplied">Reads the language that is in effect.</param>
        /// <param name="switchTo">Performs the switch.</param>
        /// <remarks>
        /// The comparison must wait for the lock. During a switch the applied language is still the
        /// old one, so selecting the old one again would look like no change and be dropped, leaving
        /// the selector on a different language than the app. Resumes on the caller's context.
        /// </remarks>
        public async Task RunAsync(Func<string?> getSelected, Func<string> getApplied, Func<string, Task> switchTo)
        {
            await _lock.WaitAsync();
            try
            {
                var selected = getSelected();
                if (selected == null || selected == getApplied())
                    return;

                await switchTo(selected);
            }
            finally
            {
                _lock.Release();
            }
        }
    }
}
