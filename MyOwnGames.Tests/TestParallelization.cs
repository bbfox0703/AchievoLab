using Xunit;

// SteamApiService keeps its 429 block in process-wide static state. Classes running side by side
// could trip it for each other after their constructors had cleared it, depending on scheduling.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
