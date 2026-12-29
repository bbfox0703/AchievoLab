using System;
using System.IO;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class ConfigurationFileManagerTests : IDisposable
    {
        private const string Defaults = "{ \"FromDefaults\": true }";

        private readonly string _dir;
        private readonly string _path;

        public ConfigurationFileManagerTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"ConfigurationFileManagerTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "appsettings.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort cleanup */ }
        }

        [Fact]
        public void MissingFileIsCreatedFromDefaults()
        {
            Assert.True(new ConfigurationFileManager(_path, Defaults).EnsureConfigurationExists());
            Assert.Equal(Defaults, File.ReadAllText(_path));
        }

        [Fact]
        public void InvalidJsonIsBackedUpAndReplaced()
        {
            File.WriteAllText(_path, "{ \"Tuned\": ");

            Assert.True(new ConfigurationFileManager(_path, Defaults).EnsureConfigurationExists());

            Assert.Equal(Defaults, File.ReadAllText(_path));
            Assert.Single(Directory.GetFiles(_dir, "*.backup_*"));
        }

        /// <summary>
        /// A file that cannot be read right now is not an invalid one, so the regenerate path
        /// must not start.
        /// </summary>
        [Fact]
        public void LockedFileIsLeftAlone()
        {
            const string tuned = "{ \"Tuned\": 1 }";
            File.WriteAllText(_path, tuned);

            // An open writer blocks File.ReadAllText but not File.Copy, so a started
            // regeneration would leave its backup file behind.
            using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                Assert.False(new ConfigurationFileManager(_path, Defaults).EnsureConfigurationExists());
            }

            Assert.Equal(tuned, File.ReadAllText(_path));
            Assert.Equal(new[] { _path }, Directory.GetFiles(_dir));
        }

        [Fact]
        public void ValidJsonWithCommentsAndTrailingCommas_IsLeftUntouched()
        {
            const string tuned = "{\n  // my own value\n  \"Tuned\": 1,\n}";
            File.WriteAllText(_path, tuned);

            Assert.False(new ConfigurationFileManager(_path, Defaults).EnsureConfigurationExists());

            Assert.Equal(tuned, File.ReadAllText(_path));
            Assert.Equal(_path, Assert.Single(Directory.GetFiles(_dir)));
        }
    }
}
