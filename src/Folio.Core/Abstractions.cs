using System;

namespace Folio.Core;

public interface IPathGuard
{
    bool TryResolveSafe(string rawPath, out string canonicalPath);

    bool TryResolveSafe(string rawPath, bool allowReparsePoints, out PathGuardResult result);

    bool TryInspectRootCandidate(string rawRootPath, bool allowReparsePoints, out PathGuardResult result);
}

public interface IRedactedLogger
{
    void LogSafeDebug(string messageTemplate, params object?[] args);

    void LogSafeInfo(string messageTemplate, params object?[] args);

    void LogSafeWarning(string messageTemplate, params object?[] args);

    void LogSafeError(Exception? exception, string messageTemplate, params object?[] args);
}
