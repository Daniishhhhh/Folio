using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Folio.Core;
using Microsoft.Extensions.Logging;

namespace Folio.Security;

/// <summary>
/// Wraps <see cref="ILogger"/> to enforce zero unredacted personal file paths at Information level or above (Rules.md PRIV-01, PRIV-02).
/// </summary>
public sealed partial class RedactedLogger : IRedactedLogger
{
    private readonly ILogger _innerLogger;

    [GeneratedRegex(@"\{([^}:,]+)(?:[^}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    [LoggerMessage(EventId = 1000, Level = LogLevel.Debug, Message = "{SanitizedMessage}")]
    private static partial void EmitDebug(ILogger logger, string sanitizedMessage);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "{SanitizedMessage}")]
    private static partial void EmitInfo(ILogger logger, string sanitizedMessage);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "{SanitizedMessage}")]
    private static partial void EmitWarning(ILogger logger, string sanitizedMessage);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error, Message = "{SanitizedMessage}")]
    private static partial void EmitError(ILogger logger, string sanitizedMessage);

    public RedactedLogger(ILogger innerLogger)
    {
        ArgumentNullException.ThrowIfNull(innerLogger);
        _innerLogger = innerLogger;
    }

    public void LogSafeDebug(string messageTemplate, params object?[] args)
    {
        if (!_innerLogger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        string rendered = RenderAndScrub(messageTemplate, exception: null, args);
        EmitDebug(_innerLogger, rendered);
    }

    public void LogSafeInfo(string messageTemplate, params object?[] args)
    {
        if (!_innerLogger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        string rendered = RenderAndScrub(messageTemplate, exception: null, args);
        EmitInfo(_innerLogger, rendered);
    }

    public void LogSafeWarning(string messageTemplate, params object?[] args)
    {
        if (!_innerLogger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        string rendered = RenderAndScrub(messageTemplate, exception: null, args);
        EmitWarning(_innerLogger, rendered);
    }

    public void LogSafeError(Exception? exception, string messageTemplate, params object?[] args)
    {
        if (!_innerLogger.IsEnabled(LogLevel.Error))
        {
            return;
        }

        string rendered = RenderAndScrub(messageTemplate, exception, args);
        EmitError(_innerLogger, rendered);
    }

    private static string RenderAndScrub(string messageTemplate, Exception? exception, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(messageTemplate);

        string safeTemplate = PathRedactor.Scrub(messageTemplate);
        object?[] safeArgs = ScrubArgs(args);

        int argIndex = 0;
        string formatted = PlaceholderRegex().Replace(safeTemplate, match =>
        {
            if (argIndex >= safeArgs.Length)
            {
                return match.Value;
            }

            object? value = safeArgs[argIndex++];
            return value is IFormattable formattable
                ? PathRedactor.Scrub(formattable.ToString(null, CultureInfo.InvariantCulture))
                : PathRedactor.Scrub(value?.ToString() ?? string.Empty);
        });

        string finalMessage = PathRedactor.Scrub(formatted);
        if (exception is null)
        {
            return finalMessage;
        }

        string safeExType = exception.GetType().Name;
        string safeExMsg = PathRedactor.Scrub(exception.Message);
        return string.Concat(finalMessage, " [Exception=", safeExType, ": ", safeExMsg, "]");
    }

    private static object?[] ScrubArgs(object?[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return [];
        }

        object?[] sanitized = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            sanitized[i] = args[i] switch
            {
                null => null,
                string s => PathRedactor.Scrub(s),
                Exception ex => string.Concat(ex.GetType().Name, ": ", PathRedactor.Scrub(ex.Message)),
                byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or bool or Guid or DateTimeOffset or DateTime or Enum => args[i],
                _ => PathRedactor.Scrub(args[i]!.ToString())
            };
        }

        return sanitized;
    }
}
