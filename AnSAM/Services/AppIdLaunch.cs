using System.Globalization;

namespace AnSAM.Services
{
    /// <summary>
    /// Input parsing and result text for "Launch by App ID".
    /// </summary>
    public static class AppIdLaunch
    {
        /// <summary>
        /// Parses an App ID typed by the user.
        /// </summary>
        /// <remarks>
        /// App IDs are held as int throughout the app, so larger values are rejected here
        /// instead of wrapping to a negative ID in a later cast.
        /// </remarks>
        public static bool TryParseAppId(string? input, out int appId)
        {
            return int.TryParse(input?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;
        }

        /// <summary>
        /// Describes the outcome for the status bar. Launching and saving succeed or fail independently.
        /// </summary>
        /// <param name="appId">The App ID that was entered.</param>
        /// <param name="launchFailure">Why the achievement manager did not start, or null when it did.</param>
        /// <param name="saved">The outcome of saving the App ID to usergames.xml.</param>
        /// <param name="steamInitialized">Whether Steam was available to check ownership.</param>
        public static string DescribeResult(int appId, string? launchFailure, AddUserGameResult saved, bool steamInitialized)
        {
            var ownership = saved switch
            {
                AddUserGameResult.Saved => "saved to usergames.xml",
                AddUserGameResult.OwnedButNotSaved => "owned, but could not be saved to usergames.xml",
                _ => steamInitialized ? "Steam says you don't own it" : "ownership not verified"
            };

            return launchFailure == null
                ? $"Launched App ID {appId} ({ownership})"
                : $"Could not launch App ID {appId}: {launchFailure} ({ownership})";
        }
    }
}
