using System;
using static RunGame.Steam.SteamGameClient;

namespace RunGame.Steam
{
    /// <summary>
    /// Stands in for <see cref="SteamGameClient"/> when Steam cannot be reached, so the window can
    /// still open and report the problem. Every call fails and no callback is ever raised.
    /// </summary>
    public sealed class UnavailableSteamClient : ISteamUserStats
    {
        public bool RequestUserStats(uint gameId) => false;

        public bool GetAchievementAndUnlockTime(string id, out bool achieved, out uint unlockTime)
        {
            achieved = false;
            unlockTime = 0;
            return false;
        }

        public bool SetAchievement(string id, bool achieved) => false;

        public bool GetStatValue(string name, out int value)
        {
            value = 0;
            return false;
        }

        public bool GetStatValue(string name, out float value)
        {
            value = 0f;
            return false;
        }

        public bool SetStatValue(string name, int value) => false;

        public bool SetStatValue(string name, float value) => false;

        public bool StoreStats() => false;

        public bool ResetAllStats(bool achievementsToo) => false;

        public void RunCallbacks() { }

        public bool IsSubscribedApp(uint gameId) => false;

        public string? GetAppData(uint appId, string key) => null;

        public void RegisterUserStatsCallback(Action<UserStatsReceived> callback) { }

        public void RegisterUserStatsStoredCallback(Action<UserStatsStored> callback) { }
    }
}
