namespace UnfairPlayedOnWin.Core;

public sealed record IpaInspectionResult(
    string Path,
    string MainAppBundlePath,
    long SizeBytes,
    string Sha256);
