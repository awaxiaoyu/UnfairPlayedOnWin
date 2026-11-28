namespace UnfairPlayedOnWin.Core;

public sealed record CarrierBuildResult(
    string Path,
    string MainAppBundlePath,
    string EmbeddedAppName,
    int ReplicatedSinfPaths,
    long SizeBytes);
