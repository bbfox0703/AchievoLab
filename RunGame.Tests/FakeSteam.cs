using System;
using System.Collections.Generic;
using System.Linq;
using RunGame.Models;
using RunGame.Services;
using RunGame.Steam;

namespace RunGame.Tests
{
    /// <summary>
    /// Behaves like Steam's stats interface as far as writing goes: changes go into a pending buffer
    /// that reads already see, stay there after a failed StoreStats, and are committed by the next
    /// successful one no matter who calls it.
    /// </summary>
    internal sealed class FakeSteam : ISteamUserStats
    {
        private readonly Dictionary<string, object> _committed = new();
        private readonly Dictionary<string, object> _pending = new();

        /// <summary>What each successful StoreStats committed, as "id=value".</summary>
        public List<string> Commits { get; } = new();

        /// <summary>Number of StoreStats calls, failed ones included.</summary>
        public int StoreCalls { get; private set; }

        public bool StoreFails { get; set; }

        /// <summary>Decides per write whether Steam refuses it.</summary>
        public Func<string, object, bool> Refuses { get; set; } = (_, _) => false;

        /// <summary>Runs inside each achievement or stat write, before it takes effect.</summary>
        public Action<string>? OnWrite { get; set; }

        /// <summary>Runs inside StoreStats, before the commit.</summary>
        public Action? OnStore { get; set; }

        public IReadOnlyCollection<string> Pending => _pending.Select(Format).ToList();

        public object Committed(string id) => _committed[id];

        /// <summary>Sets a committed value, as the game or Steam's servers would.</summary>
        public FakeSteam Has(string id, object value)
        {
            _committed[id] = value;
            return this;
        }

        /// <summary>Drops the pending buffer, as a reload of the stats does.</summary>
        public void Reload() => _pending.Clear();

        /// <summary>A service that really writes to this fake, in Debug builds too.</summary>
        public GameStatsService CreateService() => new(this, 400, steamInstallPath: null, simulateWrites: false);

        public StatsBatchWriter CreateWriter() => new(CreateService());

        private static string Format(KeyValuePair<string, object> kv) => FormattableString.Invariant($"{kv.Key}={kv.Value}");

        private bool Read<T>(string id, out T value) where T : struct
        {
            if ((_pending.TryGetValue(id, out var o) || _committed.TryGetValue(id, out o)) && o is T typed)
            {
                value = typed;
                return true;
            }
            value = default;
            return false;
        }

        private bool Write(string id, object value)
        {
            OnWrite?.Invoke(id);
            if (Refuses(id, value)) return false;
            _pending[id] = value;
            return true;
        }

        public bool GetAchievementAndUnlockTime(string id, out bool achieved, out uint unlockTime)
        {
            bool known = Read(id, out achieved);
            // A pending unlock is stamped when it is made, a real one when the game made it.
            unlockTime = !achieved ? 0u : _pending.ContainsKey(id) ? 1000u : 2000u;
            return known;
        }

        public bool SetAchievement(string id, bool achieved) => Write(id, achieved);
        public bool GetStatValue(string name, out int value) => Read(name, out value);
        public bool GetStatValue(string name, out float value) => Read(name, out value);
        public bool SetStatValue(string name, int value) => Write(name, value);
        public bool SetStatValue(string name, float value) => Write(name, value);

        public bool StoreStats()
        {
            StoreCalls++;
            OnStore?.Invoke();
            if (StoreFails) return false;

            // A value put back to what it was is no change.
            var changes = _pending.Where(kv => !_committed.TryGetValue(kv.Key, out var old) || !old.Equals(kv.Value)).ToList();
            Commits.Add(string.Join(",", changes.Select(Format).Order(StringComparer.Ordinal)));
            foreach (var kv in changes) _committed[kv.Key] = kv.Value;
            _pending.Clear();
            return true;
        }

        public bool RequestUserStats(uint gameId) => true;
        public bool ResetAllStats(bool achievementsToo) => throw new NotSupportedException();
        public void RunCallbacks() { }
        public bool IsSubscribedApp(uint gameId) => true;
        public string? GetAppData(uint appId, string key) => null;
        public void RegisterUserStatsCallback(Action<SteamGameClient.UserStatsReceived> callback) { }
        public void RegisterUserStatsStoredCallback(Action<SteamGameClient.UserStatsStored> callback) { }
    }

    internal static class Rows
    {
        public static AchievementInfo Achievement(
            string id, bool achieved = false, bool? desired = null, int permission = 0, string description = "") => new()
        {
            Id = id,
            Name = $"Name of {id}",
            EnglishDescription = description,
            IsAchieved = achieved,
            DesiredAchieved = desired ?? achieved,
            Permission = permission,
        };

        public static AchievementInfo Completionist(string id, bool achieved = false, bool? desired = null) =>
            Achievement(id, achieved, desired, description: "Unlock all achievements");

        public static IntStatInfo IntStat(string id, int original, int value) =>
            new() { Id = id, DisplayName = $"Name of {id}", OriginalValue = original, IntValue = value };

        public static FloatStatInfo FloatStat(string id, float original, float value) =>
            new() { Id = id, DisplayName = $"Name of {id}", OriginalValue = original, FloatValue = value };
    }
}
