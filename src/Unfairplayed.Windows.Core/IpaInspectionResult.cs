namespace Unfairplayed.Windows.Core;

public sealed record IpaInspectionResult(
    string Path,
    string MainAppBundlePath,
    long SizeBytes,
    string Sha256);
