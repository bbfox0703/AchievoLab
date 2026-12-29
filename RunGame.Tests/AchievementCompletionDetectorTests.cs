using RunGame.Models;
using RunGame.Services;
using Xunit;

namespace RunGame.Tests
{
    public class AchievementCompletionDetectorTests
    {
        [Theory]
        // English variants explicitly requested plus close phrasings.
        [InlineData("Unlock every achievement")]
        [InlineData("Unlock all achievements")]
        [InlineData("Unlock all of the achievements")]
        [InlineData("Earn all achievements")]
        [InlineData("Earn all base game achievements")]
        [InlineData("Earn all 50 achievements")]
        [InlineData("EARN ALL ACHIEVEMENTS")]
        [InlineData("Obtain all achievements in the game")]
        [InlineData("Collect every achievement")]
        // Trophy wording (PlayStation-style ports).
        [InlineData("Unlock every single achievement")]
        [InlineData("Unlock 100% of the achievements")]
        // Other verbs and tenses found in shipped games.
        [InlineData("Unlocked all achievements.")]
        [InlineData("Unlocked every achievement.")]
        [InlineData("You have unlocked all achievements in the main game.")]
        [InlineData("Acquired all achievements.")]
        [InlineData("Acquire all achievements in the game.")]
        [InlineData("Collected all achievements.")]
        [InlineData("Get all Achievements")]
        [InlineData("Clear all Achievements")]
        [InlineData("Complete all achievements")]
        [InlineData("Completed all achievements.")]
        [InlineData("Complete all other achievements")]
        [InlineData("Complete Every Non-DLC Achievement in 100% Orange Juice")]
        [InlineData("Awarded for earning all available achievements.")]
        [InlineData("Awarded for collecting every achievement.")]
        [InlineData("Awarded for unlocking all other achievements.")]
        // Passive.
        [InlineData("All Achievements obtained.")]
        [InlineData("All achievements have been unlocked.")]
        // Naming the game.
        [InlineData("Obtained all Death Stranding achievements.")]
        [InlineData("Obtain all available FINAL FANTASY X achievements")]
        [InlineData("Obtain all available FINAL FANTASY X-2 achievements")]
        [InlineData("Earn all FINAL FANTASY VII REBIRTH achievements.")]
        [InlineData("Obtained all Horizon Zero Dawn™ Remastered achievements.")]
        [InlineData("Obtain every Achievement in Astroneer.")]
        [InlineData("Unlock all trophies")]
        [InlineData("Acquired all trophies.")]
        [InlineData("Unlock all trophies/achievements")]
        [InlineData("Earn every trophy")]
        // Traditional Chinese (requested).
        [InlineData("獲得所有成就")]
        [InlineData("解鎖所有成就")]
        [InlineData("取得所有獎盃")]
        [InlineData("獲得所有實績")]
        [InlineData("取得所有實績")]
        [InlineData("獲得了所有的成就")]
        [InlineData("獲得所有的獎盃。")]
        [InlineData("完成所有其他成就")]
        [InlineData("完成其他全部成就")]
        [InlineData("獲得其他所有実績")]
        [InlineData("全成就完成")]
        [InlineData("成就全達成")]
        [InlineData("完成遊戲中所有成就。")]
        [InlineData("達成全部主遊戲成就。")]
        [InlineData("你已解鎖主遊戲的所有成就。")]
        [InlineData("在 100% 鮮橙汁中完成所有非 DLC 成就")]
        [InlineData("獲得所有《DEATH STRANDING》成就。")]
        [InlineData("獲得《地平線 西域禁地》的所有成就。")]
        [InlineData("獲得全部已有的 FINAL FANTASY X-2 成就")]
        [InlineData("已解鎖所有成就（不包含追加的成就）。")]
        // Simplified Chinese equivalents.
        [InlineData("获得所有成就")]
        [InlineData("解锁所有成就")]
        [InlineData("解锁全成就")]
        [InlineData("取得所有实绩")]
        [InlineData("获得了所有奖杯")]
        [InlineData("解锁了全部的成就")]
        [InlineData("获得所有主游戏成就。")]
        [InlineData("在异星旅人中获得每个成就。")]
        [InlineData("获得全部Death Stranding成就。")]
        // Japanese.
        [InlineData("全実績を解除する")]
        [InlineData("DLCを除く全実績を解除する")]
        [InlineData("すべての実績を解除しました。（ただし追加分は除く）")]
        [InlineData("すべてのトロフィーを取得した")]
        [InlineData("全てのアチーブメントを取得した")]
        [InlineData("全てのDEATH STRANDINGの実績を取得")]
        [InlineData("ゲームで他の実績をすべて獲得する。")]
        [InlineData("その他の実績をすべて解除")]
        [InlineData("『Horizon Forbidden West』の実績をすべて獲得した")]
        [InlineData("実績を全て揃えた")]
        [InlineData("実績コンプリート")]
        [InlineData("本編の実績を全て獲得する")]
        // Korean.
        [InlineData("모든 트로피를 획득했다.")]
        [InlineData("다른 모든 도전 과제를 완료하세요")]
        [InlineData("게임 본편의 업적을 모두 달성하십시오.")]
        [InlineData("모든 도전 과제 달성")]
        // Wording outside the known patterns still counts: missing one cannot be undone.
        [InlineData("Unlock all achievements for Hollow Knight")]
        [InlineData("Unlock all achievements in World of Goo")]
        [InlineData("Obtain all achievements in World War Z")]
        [InlineData("Unlock all achievements in this title")]
        [InlineData("Unlock all achievements on this list")]
        [InlineData("Unlock all achievements for 100% completion")]
        [InlineData("Unlock all achievements in the Stanley Parable")]
        [InlineData("Unlock all in game achievements")]
        [InlineData("Unlock all your achievements")]
        [InlineData("Unlock all of your other achievements")]
        [InlineData("Unlock all regular achievements")]
        [InlineData("Earn every last achievement")]
        [InlineData("Unlock all (other) achievements")]
        [InlineData("Unlock all \"Hades\" achievements")]
        [InlineData("Unlock all the Hades achievements")]
        [InlineData("Unlock all of the Hades achievements")]
        [InlineData("Earn all 50 trophies")]
        [InlineData("Obtain all 50 trophies")]
        [InlineData("ゲーム内全実績を解除")]
        public void IsUnlockAllText_MatchesCompletionistPhrases(string text)
        {
            Assert.True(AchievementCompletionDetector.IsUnlockAllText(text));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        [InlineData("Unlock the first achievement")]
        [InlineData("Win 100 matches")]
        [InlineData("Reach level 50")]
        [InlineData("Defeat the final boss")]
        [InlineData("Collect all the coins in world 1")]
        [InlineData("Earn a gold medal")]
        [InlineData("Unlock 50 achievements")]
        [InlineData("Collect all 30 trophies")]
        [InlineData("Collect all Coins and Trophies")]
        [InlineData("Earn 10 coins for every achievement earned")]
        [InlineData("I won the Galatron and all I got was this lousy achievement")]
        [InlineData("Completed 100% of the Completion List.")]
        // One category of the game's achievements, not all of them.
        [InlineData("Earn all Card-related achievements")]
        [InlineData("Earn all Fabric-related achievements")]
        [InlineData("Earn all metal bar-related achievements")]
        [InlineData("Earn all of the Snow Festival achievements")]
        [InlineData("Earn all the Crazy Pumpkin Week achievements")]
        [InlineData("Earn all the Saint Vallen’s Day achievements")]
        [InlineData("Earn all DLC achievements")]
        [InlineData("Unlock all hidden achievements")]
        [InlineData("Complete all heroic achievements in the dungeon")]
        [InlineData("Obtain all achievements in the dungeon")]
        [InlineData("Obtain all achievements in Chapter 3")]
        [InlineData("Obtain all achievements for the killing of the boss C’thalu")]
        // Traditional / Simplified Chinese.
        [InlineData("解鎖 50 項成就")]
        [InlineData("達成安全成就")]
        [InlineData("完全成就")]
        [InlineData("完成所有成就目錄")]
        [InlineData("完全稱霸成就目錄！")]
        [InlineData("達成所有獎勵目標。（不含成就）")]
        [InlineData("解鎖所有隱藏成就")]
        [InlineData("完成所有DLC成就")]
        [InlineData("达成成就目录中的所有成就")]
        [InlineData("达成成就目录中的10个成就")]
        [InlineData("我赢得了银河之星，而我得到的只有这个破成就")]
        // Japanese / Korean.
        [InlineData("50個の実績を解除する")]
        [InlineData("全てのリワードを達成した。（実績以外）")]
        [InlineData("すべての隠し実績を解除する")]
        [InlineData("DLCの実績をすべて解除する")]
        [InlineData("トロフィーコレクター")]
        [InlineData("도전 과제 50개 잠금 해제")]
        [InlineData("모든 리워드를 달성했다.(업적 제외)")]
        public void IsUnlockAllText_DoesNotMatchOrdinaryPhrases(string? text)
        {
            Assert.False(AchievementCompletionDetector.IsUnlockAllText(text));
        }

        [Fact]
        public void IsUnlockAllAchievement_UsesEnglishDescriptionRegardlessOfDisplayLanguage()
        {
            // Display language is Japanese but the always-populated English fields still match.
            var achievement = new AchievementInfo
            {
                Id = "COMPLETIONIST",
                Name = "全実績解除",
                Description = "ゲーム内のロック済みでない実績はありません",
                EnglishName = "Completionist",
                EnglishDescription = "Unlock all achievements"
            };

            Assert.True(AchievementCompletionDetector.IsUnlockAllAchievement(achievement));
        }

        [Fact]
        public void IsUnlockAllAchievement_ReturnsFalseForOrdinaryAchievement()
        {
            var achievement = new AchievementInfo
            {
                Id = "FIRST_BLOOD",
                Name = "First Blood",
                Description = "Get your first kill",
                EnglishName = "First Blood",
                EnglishDescription = "Get your first kill"
            };

            Assert.False(AchievementCompletionDetector.IsUnlockAllAchievement(achievement));
        }

        [Fact]
        public void IsUnlockAllAchievement_ReturnsFalseForNull()
        {
            Assert.False(AchievementCompletionDetector.IsUnlockAllAchievement(null));
        }

        // ---- FindUnsafeCompletionists (completionist-protection guard core) ----

        private static AchievementInfo Ach(string id, bool achieved = false, int permission = 0, string? desc = null)
            => new AchievementInfo
            {
                Id = id,
                Name = id,
                EnglishName = id,
                Description = desc ?? id,
                EnglishDescription = desc ?? id,
                IsAchieved = achieved,
                Permission = permission
            };

        private static readonly System.Func<AchievementInfo, bool> ByAchievedState = a => a.IsAchieved;

        [Fact]
        public void FindUnsafeCompletionists_BlocksCompletionist_WhenOthersStillLocked()
        {
            var completionist = Ach("ALL", desc: "Unlock all achievements");
            var all = new[] { completionist, Ach("A"), Ach("B", achieved: true) };

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { completionist }, ByAchievedState, out int remaining);

            Assert.Single(blocked);
            Assert.Same(completionist, blocked[0]);
            Assert.Equal(1, remaining); // only "A" is still locked and unprotected
        }

        [Fact]
        public void FindUnsafeCompletionists_AllowsCompletionist_WhenAllOthersWillBeUnlocked()
        {
            var completionist = Ach("ALL", desc: "Unlock all achievements");
            var a = Ach("A");
            var b = Ach("B", achieved: true);
            var all = new[] { completionist, a, b };

            // Predicate: completionist and "A" are in the pending unlock batch; "B" already achieved.
            var batch = new System.Collections.Generic.HashSet<AchievementInfo> { completionist, a };
            System.Func<AchievementInfo, bool> willBeUnlocked = x => x.IsAchieved || batch.Contains(x);

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { completionist }, willBeUnlocked, out int remaining);

            Assert.Empty(blocked);
            Assert.Equal(0, remaining);
        }

        [Fact]
        public void FindUnsafeCompletionists_IgnoresProtectedLockedAchievements()
        {
            // Regression for the review finding: a protected-locked achievement can never be toggled,
            // so it must NOT keep the completionist permanently blocked.
            var completionist = Ach("ALL", desc: "Unlock all achievements");
            var protectedLocked = Ach("PROT", achieved: false, permission: 3);
            var all = new[] { completionist, protectedLocked, Ach("B", achieved: true) };

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { completionist }, ByAchievedState, out int remaining);

            Assert.Empty(blocked);
            Assert.Equal(0, remaining);
        }

        [Fact]
        public void FindUnsafeCompletionists_BlocksCompletionist_WhenAnotherIsBeingRelocked()
        {
            // Requirement: if the same batch re-locks an achievement (unlock -> lock), the
            // completionist must become non-writable even though everything else is unlocked.
            var completionist = Ach("ALL", desc: "Unlock all achievements");
            var relocked = Ach("B", achieved: true); // currently unlocked, being re-locked in this batch
            var all = new[] { completionist, relocked };

            // Store-style projected state: selected items toggle, others keep their state.
            var selected = new System.Collections.Generic.HashSet<AchievementInfo> { completionist, relocked };
            System.Func<AchievementInfo, bool> projected = x => selected.Contains(x) ? !x.IsAchieved : x.IsAchieved;

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { completionist }, projected, out int remaining);

            Assert.Single(blocked); // re-locked "B" projects to locked -> completionist blocked
            Assert.Equal(1, remaining);
        }

        [Fact]
        public void WillBeUnlockedAfterStore_CountsTickedRowsThatStoreSkipsAsLocked()
        {
            // "A" is ticked but waits for its timer, so Store leaves it out: it stays locked, and the
            // completionist must not be written yet.
            var completionist = Ach("ALL", desc: "Unlock all achievements");
            completionist.DesiredAchieved = true;
            var scheduled = Ach("A");
            scheduled.DesiredAchieved = true;
            var all = new[] { completionist, scheduled };
            var toWrite = new System.Collections.Generic.HashSet<AchievementInfo> { completionist };

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, toWrite, a => AchievementCompletionDetector.WillBeUnlockedAfterStore(a, toWrite), out int remaining);

            Assert.Same(completionist, Assert.Single(blocked));
            Assert.Equal(1, remaining);
        }

        [Theory]
        [InlineData(false, true, true, true)]   // being unlocked
        [InlineData(true, false, true, false)]  // being re-locked
        [InlineData(true, false, false, true)]  // unticked but not written
        [InlineData(true, true, false, true)]   // untouched
        public void WillBeUnlockedAfterStore_ProjectsRow(bool achieved, bool desired, bool written, bool expected)
        {
            var row = Ach("A", achieved);
            row.DesiredAchieved = desired;
            var toWrite = new System.Collections.Generic.HashSet<AchievementInfo>();
            if (written) toWrite.Add(row);

            Assert.Equal(expected, AchievementCompletionDetector.WillBeUnlockedAfterStore(row, toWrite));
        }

        [Fact]
        public void FindUnsafeCompletionists_IgnoresAlreadyAchievedCompletionist()
        {
            var completionist = Ach("ALL", achieved: true, desc: "Unlock all achievements");
            var all = new[] { completionist, Ach("A") };

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { completionist }, ByAchievedState, out int remaining);

            Assert.Empty(blocked);
            Assert.Equal(0, remaining);
        }

        [Fact]
        public void FindUnsafeCompletionists_IgnoresNonCompletionistCandidates()
        {
            var ordinary = Ach("A", desc: "Get your first kill");
            var all = new[] { ordinary, Ach("B") };

            var blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                all, new[] { ordinary }, ByAchievedState, out int remaining);

            Assert.Empty(blocked);
            Assert.Equal(0, remaining);
        }
    }
}
