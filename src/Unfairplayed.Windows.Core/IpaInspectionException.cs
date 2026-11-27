namespace Unfairplayed.Windows.Core;

public sealed class IpaInspectionException(string message, Exception? innerException = null)
    : Exception(message, innerException);
