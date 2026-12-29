using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;

namespace MyOwnGames.Services
{
    /// <summary>
    /// Outcome of a completed scan.
    /// </summary>
    /// <param name="Total">Number of games Steam returned.</param>
    /// <param name="AlreadyNamed">Saved games that were skipped because they already have a name in the language.</param>
    public sealed record GameScanResult(int Total, IReadOnlyList<MultiLanguageGameData> AlreadyNamed);

    /// <summary>
    /// Fetches an account's games with their names in one language and saves them as it goes.
    /// </summary>
    /// <remarks>
    /// Localized names cost several seconds each, so what has been fetched is saved in small batches
    /// and also when the scan is cancelled or fails. A list saved for another account is set aside
    /// only once Steam has returned a game for the new one, so a mistyped SteamID changes nothing.
    ///
    /// The callbacks run on the scan's own thread.
    /// </remarks>
    public sealed class GameListScanner
    {
        // English names all come with one request; the others trickle in at 5 to 8 seconds each.
        private const int EnglishBatchSize = 100;
        private const int LocalizedBatchSize = 10;

        private readonly GameDataService _dataService;
        private readonly SteamApiService _steamService;

        public GameListScanner(GameDataService dataService, SteamApiService steamService)
        {
            _dataService = dataService;
            _steamService = steamService;
        }

        /// <summary>Called for each game to show, before it is saved.</summary>
        public Func<SteamGame, Task>? GameRetrieved { get; init; }

        /// <summary>Called with the backup's path after another account's list was set aside.</summary>
        public Func<string, Task>? OtherAccountArchived { get; init; }

        /// <summary>Called with a status text for the user.</summary>
        public Action<string>? StatusChanged { get; init; }

        public IProgress<double>? Progress { get; init; }

        /// <summary>
        /// Runs the scan.
        /// </summary>
        /// <exception cref="OperationCanceledException">The scan was cancelled. What it had fetched is saved.</exception>
        public async Task<GameScanResult> RunAsync(string steamId64, string apiKey, string language, CancellationToken cancellationToken)
        {
            var (savedGames, archivePending) = await _dataService.LoadForScanAsync(steamId64).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var missingEnglishNames = savedGames.Where(g => string.IsNullOrEmpty(g.NameEn)).Select(g => g.AppId).ToHashSet();

            if (language != "english" && (savedGames.Count == 0 || missingEnglishNames.Count > 0))
            {
                AppLogger.LogDebug($"Fetching English names first: {savedGames.Count} saved games, {missingEnglishNames.Count} without one");
                StatusChanged?.Invoke("First updating English game names (required for localization)...");

                var saveAll = savedGames.Count == 0;
                var englishTotal = await FetchAsync("english", EnglishBatchSize,
                    onGame: null,
                    shouldSave: game => saveAll || missingEnglishNames.Contains(game.AppId),
                    knownNames: null).ConfigureAwait(false);

                if (englishTotal == 0)
                    return new GameScanResult(0, Array.Empty<MultiLanguageGameData>());

                (savedGames, _) = await _dataService.LoadForScanAsync(steamId64).ConfigureAwait(false);
            }

            StatusChanged?.Invoke(language == "english"
                ? "Scanning all games..."
                : $"Scanning all games for {language} language data (this will be slower to avoid Steam API rate limits)...");

            var alreadyNamed = new List<MultiLanguageGameData>();
            var knownNames = new Dictionary<int, string>();
            foreach (var game in savedGames)
            {
                if (game.LocalizedNames.TryGetValue(language, out var name) && !string.IsNullOrEmpty(name))
                {
                    alreadyNamed.Add(game);
                    knownNames[game.AppId] = name;
                }
            }

            // An unresolved localized name is only good enough to display. Persisting the
            // English fallback as Name_{language} would make this game look done on the
            // next run, so it would be skipped and never retried.
            var total = await FetchAsync(language, language == "english" ? EnglishBatchSize : LocalizedBatchSize,
                onGame: GameRetrieved,
                shouldSave: game => game.LocalizedNameResolved,
                knownNames: knownNames).ConfigureAwait(false);

            return new GameScanResult(total, alreadyNamed);

            async Task<int> FetchAsync(string fetchLanguage, int batchSize, Func<SteamGame, Task>? onGame,
                Func<SteamGame, bool> shouldSave, Dictionary<int, string>? knownNames)
            {
                var unsaved = new List<SteamGame>();
                int count;

                try
                {
                    count = await _steamService.GetOwnedGamesAsync(steamId64, fetchLanguage, async game =>
                    {
                        if (archivePending)
                        {
                            var backupPath = await _dataService.ArchiveOtherAccountAsync(steamId64).ConfigureAwait(false);
                            archivePending = false;
                            if (backupPath != null && OtherAccountArchived != null)
                            {
                                await OtherAccountArchived(backupPath).ConfigureAwait(false);
                            }
                        }

                        // Before anything that can be cancelled, so the name just fetched is not lost
                        if (shouldSave(game))
                        {
                            unsaved.Add(game);
                        }

                        if (onGame != null)
                        {
                            await onGame(game).ConfigureAwait(false);
                        }

                        if (unsaved.Count >= batchSize)
                        {
                            await SaveAsync().ConfigureAwait(false);
                        }
                    }, Progress, knownNames?.Keys.ToHashSet(), knownNames, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        await SaveAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // The caller needs to hear why the scan ended, not about this.
                        AppLogger.LogError($"Could not save {unsaved.Count} fetched games", ex);
                    }
                    throw;
                }

                await SaveAsync().ConfigureAwait(false);
                return count;

                async Task SaveAsync()
                {
                    await _dataService.AppendGamesAsync(unsaved, steamId64, apiKey, fetchLanguage).ConfigureAwait(false);
                    unsaved.Clear();
                }
            }
        }
    }
}
