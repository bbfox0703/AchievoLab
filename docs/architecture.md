# Architecture

> Open work is tracked only in [TODO.md](../TODO.md), which also records when these documents were last checked against the code.

## Three-Executable Design

The solution uses **process isolation** for stability:

- **AnSAM**: Lightweight game browser that, through `ISteamClient018`, only queries which games are owned (`ISteamApps008`) and their names (`ISteamApps001`). Does not load achievement/stats data.
- **RunGame**: Per-game process spawned via `Process.Start()`. Loads achievement schemas from `UserGameStatsSchema_{gameId}.bin` files and uses `ISteamUserStats013` for editing. If this crashes, it doesn't affect the main AnSAM window.
- **MyOwnGames**: Uses the Steam Web API (HTTP REST), not the Steamworks DLL. It works without AnSAM and shares its game titles with it.

The published folders stay side by side, because AnSAM and MyOwnGames start `..\RunGame\RunGame.exe`.

## Steamworks Integration (steamclient64.dll)

Both AnSAM and RunGame directly load `steamclient64.dll` via P/Invoke:

1. **DLL Resolution**: `NativeLibrary.SetDllImportResolver` finds the DLL through `SteamPathResolver`, which reads `InstallPath` under `HKLM\Software\Valve\Steam` (64- and 32-bit view) and then the per-user `HKCU\Software\Valve\Steam\SteamPath`.

2. **Interface Access Pattern**:
   - Create pipe: `CreateSteamPipe()`
   - Connect user: `ConnectToGlobalUser(pipe)`
   - Get interfaces: `GetISteamApps()`, `GetISteamUserStats()`, etc.
   - Call interface methods through vtable function pointers (`UnmanagedFunctionPointer`, ThisCall), because steamclient64 exposes C++ vtables rather than COM or a flat C API
   - Achievement and statistic ids and all returned text are marshalled as UTF-8, native `bool` as one byte

3. **One user stats version**: RunGame accepts only `ISteamUserStats013`. Versions 012 and 011 have the same methods one vtable slot further on, so binding them with these slots would swap lock and unlock. Without 013, `UnavailableSteamClient` stands in and every call fails cleanly.

4. **Callback Pump**: 100 ms timer calls `Steam_BGetCallback()` to process Steam callbacks (e.g., `UserStatsReceived_t`)

5. **Resource Cleanup**: Must call `ReleaseUser()` and `ReleaseSteamPipe()` in Dispose()

## Data and Caching

Everything is stored under `%LOCALAPPDATA%\AchievoLab\`:

| Path | Written by | Content |
|---|---|---|
| `cache\games.xml` | AnSAM | Global list of games with achievements |
| `cache\usergames.xml` | AnSAM | Owned games AnSAM has found: from `games.xml`, `steam_games.xml`, earlier runs and Launch by App ID |
| `cache\steam_games.xml` | MyOwnGames | Owned games with localized names |
| `cache\games_image_failed_log.xml` | AnSAM, MyOwnGames | Failed cover downloads per app and language |
| `ImageCache\{language}\` | AnSAM, MyOwnGames | Covers |
| `Achievement_IconCache\{appId}\` | RunGame | Achievement icons |
| `settings.json` | all | Theme, window placement, AnSAM's language, RunGame's completionist protection |
| `logs\` | all | One log per app and day, the last 7 files per app are kept |

The XML files are shared between processes and written to a temporary file that then replaces the original. All except `games.xml` are also guarded by a `CrossProcessFileLock` (`<file>.lock`), because they are updated rather than replaced as a whole. `settings.json` is guarded by a named mutex and re-read before each save, so the apps don't revert each other's keys.

**Game list** (`GameListService`): a cached `games.xml` younger than 30 minutes, else a download from `https://gib.me/sam/games.xml` (given up after 30 s without data), else the expired cache, else the built-in `Assets/games.xml`. A reply that is not XML or lists no games counts as a failed download. `GameCacheService` merges the result with `usergames.xml` and `steam_games.xml` and asks Steam which of the games are owned.

**Game metadata**: only the name, from `ISteamApps.GetAppData()`. In memory, rebuilt on launch.

**Images** (`SharedImageService` on top of `GameImageCache`):
- Cached images do not expire. They are validated by magic number, and written to a temporary file before they are moved into place.
- Order: joined request for the same image → disk cache → failure log → Store API lookup and CDN URLs → English image → `Assets/no_icon.png`
- Every distinct URL is tried once: the Store API's hashed URL and the static URLs of the CDNs. A 404 or any other error moves on to the next one.
- One failed request adds one to the failure count, however many URLs it tried. Back-off is 10 minutes after the first failure and doubles up to about 14 days. A failed Store *lookup* is not recorded as a missing image.
- For a game without localized cover art Steam returns the English one, so a language folder can contain English images.

**Throttling**:
- 10 concurrent requests in `SharedImageService`, 4 concurrent downloads in `GameImageCache`, 4 per domain in `DomainRateLimiter` (token bucket)
- A CDN that answers 429 or 403 is left alone for 5–60 minutes (`CdnLoadBalancer`)
- `StoreApiThrottle` spaces Store API calls by 250 ms and pauses them for 5–60 minutes after a 429 or 403
- MyOwnGames uses `RateLimiterService` for the Steam Web API and the Store API's names, configurable in `appsettings.json`. A 429 from either API stops both for 30 minutes.

## CommonUtilities Shared Library

- `SharedImageService`, `GameImageCache`, `ImageFailureTrackingService`, `CdnLoadBalancer`, `DomainRateLimiter`, `StoreApiThrottle` - images, see above
- `ImageLoadingHelper`, `CleanSlateLanguageSwitcher` - cover loading with English fallback, resetting a list for a new language
- `HttpClientProvider` - Shared HttpClient singleton (thread-safe)
- `ApplicationSettingsService`, `WindowPlacementManager`, `ThemeManagementService` - settings, window position, theme
- `ConfigurationFileManager` - recreates a missing or invalid `appsettings.json` (MyOwnGames only)
- `CrossProcessFileLock` - file lock between the three apps
- `SteamPathResolver`, `SteamLanguageResolver`, `InputValidator` - Steam location, language codes, SteamID64 and API key format
- `AppLogger` - logging facade over Serilog, configured in code by `ApplicationInitializationHelper` (no configuration file)

**Design principle**: No cross-cutting state. Each executable gets its own service instances.

## Achievement/Stats Editing Flow (RunGame)

When the user double-clicks a game in AnSAM or MyOwnGames, the app starts `RunGame.exe <appId>`, and RunGame:

1. Creates `SteamGameClient`: Steam is running, a user is logged in (Steam ID != 0), and `ISteamUtils.GetAppId()` matches
2. Loads `%STEAM%/appcache/stats/UserGameStatsSchema_{appId}.bin` (binary VDF, `KeyValue`) in the selected language, falling back to English and then the raw id. A failed reload keeps the previous definitions, so protection data is never lost.
3. Requests the current stats, waits for `UserStatsReceived` and fills the lists

Ticking a checkbox only **stages** a change (`DesiredAchieved` against `IsAchieved`). Changing the language keeps staged edits whose Steam value has not changed (`StagedEdits`). Refresh, and the reload after a Store, discard them; only the ticks of scheduled achievements are restored.

**Store** goes through three steps:

1. `StorePlan` fixes what will be written before the confirmation is shown, so the dialog and the write can't differ. Rows with a timer are left to their timer. Edited statistics are included only while the box on the Statistics tab is ticked. An invalid value refuses the whole Store.
2. `StoreRunner` writes the plan. A completionist achievement ("unlock all achievements", found by `AchievementCompletionDetector`) goes last in a `StoreStats` of its own, and only if everything before it succeeded.
3. `StatsBatchWriter` is the only code that writes. It takes one lock per batch, compares with Steam's live values, calls `StoreStats` once, and takes every pending change back if anything fails. What Steam refuses to take back is remembered, and nothing else is written until it is gone.

When the detector is unsure, it treats an achievement as a completionist: a needless warning is better than an unlock too early.

**Timers** (`AchievementTimerService`):

- One commit per distinct scheduled time, in order. Everything overdue is caught up in the original order after a pause or sleep.
- Completionists wait until every other due achievement is done, and are dropped with a message if others are still locked while protection is on.
- A failed commit is retried after 5 s, doubling up to 300 s, 8 attempts in all (about 10 minutes). Then the schedule is given up with a message.
- Lock order: the `StatsBatchWriter` lock first, then the timer's `_state`, never the reverse. Events are raised with no lock held.

**Debug builds simulate writes**: they log the action and report success without calling Steam. Cascading (unlocking an achievement also raises its statistic and unlocks others that need no more than that) exists in `GameStatsService` but is off, and nothing turns it on.

## Language Support

All three apps offer the 30 languages in `SteamLanguageResolver.SupportedLanguages`, by Steam's own names (`english`, `tchinese`, `japanese`, ...). They apply to game titles, achievement and statistic texts, and covers. The user interface itself is English.

### Language switching in AnSAM

- `LanguageSwitchQueue` runs one switch at a time. The last selection wins, superseded ones are skipped.
- `CleanSlateLanguageSwitcher` puts every game back to the placeholder, including those hidden by a search.
- `LocalizedTitleLoader` reads titles from `steam_games.xml` on the thread pool, so waiting for the file lock doesn't freeze the window.
- Covers then load in three passes (`CoverLoadPlan`):
  1. Show cached covers: the target language, else English
  2. Games without any cached cover: load the target language, falling back to English
  3. Games showing a cached English cover: try to upgrade it to the target language

No game is loaded in both pass 2 and pass 3. A cover that arrives after the language has changed again is dropped. MyOwnGames also remembers the language of each cover (`GameEntry.TrySetCover`), so a late English image never replaces a better one.

## MyOwnGames Scan

`GameListScanner` fetches the owned games, then the localized name of each game that doesn't have one yet, and saves in batches. Names fetched so far are kept when the scan is stopped, rate limited or fails.

Only names Steam really returned are saved. A failed lookup shows the English name but stays unresolved, so the next scan tries it again.

`steam_games.xml` belongs to one account. When another SteamID64 is scanned, the old file is renamed to a backup, but only after Steam has returned games for the new account. The file stores the SteamID64 and a masked API key (first and last 4 characters), never the full key.
