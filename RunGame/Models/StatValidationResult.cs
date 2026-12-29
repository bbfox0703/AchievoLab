namespace RunGame.Models
{
    /// <summary>
    /// Why a statistic's edited value cannot be stored.
    /// </summary>
    public enum StatValidationError
    {
        /// <summary>The value may be stored.</summary>
        None,

        /// <summary>The stat is protected by the game developer.</summary>
        Protected,

        /// <summary>The stat is an average-rate stat, which this tool only displays.</summary>
        ReadOnly,

        /// <summary>The stat may only grow and the new value is lower.</summary>
        DecreaseNotAllowed,

        /// <summary>The new value is outside the stat's minimum/maximum.</summary>
        OutOfRange,

        /// <summary>The new value differs from the original by more than the allowed step.</summary>
        ChangeTooLarge,

        /// <summary>The stat is of a kind that cannot be written.</summary>
        Unsupported,
    }

    /// <summary>
    /// Outcome of checking a statistic against its schema constraints.
    /// </summary>
    /// <param name="Error">The violated constraint, or <see cref="StatValidationError.None"/>.</param>
    /// <param name="Message">Text to show the user; empty when valid.</param>
    public readonly record struct StatValidationResult(StatValidationError Error, string Message)
    {
        /// <summary>The result for a value that may be stored.</summary>
        public static readonly StatValidationResult Valid = new(StatValidationError.None, string.Empty);

        /// <summary>Gets a value indicating whether the value may be stored.</summary>
        public bool IsValid => Error == StatValidationError.None;
    }
}
