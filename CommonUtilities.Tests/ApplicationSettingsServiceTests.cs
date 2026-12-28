using System;
using System.IO;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class ApplicationSettingsServiceTests
    {
        private static string IsolatedAppName() => "AchievoLab_Test_" + Guid.NewGuid().ToString("N");

        private static string FolderFor(string appName) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), appName);

        [Fact]
        public void ConcurrentInstances_DoNotClobberEachOthersKeys()
        {
            var appName = IsolatedAppName();
            try
            {
                // Two services that both loaded the (empty) file up-front — models AnSAM
                // and a child RunGame each holding their own in-memory snapshot.
                var a = new ApplicationSettingsService();
                a.Initialize(appName);
                var b = new ApplicationSettingsService();
                b.Initialize(appName);

                a.TrySetString("Window.AnSAM", "1");
                // b's snapshot never contained Window.AnSAM; before the merge fix this
                // whole-file rewrite would have reverted it.
                b.TrySetString("Window.RunGame", "2");

                var reader = new ApplicationSettingsService();
                reader.Initialize(appName);

                Assert.True(reader.TryGetString("Window.AnSAM", out var va));
                Assert.Equal("1", va);
                Assert.True(reader.TryGetString("Window.RunGame", out var vb));
                Assert.Equal("2", vb);
            }
            finally
            {
                TryDelete(FolderFor(appName));
            }
        }

        [Fact]
        public void Remove_FromOneInstance_DoesNotResurrectViaAnother()
        {
            var appName = IsolatedAppName();
            try
            {
                var a = new ApplicationSettingsService();
                a.Initialize(appName);
                var b = new ApplicationSettingsService();
                b.Initialize(appName);

                a.TrySetString("Keep", "x");
                a.TrySetString("Drop", "y");

                // b changes an unrelated key, then a removes Drop. b's later write must
                // not bring Drop back.
                b.TrySetString("Other", "z");
                a.TryRemove("Drop");
                b.TrySetString("Other", "z2");

                var reader = new ApplicationSettingsService();
                reader.Initialize(appName);

                Assert.True(reader.TryGetString("Keep", out var keep) && keep == "x");
                Assert.True(reader.TryGetString("Other", out var other) && other == "z2");
                Assert.False(reader.ContainsKey("Drop"));
            }
            finally
            {
                TryDelete(FolderFor(appName));
            }
        }

        [Fact]
        public void SetThenGet_RoundTrips_AndPersistsAcrossInstances()
        {
            var appName = IsolatedAppName();
            try
            {
                var writer = new ApplicationSettingsService();
                writer.Initialize(appName);
                writer.TrySetInt("Width", 1234);
                writer.TrySetBool("Maximized", true);

                var reader = new ApplicationSettingsService();
                reader.Initialize(appName);

                Assert.True(reader.TryGetInt("Width", out var w));
                Assert.Equal(1234, w);
                Assert.True(reader.TryGetBool("Maximized", out var m));
                Assert.True(m);
            }
            finally
            {
                TryDelete(FolderFor(appName));
            }
        }

        // An absolute path replaces the %LOCALAPPDATA% prefix in Path.Combine, so these run in %TEMP%.
        private static string TempAppFolder() => Path.Combine(Path.GetTempPath(), IsolatedAppName());

        private static ApplicationSettingsService ServiceIn(string folder, Action? retryDelay = null)
        {
            var service = new ApplicationSettingsService { RetryDelay = retryDelay ?? (() => { }) };
            service.Initialize(folder);
            return service;
        }

        [Fact]
        public void FailedSave_ReturnsFalse_AndIsWrittenByTheNextSave()
        {
            var folder = TempAppFolder();
            try
            {
                var service = ServiceIn(folder);
                Assert.True(service.TrySetString("First", "1"));
                Assert.True(service.TrySetString("Drop", "x"));

                // Readable, but not replaceable while this handle is open.
                using (new FileStream(Path.Combine(folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert.False(service.TrySetString("Second", "2"));
                    Assert.False(service.TryRemove("Drop"));
                }

                Assert.True(service.TrySetString("Third", "3"));

                var reader = ServiceIn(folder);
                Assert.True(reader.TryGetString("First", out _));
                Assert.True(reader.TryGetString("Second", out var second));
                Assert.Equal("2", second);
                Assert.False(reader.ContainsKey("Drop"));
            }
            finally
            {
                TryDelete(folder);
            }
        }

        [Fact]
        public void Save_RetriesWhileASiblingIsReadingTheFile()
        {
            var folder = TempAppFolder();
            try
            {
                FileStream? sibling = null;
                var service = ServiceIn(folder, () => sibling?.Dispose());
                Assert.True(service.TrySetString("Key", "old"));

                sibling = new FileStream(Path.Combine(folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                Assert.True(service.TrySetString("Key", "new"));

                Assert.True(ServiceIn(folder).TryGetString("Key", out var value));
                Assert.Equal("new", value);
            }
            finally
            {
                TryDelete(folder);
            }
        }

        /// <summary>
        /// A momentary read failure must not make a long-running instance write its startup
        /// snapshot over keys a sibling has saved since.
        /// </summary>
        [Fact]
        public void Save_WhenTheRereadIsBrieflyBlocked_KeepsSiblingKeys()
        {
            var folder = TempAppFolder();
            try
            {
                FileStream? blocker = null;
                var stale = ServiceIn(folder, () => blocker?.Dispose());
                Assert.True(ServiceIn(folder).TrySetString("Window.RunGame", "sibling"));

                blocker = new FileStream(Path.Combine(folder, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.True(stale.TrySetString("AppTheme", "Dark"));

                var reader = ServiceIn(folder);
                Assert.True(reader.TryGetString("Window.RunGame", out var sibling));
                Assert.Equal("sibling", sibling);
                Assert.True(reader.TryGetString("AppTheme", out _));
            }
            finally
            {
                TryDelete(folder);
            }
        }

        [Fact]
        public void Save_OverCorruptFile_WritesTheInMemoryCopy()
        {
            var folder = TempAppFolder();
            try
            {
                var service = ServiceIn(folder);
                Assert.True(service.TrySetString("Kept", "1"));
                File.WriteAllText(Path.Combine(folder, "settings.json"), "{ \"Kept\": ");

                Assert.True(service.TrySetString("Added", "2"));

                var reader = ServiceIn(folder);
                Assert.True(reader.ContainsKey("Kept"));
                Assert.True(reader.ContainsKey("Added"));
            }
            finally
            {
                TryDelete(folder);
            }
        }

        private static void TryDelete(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }
}
