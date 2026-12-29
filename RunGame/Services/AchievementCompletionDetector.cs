using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// Detects "completionist" achievements — the meta achievement a game grants for
    /// unlocking every other achievement (e.g. "Unlock all achievements", "獲得所有成就",
    /// "取得所有獎盃"). Used by the completionist-protection guard so this achievement is
    /// not unlocked before all of the others are.
    /// </summary>
    /// <remarks>
    /// An achievement for finishing one category ("Earn all Card-related achievements") must stay
    /// unmatched, or the guard would withhold it until the entire game is done. Wording that is
    /// merely unfamiliar counts as a completionist: a false match only delays an unlock, while a
    /// missed one lets through an unlock that cannot be undone. Both the localized (<see cref="AchievementInfo.Name"/>,
    /// <see cref="AchievementInfo.Description"/>) and the always-populated English
    /// (<see cref="AchievementInfo.EnglishName"/>, <see cref="AchievementInfo.EnglishDescription"/>)
    /// fields are checked, so the achievement is still recognized regardless of the currently
    /// selected display language.
    /// </remarks>
    public static partial class AchievementCompletionDetector
    {
        // ---- English ----

        private const string EnAll = @"(?:all|(?:each\s+and\s+)?every|100\s?%)\s+";

        // Words that still leave the phrase meaning "every achievement".
        private const string EnFiller =
            @"(?:(?:of|the|this|single|others?|remaining|available|possible|obtainable|existing|previous|base|main|" +
            @"vanilla|original|steam|in-game|game(?:['’]s)?|non-?\s?dlc)\s+)";

        // A game title between "all" and "achievements" ("Obtained all Death Stranding achievements").
        // Titles are recognised by capitalisation, so "all heroic achievements" is not one, and must
        // not follow an article: "all the Crazy Pumpkin Week achievements" names an in-game event.
        private const string EnTitleWord =
            @"(?-i:(?!\S*-(?:related|themed|based|specific)\b)[\p{Lu}\d]\S*(?<![.!?;,])\s+)";
        private const string EnTitle =
            @"(?:of\s+(?!the\b))?(?:(?:other|remaining|available)\s+)?" +
            @"(?!of\b|(?:story|combat|campaign|online)\s+achievements?\b)" +
            EnTitleWord + @"(?:" + EnTitleWord + @"|(?-i:of|the|and|to|in|for|a|an|on|vs\.?|&|-|–|:)\s+){0,7}" +
            @"(?<!\b(?:and|or|&|mode|difficulty|dlc|event|festival|week|season|expansion|multiplayer|co-?op|" +
            @"gold|silver|bronze|hidden|secret)\s+)" + EnFiller + @"{0,4}";

        // Rejects a phrase clearly narrowed to one part of the game ("... for the killing of the
        // boss", "... in the dungeon", "... in Chapter 3"). A capitalised word is taken for the game's
        // title, so "... for Hollow Knight" and "... in World of Goo" still match.
        private const string EnNotNarrowed =
            @"(?!\s+(?:(?:for|on|during|of|from|in)\s+(?!" + EnWholeGame + @")(?:(?-i:(?:the|this|each|every|any)\s+[a-z])|" +
            @"(?-i:" + EnArea + @")\b|" + EnArea + @"\s+(?:\d|[ivx]+\b|one\b|two\b|three\b|four\b|five\b))" +
            @"|(?:related|associated|tied|linked)\b))";
        private const string EnArea =
            @"(?:chapter|world|act|level|stage|area|zone|region|episode|season|part|mission|quest|mode|map|new\s+game)";
        private const string EnWholeGame =
            @"(?:(?:the|this)\s+)?(?:(?:base|main|full|entire|whole|original|current|core)\s+)*" +
            @"(?:game|steam|title|list|collection|version|completion)\b";

        private const string EnCount = @"(?:\d+\s+)";

        private const string EnAchievements =
            @"(?:(?:" + EnFiller + @"|" + EnCount + @"){0,6}|" + EnTitle + @")achievements?\b" + EnNotNarrowed;

        // PlayStation-style ports reuse the trophy wording. A counted "all 30 trophies" is handled by
        // EnglishLooseRegex, because it depends on the verb.
        private const string EnTrophies = EnFiller + @"{0,6}troph(?:y|ies)\b" + EnNotNarrowed;

        [GeneratedRegex(
            @"\b(?:unlock(?:s|ed|ing)?|earn(?:s|ed|ing)?|obtain(?:s|ed|ing)?|collect(?:s|ed|ing)?|" +
            @"acquir(?:es?|ed|ing)|gain(?:s|ed|ing)?|gather(?:s|ed|ing)?|achiev(?:es?|ed|ing)|" +
            @"attain(?:s|ed|ing)?|receiv(?:es?|ed|ing)|gets?|got|gotten|getting)\s+" +
            EnAll + @"(?:" + EnAchievements + @"|" + EnTrophies + @")",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex EnglishRegex();

        // Anything else within three words of the noun, unless a word names a category.
        private const string EnAnyWords =
            @"(?:(?!\S*-(?:related|themed|based|specific)\b|" +
            @"(?:and|or|&|dlc|hidden|secret|events?|festival|week|day|season(?:al)?|heroic|story|combat|campaign|" +
            @"online|multiplayer|co-?op|expansion|gold|silver|bronze|mode|difficulty|chapter|quest|mission)\b)" +
            @"\S+(?<![.!?;,])\s+){0,3}";

        [GeneratedRegex(
            @"\b(?:unlock(?:s|ed|ing)?|earn(?:s|ed|ing)?|obtain(?:s|ed|ing)?|acquir(?:es?|ed|ing)|" +
            @"achiev(?:es?|ed|ing)|attain(?:s|ed|ing)?|receiv(?:es?|ed|ing))\s+" +
            EnAll + @"(?:of\s+(?:the\s+)?)?" + EnAnyWords + @"(?:achievements?|troph(?:y|ies))\b" + EnNotNarrowed +
            // Counted or qualified trophies that are "collected" are usually items inside the game.
            @"|\bcollect(?:s|ed|ing)?\s+" +
            EnAll + @"(?:of\s+(?:the\s+)?)?" + EnAnyWords + @"achievements?\b" + EnNotNarrowed,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex EnglishLooseRegex();

        // "Complete" and "clear" are also used for ordinary categories, so only filler words may
        // stand between them and the noun.
        [GeneratedRegex(
            @"\b(?:complet(?:es?|ed|ing)|clear(?:s|ed|ing)?|finish(?:es|ed|ing)?|accomplish(?:es|ed|ing)?)\s+" +
            EnAll + @"(?:" + EnFiller + @"|" + EnCount + @"){0,6}achievements?\b" + EnNotNarrowed +
            @"|\b(?:complet(?:es?|ed|ing)|clear(?:s|ed|ing)?)\s+" + EnAll + EnTrophies,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex EnglishCompleteRegex();

        // Passive form: "All achievements have been unlocked." "10 coins for every achievement
        // earned" is a reward rate, not a completionist.
        [GeneratedRegex(
            @"\b(?:all|(?<!\bfor\s+)every)\s+(?:" + EnAchievements + @"|" + EnTrophies + @")\s+" +
            @"(?:(?:have|has)\s+been\s+|were\s+|are\s+)?" +
            @"(?:unlocked|obtained|earned|acquired|collected|completed?|cleared|achieved|gained)\b" + EnNotNarrowed,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex EnglishPassiveRegex();

        // ---- Chinese / Japanese / Korean ----

        // A bare 全 must start its word. "安全成就" and "完全成就" are about safety and completeness.
        private const string CjkBareAll =
            @"(?<=^|[^\p{IsCJKUnifiedIdeographs}]|解[鎖锁除]|[達达完]成|[獲获取]得|了|[遊游][戲戏]|本[編篇])全";

        // A quoted or Latin-script game title, but not a Latin-script category such as "DLC成就".
        private const string CjkTitle =
            @"(?:[《『「][^《》『』「」]{1,60}[》』」]|" +
            @"(?!(?:DLC|BOSS|PVP|PVE|NPC|VR)(?![A-Za-z]))[A-Za-z][A-Za-z0-9\s™®:'’&.\-]{0,60})";

        private const string ZhNoun = @"(?:成就|[實实実][績绩]|[獎奖奬][盃杯])";

        [GeneratedRegex(
            // "達成目錄中的所有成就" and "完成所有成就目錄" are about an in-game checklist.
            @"(?<!目[錄录][中內内裡里]?的?)(?:所有|全部|每[個个項项]|" + CjkBareAll + @")" +
            @"(?:\s|的|其[他它餘余]|剩[餘余下]|已有|可用|主?[遊游][戲戏][中內内]?|本[體体篇]|基[本礎础]|非\s?DLC){0,6}" +
            @"(?:" + CjkTitle + @"\s*的?\s*)?" + ZhNoun + @"(?!\s*(?:目[錄录]|點|点|獎勵|奖励|以外|之外))" +
            @"|(?<=^|[^\p{L}]|[遊游][戲戏]|[將将把])" + ZhNoun +
            @"已?(?:全部?|都)已?(?:[達达完]成|解[鎖锁除]|[獲获取]得|收集)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ChineseRegex();

        private const string JaNoun = @"(?:実績|アチーブメント|トロフィー)";

        [GeneratedRegex(
            @"(?:(?:すべて|全て|全部|あらゆる)の|(?<![安完])全)" +
            @"(?:\s|(?:他|ほか|残り|本編|ゲーム[内中]?)の|その){0,4}(?:" + CjkTitle + @"\s*の?\s*)?" +
            JaNoun + @"(?!\s*(?:以外|ポイント|目録|リスト))" +
            // "実績をすべて獲得した", "実績コンプリート"
            @"|(?<=^|[^\p{L}]|(?:他|ほか|残り|本編|ゲーム|[A-Za-z0-9™®』」》])の)(?<!DLCの)" + JaNoun +
            @"\s*を?\s*(?:すべて|全て|全部|コンプ)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex JapaneseRegex();

        private const string KoNoun = @"(?:도전\s?과제|업적|트로피)";

        [GeneratedRegex(
            @"모든\s+(?:(?:다른|남은|게임|기본\s+게임|비\s?DLC)\s+)*" + KoNoun + @"(?!\s*(?:목록|포인트))" +
            // "업적을 모두 달성", "도전 과제를 전부 획득했다"
            @"|(?<=^|[.!(/]\s*|[A-Za-z0-9™®]의?\s+|(?:본편|게임)의?\s+|다른\s+)" + KoNoun + @"[을를]?\s*(?:모두|전부)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex KoreanRegex();

        /// <summary>
        /// Returns <c>true</c> when the achievement appears to be a game's "unlock everything"
        /// meta achievement, based on its localized or English name/description.
        /// </summary>
        public static bool IsUnlockAllAchievement(AchievementInfo? achievement)
        {
            if (achievement is null) return false;

            return IsUnlockAllText(achievement.EnglishDescription)
                || IsUnlockAllText(achievement.Description)
                || IsUnlockAllText(achievement.EnglishName)
                || IsUnlockAllText(achievement.Name);
        }

        /// <summary>
        /// Returns <c>true</c> when the supplied text describes unlocking every achievement
        /// (or every trophy) in a game.
        /// </summary>
        public static bool IsUnlockAllText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            return EnglishRegex().IsMatch(text)
                || EnglishLooseRegex().IsMatch(text)
                || EnglishCompleteRegex().IsMatch(text)
                || EnglishPassiveRegex().IsMatch(text)
                || ChineseRegex().IsMatch(text)
                || JapaneseRegex().IsMatch(text)
                || KoreanRegex().IsMatch(text);
        }

        /// <summary>
        /// Returns whether <paramref name="achievement"/> will be unlocked once Store has written
        /// <paramref name="toWrite"/>: rows being written end up in their ticked state, every other
        /// row — including ticked ones Store skips, such as those waiting for a timer — keeps the
        /// state Steam holds now.
        /// </summary>
        /// <param name="achievement">The achievement to project.</param>
        /// <param name="toWrite">The achievements this Store will actually write.</param>
        public static bool WillBeUnlockedAfterStore(
            AchievementInfo achievement, IReadOnlySet<AchievementInfo> toWrite)
            => toWrite.Contains(achievement) ? achievement.DesiredAchieved : achievement.IsAchieved;

        /// <summary>
        /// From <paramref name="candidates"/>, returns the completionist ("unlock every achievement")
        /// achievements that are NOT yet safe to unlock — i.e. at least one other achievement would
        /// still be locked after the pending operation. Used by the completionist-protection guard.
        /// </summary>
        /// <param name="allAchievements">Every achievement in the game (the full set to check completion against).</param>
        /// <param name="candidates">The achievements about to be unlocked/scheduled.</param>
        /// <param name="willBeUnlocked">Predicate reporting whether a given achievement will end up unlocked.</param>
        /// <param name="maxRemainingLocked">Outputs the largest "still locked" count across the blocked completionists.</param>
        /// <remarks>
        /// Protected achievements are excluded from the "still locked" count: the tool can never toggle
        /// them, so a protected-and-locked achievement must not make the completionist permanently
        /// unreachable. A candidate that is already achieved is never considered.
        /// </remarks>
        public static List<AchievementInfo> FindUnsafeCompletionists(
            IEnumerable<AchievementInfo> allAchievements,
            IEnumerable<AchievementInfo> candidates,
            Func<AchievementInfo, bool> willBeUnlocked,
            out int maxRemainingLocked)
        {
            var allList = allAchievements as IReadOnlyList<AchievementInfo> ?? allAchievements.ToList();
            var result = new List<AchievementInfo>();
            int maxRemaining = 0;

            foreach (var candidate in candidates.Where(a => !a.IsAchieved && IsUnlockAllAchievement(a)))
            {
                int remaining = 0;
                foreach (var other in allList)
                {
                    if (ReferenceEquals(other, candidate)) continue;
                    if (other.IsProtected) continue; // cannot be toggled by the tool
                    if (!willBeUnlocked(other)) remaining++;
                }

                if (remaining > 0)
                {
                    result.Add(candidate);
                    if (remaining > maxRemaining) maxRemaining = remaining;
                }
            }

            maxRemainingLocked = maxRemaining;
            return result;
        }
    }
}
