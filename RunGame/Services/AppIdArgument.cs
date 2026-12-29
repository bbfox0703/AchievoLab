using System.Globalization;

namespace RunGame.Services
{
    /// <summary>
    /// Parses the Steam AppID given on the command line.
    /// </summary>
    public static class AppIdArgument
    {
        /// <summary>
        /// Accepts only what Steam can use as an AppID: a positive 32-bit number in plain digits.
        /// Anything wider would be cut down to a different game's id by the Steam calls.
        /// </summary>
        public static bool TryParse(string? argument, out long appId)
        {
            bool valid = uint.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id > 0;
            appId = valid ? id : 0;
            return valid;
        }
    }
}
