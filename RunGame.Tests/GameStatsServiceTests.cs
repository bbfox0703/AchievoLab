using System;
using System.Collections.Generic;
using RunGame.Models;
using RunGame.Services;
using RunGame.Steam;
using Xunit;

namespace RunGame.Tests
{
    public class GameStatsServiceTests
    {
        private sealed class MockSteamUserStats : ISteamUserStats
        {
            private readonly Dictionary<string, int> _intStats = new();
            private readonly Dictionary<string, float> _floatStats = new();
            private readonly Dictionary<string, (bool achieved, uint unlockTime)> _achievements = new();

            public bool RequestUserStats(uint gameId) => true;

            public bool GetAchievementAndUnlockTime(string id, out bool achieved, out uint unlockTime)
            {
                if (_achievements.TryGetValue(id, out var value))
                {
                    achieved = value.achieved;
                    unlockTime = value.unlockTime;
                    return true;
                }
                achieved = false;
                unlockTime = 0;
                return false;
            }

            public bool SetAchievement(string id, bool achieved)
            {
                _achievements[id] = (achieved, 0);
                return true;
            }

            public bool GetStatValue(string name, out int value)
            {
                return _intStats.TryGetValue(name, out value);
            }

            public bool GetStatValue(string name, out float value)
            {
                return _floatStats.TryGetValue(name, out value);
            }

            public bool SetStatValue(string name, int value)
            {
                _intStats[name] = value;
                return true;
            }

            public bool SetStatValue(string name, float value)
            {
                _floatStats[name] = value;
                return true;
            }

            public bool StoreStats() => true;
            public bool ResetAllStats(bool achievementsToo) => true;
            public void RunCallbacks() { }
            public bool IsSubscribedApp(uint gameId) => true;
            public string? GetAppData(uint appId, string key) => null;
            public void RegisterUserStatsCallback(Action<SteamGameClient.UserStatsReceived> callback) { }
            public void RegisterUserStatsStoredCallback(Action<SteamGameClient.UserStatsStored> callback) => StoredCallback = callback;

            public Action<SteamGameClient.UserStatsStored>? StoredCallback { get; private set; }
        }

        [Fact]
        public void StatInfo_IsProtected_ReturnsTrueWhenPermissionBitsSet()
        {
            var stat = new IntStatInfo
            {
                Permission = 3 // Both bits set
            };

            Assert.True(stat.IsProtected);
            Assert.False(stat.IsNotProtected);
        }

        [Fact]
        public void StatInfo_IsProtected_ReturnsFalseWhenPermissionBitsNotSet()
        {
            var stat = new IntStatInfo
            {
                Permission = 0 // No bits set
            };

            Assert.False(stat.IsProtected);
            Assert.True(stat.IsNotProtected);
        }

        [Fact]
        public void EnableAchievementCascading_DefaultsToFalse()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            Assert.False(service.EnableAchievementCascading);
        }

        [Fact]
        public void SetStatistic_RejectsDecreasingIncrementOnlyStat()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 50,
                OriginalValue = 100,
                IsIncrementOnly = true
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_AllowsIncreasingIncrementOnlyStat()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 150,
                OriginalValue = 100,
                IsIncrementOnly = true
            };

            bool result = service.SetStatistic(stat);

            Assert.True(result);
        }

        [Fact]
        public void SetStatistic_RejectsValueBelowMinimum()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 5,
                OriginalValue = 50,
                MinValue = 10,
                MaxValue = 100
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_RejectsValueAboveMaximum()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 150,
                OriginalValue = 50,
                MinValue = 0,
                MaxValue = 100
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_RejectsChangeExceedingMaxChange()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 160,
                OriginalValue = 100,
                MaxChange = 50
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_AllowsChangeWithinMaxChange()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 140,
                OriginalValue = 100,
                MaxChange = 50
            };

            bool result = service.SetStatistic(stat);

            Assert.True(result);
        }

        [Fact]
        public void SetStatistic_FloatStat_RejectsDecreasingIncrementOnly()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new FloatStatInfo
            {
                Id = "test_float_stat",
                FloatValue = 50.5f,
                OriginalValue = 100.0f,
                IsIncrementOnly = true
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_FloatStat_RejectsValueBelowMinimum()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new FloatStatInfo
            {
                Id = "test_float_stat",
                FloatValue = 5.0f,
                OriginalValue = 50.0f,
                MinValue = 10.0f,
                MaxValue = 100.0f
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_FloatStat_RejectsChangeExceedingMaxChange()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new FloatStatInfo
            {
                Id = "test_float_stat",
                FloatValue = 160.0f,
                OriginalValue = 100.0f,
                MaxChange = 50.0f
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_RejectsProtectedStat()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_protected_stat",
                IntValue = 100,
                OriginalValue = 50,
                Permission = 3 // Protected
            };

            bool result = service.SetStatistic(stat);

            Assert.False(result);
        }

        [Fact]
        public void SetStatistic_AllowsNonProtectedStat()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            var stat = new IntStatInfo
            {
                Id = "test_stat",
                IntValue = 100,
                OriginalValue = 50,
                Permission = 0 // Not protected
            };

            bool result = service.SetStatistic(stat);

            Assert.True(result);
        }

        [Theory]
        [InlineData(-1, int.MaxValue)]            // the int difference is int.MinValue, which has no absolute value
        [InlineData(int.MinValue, int.MaxValue)]  // the int difference wraps to -1
        [InlineData(int.MaxValue, int.MinValue)]
        public void SetStatistic_RejectsChangesTooLargeForAnInt(int original, int attempted)
        {
            var service = new GameStatsService(new MockSteamUserStats(), 400);
            var stat = new IntStatInfo { Id = "s", OriginalValue = original, IntValue = attempted, MaxChange = 10 };

            Assert.False(service.SetStatistic(stat));
            Assert.Equal(StatValidationError.ChangeTooLarge, GameStatsService.ValidateStatistic(stat).Error);
        }

        public static TheoryData<StatInfo, StatValidationError> ValidationCases => new()
        {
            { new IntStatInfo { OriginalValue = 5, IntValue = 6 }, StatValidationError.None },
            { new IntStatInfo { OriginalValue = 5, IntValue = 6, Permission = 2 }, StatValidationError.Protected },
            { new IntStatInfo { OriginalValue = 5, IntValue = 4, IsIncrementOnly = true }, StatValidationError.DecreaseNotAllowed },
            { new IntStatInfo { OriginalValue = 5, IntValue = 11, MaxValue = 10 }, StatValidationError.OutOfRange },
            { new IntStatInfo { OriginalValue = 5, IntValue = 9, MaxChange = 3 }, StatValidationError.ChangeTooLarge },
            { new FloatStatInfo { OriginalValue = 5, FloatValue = 6 }, StatValidationError.None },
            { new FloatStatInfo { OriginalValue = 5, FloatValue = 6, IsReadOnly = true }, StatValidationError.ReadOnly },
            { new FloatStatInfo { OriginalValue = 5, FloatValue = 4, IsIncrementOnly = true }, StatValidationError.DecreaseNotAllowed },
            { new FloatStatInfo { OriginalValue = 5, FloatValue = 1, MinValue = 2 }, StatValidationError.OutOfRange },
            { new FloatStatInfo { OriginalValue = 5, FloatValue = 9, MaxChange = 3 }, StatValidationError.ChangeTooLarge },
        };

        [Theory]
        [MemberData(nameof(ValidationCases), DisableDiscoveryEnumeration = true)]
        public void ValidateStatistic_ReportsTheReasonAndNamesTheStat(StatInfo stat, StatValidationError expected)
        {
            stat.Id = "stat_id";

            var result = GameStatsService.ValidateStatistic(stat);

            Assert.Equal(expected, result.Error);
            Assert.Equal(expected == StatValidationError.None, result.IsValid);
            if (result.IsValid)
                Assert.Empty(result.Message);
            else
                Assert.Contains("stat_id", result.Message);
        }

        [Fact]
        public void RevertStatistic_WritesTheOriginalValueWithoutValidation()
        {
            // Going back is a decrease of an increment-only stat and a step beyond MaxChange.
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);
            steamClient.SetStatValue("i", 150);
            steamClient.SetStatValue("f", 9f);

            Assert.True(service.RevertStatistic(new IntStatInfo
                { Id = "i", OriginalValue = 100, IntValue = 150, IsIncrementOnly = true, MaxChange = 1 }));
            Assert.True(service.RevertStatistic(new FloatStatInfo
                { Id = "f", OriginalValue = 2f, FloatValue = 9f, IsIncrementOnly = true, MaxChange = 1f }));

            // Debug builds never write to Steam, not even to undo.
            steamClient.GetStatValue("i", out int i);
            steamClient.GetStatValue("f", out float f);
            Assert.Equal(CommonUtilities.AppLogger.IsDebugMode ? 150 : 100, i);
            Assert.Equal(CommonUtilities.AppLogger.IsDebugMode ? 9f : 2f, f);
        }

        [Fact]
        public void StatInfo_Snapshot_IsIndependentOfTheRow()
        {
            var row = new IntStatInfo { Id = "s", OriginalValue = 1, IntValue = 2 };
            int notifications = 0;
            row.PropertyChanged += (_, _) => notifications++;

            var copy = (IntStatInfo)row.Snapshot();
            row.IntValue = 3;
            notifications = 0;
            copy.IntValue = 4;

            Assert.Equal(3, row.IntValue);
            Assert.Equal(1, copy.OriginalValue);
            Assert.Equal(0, notifications);
        }

        [Theory]
        [InlineData(400UL, 8, true)]
        [InlineData(400UL, 2, true)]
        [InlineData(400UL, 1, false)]  // accepted
        [InlineData(440UL, 8, false)]  // another game
        public void UserStatsStoreRejected_IsRaisedOnlyForRefusalsOfThisGame(ulong gameId, int result, bool expected)
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);
            var rejections = new List<int>();
            service.UserStatsStoreRejected += (_, e) => rejections.Add(e.Result);

            Assert.NotNull(steamClient.StoredCallback);
            steamClient.StoredCallback(new SteamGameClient.UserStatsStored { GameId = gameId, Result = result });

            Assert.Equal(expected ? new[] { result } : Array.Empty<int>(), rejections);
        }

        [Fact]
        public void SetAchievement_RejectsProtectedAchievement()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            // Add achievement definition first
            var achievements = new List<AchievementDefinition>
            {
                new AchievementDefinition
                {
                    Id = "protected_achievement",
                    Permission = 3 // Protected
                }
            };

            // Use reflection to set private field for testing
            var field = typeof(GameStatsService).GetField("_achievementDefinitions",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field?.SetValue(service, achievements);

            bool result = service.SetAchievement("protected_achievement", true);

            Assert.False(result);
        }

        [Fact]
        public void SetAchievement_AllowsNonProtectedAchievement()
        {
            var steamClient = new MockSteamUserStats();
            var service = new GameStatsService(steamClient, 400);

            // Add achievement definition first
            var achievements = new List<AchievementDefinition>
            {
                new AchievementDefinition
                {
                    Id = "normal_achievement",
                    Permission = 0 // Not protected
                }
            };

            // Use reflection to set private field for testing
            var field = typeof(GameStatsService).GetField("_achievementDefinitions",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field?.SetValue(service, achievements);

            bool result = service.SetAchievement("normal_achievement", true);

            Assert.True(result);
        }

        [Fact]
        public void AchievementInfo_IsLockVisible_ShowsForProtectedUnachieved()
        {
            var achievement = new AchievementInfo
            {
                Permission = 3, // Protected
                IsAchieved = false
            };

            Assert.True(achievement.IsLockVisible);
        }

        [Fact]
        public void AchievementInfo_IsLockVisible_HidesForProtectedAchieved()
        {
            var achievement = new AchievementInfo
            {
                Permission = 3, // Protected
                IsAchieved = true
            };

            Assert.False(achievement.IsLockVisible);
        }

        [Fact]
        public void AchievementInfo_IsLockVisible_HidesForNonProtected()
        {
            var achievement = new AchievementInfo
            {
                Permission = 0, // Not protected
                IsAchieved = false
            };

            Assert.False(achievement.IsLockVisible);
        }
    }
}
