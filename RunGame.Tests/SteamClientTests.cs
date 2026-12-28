using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RunGame.Steam;
using Xunit;

namespace RunGame.Tests
{
    /// <summary>
    /// Tests for the Steam client wrapper that need no Steam connection.
    ///
    /// Clients are created with an AppID no game can have, so they stay uninitialized even when
    /// Steam is running on this machine; no test attaches to a live session as a real game.
    /// Interface acquisition, vtable slots and the callback pump need manual testing with Steam.
    /// </summary>
    public class SteamClientTests
    {
        private const long NoSuchGame = -1;

        public static TheoryData<Func<ISteamUserStats>> UnusableClients => new()
        {
            () => new SteamGameClient(NoSuchGame),
            () => new UnavailableSteamClient(),
        };

        [Fact]
        public void SteamGameClient_WithInvalidGameId_IsNotInitialized()
        {
            using var client = new SteamGameClient(NoSuchGame);

            Assert.False(client.Initialized);
        }

        [Theory]
        [MemberData(nameof(UnusableClients), DisableDiscoveryEnumeration = true)]
        public void UnusableClient_FailsEveryCall(Func<ISteamUserStats> create)
        {
            var client = create();
            try
            {
                Assert.False(client.RequestUserStats(400));
                Assert.False(client.GetAchievementAndUnlockTime("test", out bool achieved, out uint unlockTime));
                Assert.False(achieved);
                Assert.Equal(0u, unlockTime);
                Assert.False(client.SetAchievement("test", true));
                Assert.False(client.GetStatValue("test", out int _));
                Assert.False(client.GetStatValue("test", out float _));
                Assert.False(client.SetStatValue("test", 100));
                Assert.False(client.SetStatValue("test", 100.0f));
                Assert.False(client.StoreStats());
                Assert.False(client.ResetAllStats(true));
                Assert.False(client.IsSubscribedApp(400));
                Assert.Null(client.GetAppData(400, "name"));
                client.RunCallbacks();
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }
        }

        [Fact]
        public void SteamGameClient_Dispose_CanBeCalledMultipleTimes()
        {
            var client = new SteamGameClient(NoSuchGame);

            client.Dispose();
            client.Dispose();
        }

        #region Callback Tests

        [Fact]
        public void CallbackStructs_MatchTheSdkLayout()
        {
            Assert.Equal(24, Marshal.SizeOf<SteamGameClient.UserStatsReceived>());
            Assert.Equal(0, OffsetOf<SteamGameClient.UserStatsReceived>("GameId"));
            Assert.Equal(8, OffsetOf<SteamGameClient.UserStatsReceived>("Result"));
            Assert.Equal(12, OffsetOf<SteamGameClient.UserStatsReceived>("UserId"));

            Assert.Equal(16, Marshal.SizeOf<SteamGameClient.UserStatsStored>());
            Assert.Equal(0, OffsetOf<SteamGameClient.UserStatsStored>("GameId"));
            Assert.Equal(8, OffsetOf<SteamGameClient.UserStatsStored>("Result"));

            static int OffsetOf<T>(string field) => (int)Marshal.OffsetOf<T>(field);
        }

        [Fact]
        public void DispatchCallback_DecodesUserStatsReceived()
        {
            using var client = new SteamGameClient(NoSuchGame);
            var received = new List<SteamGameClient.UserStatsReceived>();
            client.RegisterUserStatsCallback(received.Add);

            Dispatch(client, 1101, BitConverter.GetBytes(400UL), BitConverter.GetBytes(1),
                BitConverter.GetBytes(0x0110000112345678UL), new byte[4]);

            var message = Assert.Single(received);
            Assert.Equal(400UL, message.GameId);
            Assert.Equal(1, message.Result);
            Assert.Equal(0x0110000112345678UL, message.UserId);
        }

        [Fact]
        public void DispatchCallback_DecodesUserStatsStored()
        {
            using var client = new SteamGameClient(NoSuchGame);
            var received = new List<SteamGameClient.UserStatsReceived>();
            var stored = new List<SteamGameClient.UserStatsStored>();
            client.RegisterUserStatsCallback(received.Add);
            client.RegisterUserStatsStoredCallback(_ => throw new InvalidOperationException("must not stop the others"));
            client.RegisterUserStatsStoredCallback(stored.Add);

            Dispatch(client, 1102, BitConverter.GetBytes(400UL), BitConverter.GetBytes(8), new byte[4]);

            var message = Assert.Single(stored);
            Assert.Equal(400UL, message.GameId);
            Assert.Equal(8, message.Result);
            Assert.Empty(received);
        }

        private static void Dispatch(SteamGameClient client, int id, params byte[][] payload)
        {
            var bytes = payload.SelectMany(part => part).ToArray();
            var param = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, param, bytes.Length);
                client.DispatchCallback(id, param);
            }
            finally
            {
                Marshal.FreeHGlobal(param);
            }
        }

        #endregion

        #region Native Signature Tests

        [Fact]
        public void NativeDelegates_PassNamesAsUtf8AndBoolsAsOneByte()
        {
            var delegates = typeof(SteamGameClient)
                .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
                .Where(t => typeof(Delegate).IsAssignableFrom(t))
                .Select(t => t.GetMethod("Invoke")!)
                .ToList();

            // Interface version strings are plain ASCII, so only names and keys matter.
            var names = delegates.SelectMany(m => m.GetParameters())
                .Where(p => p.ParameterType == typeof(string) && p.Name != "version")
                .ToList();
            Assert.Equal(8, names.Count);
            Assert.All(names, p =>
                Assert.Equal(UnmanagedType.LPUTF8Str, p.GetCustomAttribute<MarshalAsAttribute>()?.Value));

            // A C++ bool is one byte; the default marshalling reads and writes four.
            var bools = delegates.SelectMany(m => m.GetParameters().Append(m.ReturnParameter))
                .Where(p => p.ParameterType == typeof(bool) || p.ParameterType == typeof(bool).MakeByRefType())
                .ToList();
            Assert.NotEmpty(bools);
            Assert.All(bools, p =>
                Assert.Equal(UnmanagedType.I1, p.GetCustomAttribute<MarshalAsAttribute>()?.Value));
        }

        #endregion
    }
}
