# Development Guide

> Open work is tracked only in [TODO.md](../TODO.md). See [architecture.md](architecture.md) for how the parts fit together.

## Important Implementation Details

### When Working with Steam Integration

- **Don't fall back to another `ISteamUserStats` version**: its vtable slots differ, and lock and unlock would be swapped. See [architecture.md](architecture.md#steamworks-integration-steamclient64dll).
- **Always validate Steam state**: Check Steam process is running, user is logged in, AppID matches
- **Callback pump is critical**: Without the 100ms timer, Steam callbacks never fire
- **Resource cleanup matters**: Improper cleanup can leave Steam in unstable state
- **Write only through `StatsBatchWriter`**: a change left pending after a failed `StoreStats` is committed by the next one, whoever calls it
- **`StoreStats` returning true means the upload started**. A later refusal by Steam's servers arrives as `UserStatsStoreRejected`.

### When Working with Caching

- **No image expiry**: Successfully cached images never expire; adding an expiry multiplies download volume against Steam's CDNs
- **MIME validation required**: Images must be validated before caching (prevents corruption)
- **Failure backoff prevents retry storms**: this is intentional, and a cancelled download must not count as a failure
- **Shared files**: take the `CrossProcessFileLock` and replace the file atomically. A file that is only locked is not a corrupt file; never replace it with defaults.
- **Keep disk access and lock waits off the UI thread**
- **Semaphore disposal safety**: Wrap semaphore.Release() in try-catch to handle disposal during shutdown/language switch

### When Adding Tests

- **Test projects use AnyCPU**: Only main executables target x64
- **Test projects reference only `CommonUtilities`**: link app source files with `<Compile Include>`. Window code can't be linked, so move logic worth testing into its own class, as `GameListFilter` and `StorePlan` do.
- **Mock Steam interfaces**: Use `ISteamClient`, `ISteamUserStats`. `RunGame.Tests/FakeSteam.cs` behaves like Steam's pending buffer and passes `simulateWrites: false`, so the real write path runs in Debug too.
- **No real delays**: pass a `TimeProvider`, as the timer, rate limiter and Store throttle tests do
- **Wait for an event, not for a fixed time**: "cancel after 100 ms" hangs or fails on a busy machine. Wait until the request has arrived, and give every wait an upper limit.
- **Never touch the real `%LOCALAPPDATA%\AchievoLab`**: use a temporary folder

## Output Directory Structure

Build output goes to `output/{Configuration}/x64/net10.0/{ProjectName}/`, side by side so that AnSAM finds RunGame.

- Debug and Release builds are both self-contained `win-x64`
- `publish.ps1` produces the Native AOT binaries in `publish/{ProjectName}/`. It deletes that folder first, so an edited `publish/MyOwnGames/appsettings.json` is reset, and removes the `.pdb` files.

## NuGet Packages

- **Don't pin `runtime.win-x64.Microsoft.DotNet.ILCompiler`**: the SDK chooses the version that matches it. A pinned older one fails the build with NU1605 as soon as the SDK is updated.
- **SkiaSharp and HarfBuzzSharp are newer than Avalonia asks for** (3.119.4 and 8.3.1.3 for Avalonia 12.2.2). After changing any of the three, publish with AOT and check that Chinese, Japanese and Korean text, emoji and images still render.
- **Packages versioned with .NET** (`Microsoft.Extensions.*`, `System.Threading.RateLimiting`) stay on the major version of the target framework
- **`Microsoft.Testing.*` comes with `xunit.v3`**: don't reference it directly
- `global.json` selects Microsoft.Testing.Platform for `dotnet test`; it does not pin an SDK

## Language Resource Filtering

`SatelliteResourceLanguages` limits which culture folders (`ja/`, `zh-Hans/`, ...) NuGet packages copy into build and publish output. Only `RunGame.csproj` sets it (`en-US;en-GB;zh-TW;ja-JP;ko-KR`). It has nothing to do with the languages the apps offer.

If a new package starts adding culture folders to a project's output, set `SatelliteResourceLanguages` in that project's .csproj. Don't clean the output with a script afterwards.

## Common Development Scenarios

### Adding a new Steam interface
Steam interfaces are C++ vtables reached through `steamclient64.dll`, not COM. `AnSAM/Steam/SteamClient.cs` and `RunGame/Steam/SteamGameClient.cs` each fetch the interface pointer with a version string (e.g. `STEAMAPPS_INTERFACE_VERSION008`) and bind vtable slots to `[UnmanagedFunctionPointer(CallingConvention.ThisCall)]` delegates via `Marshal.GetDelegateForFunctionPointer`. Check the slot numbers against the SDK header of exactly that version. Mark `bool` returns as `UnmanagedType.I1` and strings as UTF-8.

### Adding a new image CDN source
Downloads go through `SharedImageService.TryDownloadWithCdnFailover()` (CDN choice in `CdnLoadBalancer`, display names in `CdnStatsFormatter`) into `GameImageCache.GetImagePathAsync()`. Test with `StubImageServer`.

### Modifying achievement/stat logic
1. Parsing, validation and single writes are in `RunGame/Services/GameStatsService.cs`; what Store writes is decided in `StorePlan.cs`, schedules in `AchievementTimerService.cs` and `TimerPlanner.cs`
2. VDF schema variations are complex: also check parsing against real `UserGameStatsSchema_{gameId}.bin` files
3. Wordings of "unlock all achievements" are in `AchievementCompletionDetector.cs`. Add a test for every new one, and one for a similar text that must not match.
4. Debug builds don't write to Steam (intentional safety)

### Updating Steam Web API integration (MyOwnGames)
1. Modify `SteamApiService.cs`; the scan itself is in `Services/GameListScanner.cs`
2. If you change a default in `MyOwnGames/appsettings.json`, change `CommonUtilities/DefaultConfigurations.cs` too. A test compares them.
3. Steam Web API requires valid API key (not included in repo)

## Debugging Tips

- **Logging**: `AppLogger` writes to `%LOCALAPPDATA%\AchievoLab\logs\<app>-<date>.log`. A crash before logging starts goes to `%LOCALAPPDATA%\<app>\crash.log`.
- **Steam callback debugging**: Add breakpoint in callback pump timer to see all Steam events
- **Image download debugging**: `games_image_failed_log.xml` shows why downloads are being skipped
- **VDF schema issues**: Inspect `UserGameStatsSchema_{gameId}.bin` with hex editor if achievement parsing fails
