using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AnSAM.Services;
using Xunit;

namespace AnSAM.Tests
{
    public class LanguageSwitchQueueTests
    {
        private readonly LanguageSwitchQueue _queue = new();
        private readonly List<string> _switches = new();
        private readonly TaskCompletionSource _firstSwitchMayFinish = new();
        private string _selected = "english";
        private string _applied = "english";

        private Task Select(string language)
        {
            _selected = language;
            return _queue.RunAsync(() => _selected, () => _applied, async target =>
            {
                _switches.Add(target);
                if (_switches.Count == 1) await _firstSwitchMayFinish.Task;
                _applied = target;
            });
        }

        [Fact]
        public async Task SelectingTheOldLanguageDuringASwitch_SwitchesBack()
        {
            var first = Select("tchinese");
            var second = Select("english");
            _firstSwitchMayFinish.SetResult();
            await Task.WhenAll(first, second);

            Assert.Equal("english", _applied);
            Assert.Equal(new[] { "tchinese", "english" }, _switches);
        }

        [Fact]
        public async Task SupersededSelections_AreSkipped()
        {
            var first = Select("tchinese");
            var second = Select("french");
            var third = Select("japanese");
            _firstSwitchMayFinish.SetResult();
            await Task.WhenAll(first, second, third);

            Assert.Equal("japanese", _applied);
            Assert.Equal(new[] { "tchinese", "japanese" }, _switches);
        }

        [Fact]
        public async Task FailedSwitch_DoesNotBlockTheNextOne()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _queue.RunAsync(() => "french", () => _applied, _ => throw new InvalidOperationException()));

            _firstSwitchMayFinish.SetResult();
            await Select("japanese");

            Assert.Equal("japanese", _applied);
        }
    }
}
