<img src="./docs/res/AchievoLabP.png" alt="AchievoLab" width="250"/>  
  
# AchievoLab
A 64-bit Steam achievement management GUI built with Avalonia 12 and .NET 10. Runs on Windows 10 version 2004 (build 19041) or later and on Windows 11.

## Features
- Directly wraps the Steamworks API via `steamclient64.dll` to query ownership and metadata of installed apps.
- Provides a dedicated achievement management interface for each game.
- Downloads and caches the global Steam game list.
- Fetches, caches, and reuses cover icons for games.
- Allows launching games directly from the GUI via right-click context menu.
- Retrieves your owned game list and localized game titles (if available) through the Steam Web API.
- Multi-language support for game title / image, if present.
- Automatic dark/light mode support following Windows system theme and accent color.
- CDN load balancing with real-time statistics display for optimized image downloads.
- Image failure tracking with exponential backoff to avoid repeated failed requests.
- Achievement and statistics changes are staged first. **Store** writes them after a confirmation that lists every change (RunGame).
- Scheduled achievement unlocks, accurate to 0.1 second and retried if Steam does not respond (RunGame).
- Protection against unlocking an "unlock all achievements" achievement before all the others (RunGame).
- Optional small mouse movements while the RunGame window is in the foreground, meant to keep you from being marked as idle during long timers.

## Technical Notes
- Built with .NET 10 and Avalonia 12, published as self-contained Native AOT executables (x64 only).
- Writes a log per application and day to `%LocalAppData%\AchievoLab\logs`, and keeps the last 7 per application.
- Interfaces with Steamworks by loading `steamclient64.dll` directly.
- Caches global game data and cover images on disk for faster subsequent launches.
- Cross-process file locking ensures safe concurrent access to shared data files.
- Consists of three executables: the main UI, a per-game achievement manager, and a Steam Web API fetcher.

## Prerequisites
- 64-bit Windows and the Steam client, running and logged in (AnSAM and RunGame).
- No runtime has to be installed: the released files contain everything they need.

Download the zip from the [Releases](https://github.com/bbfox0703/AchievoLab/releases) page and extract it. Keep the three folders next to each other, because AnSAM and MyOwnGames start RunGame from the folder beside them.

## Program List
1. **./AnSAM/AnSAM.exe**  
   The main GUI interface.
2. **./RunGame/RunGame.exe**  
   Started by AnSAM or MyOwnGames when a game is double-clicked. Used to manage achievements for the selected game.
3. **./MyOwnGames/MyOwnGames.exe**
   Retrieves your owned game data from the Steam Web API.
   Note: This process may take some time. The Steam API may temporarily block your key if requests are made too frequently.

## Screenshots

### AnSAM
<img src="./docs/images/AnSAM_Eng.png" alt="English titles/images"/>  
<img src="./docs/images/AnSAM_Cht.png" alt="TChinese titles/images"/>  
<img src="./docs/images/AnSAM_Jpn.png" alt="Japanese titles/images"/>  

### MyOwnGames
<img src="./docs/images/MyOwnGames_Jpn.png" alt="Japanese titles/images"/>  

###

## Using *MyOwnGames*
Unlike AnSAM, MyOwnGames get localized game title data via Steam API. Data shared between AnSAM & MyOwnGames.
To get localized game title data:
1. Obtain a Steam API key from [Steam Developer](https://steamcommunity.com/dev/apikey).
   Your API key is sensitive and tied to your Steam account. **Do not share it with anyone.**
2. Obtain your **SteamID64**. This tool saves your game list data, which will then be used by the main program (*AnSAM*).

## How to Find Your SteamID64
1. Log in to Steam via the client or web browser.  
2. Go to your **Profile** by clicking your username in the top-right corner.  
3. Select **Account details** (or **Edit Profile**).  
4. Your 17-digit SteamID64 will be shown near the top of the page, below your username.  

> If this method no longer works, please look up an updated way to obtain your SteamID64.

### Tuning Steam API throttling

`MyOwnGames` throttles its Steam requests to avoid hitting rate limits. You can adjust this in `appsettings.json` next to `MyOwnGames.exe`:

```json
{
  "RateLimiter": {
    "SteamMaxCallsPerMinute": 12,
    "SteamJitterMinSeconds": 5.5,
    "SteamJitterMaxSeconds": 8.0
  }
}
```

- `SteamMaxCallsPerMinute`: Maximum number of requests per minute.
- `SteamJitterMinSeconds` / `SteamJitterMaxSeconds`: Random delay between two requests. A minimum below 5.0 is raised to 5.0.

Unusable values fall back to the defaults. Older files may also contain `MaxCallsPerMinute`, `JitterMinSeconds` and `JitterMaxSeconds`; these never had an effect and can be deleted. AnSAM and RunGame have no such file.

## Backup and Migration

All cache data is stored in `%LocalAppData%\AchievoLab\`. To backup or transfer to another PC, copy the entire folder.

### Folder Structure

```
%LocalAppData%\AchievoLab\
  settings.json                # Theme, window positions and other choices
  cache\
    games.xml                  # Global game list
    usergames.xml              # Games you own, as found by AnSAM
    steam_games.xml            # Your games and localized titles from MyOwnGames
    games_image_failed_log.xml # Failed download tracking
  ImageCache\
    english\                   # Cover images by language
    tchinese\
    japanese\
    ...
  Achievement_IconCache\
    <AppId>\                   # Achievement icons per game
  logs\                        # Log files, can be deleted
```

### How to Migrate

1. On the source PC, close all AchievoLab applications.
2. Copy the `%LocalAppData%\AchievoLab` folder to a USB drive or network location.
3. On the target PC, paste the folder to `%LocalAppData%\AchievoLab`.

You can open `%LocalAppData%` by pressing `Win+R` and typing `%LocalAppData%`.

Note: The `games_image_failed_log.xml` file can be deleted if you want to retry all previously failed image downloads on the new PC.

## Development

- [CLAUDE.md](CLAUDE.md): build, test and publish commands
- [docs/architecture.md](docs/architecture.md): how the three programs work
- [docs/development-guide.md](docs/development-guide.md): rules and common tasks
- [TODO.md](TODO.md): open work

## License
This project is licensed under the [MIT License](LICENSE).
It also makes use of cloud game data from [SteamAchievementManager](https://github.com/gibbed/SteamAchievementManager), which is licensed under Zlib.
