using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Folio.Security;

/// <summary>
/// Thread-safe local JSON-line logger sink storing sanitized logs strictly under %LOCALAPPDATA%\FOLIO\logs\ (Rules.md PRIV-05).
/// </summary>
public sealed class FileRedactedLogWriter : ILogger, IDisposable
{
    private readonly string _logDirectory;
    private readonly string _categoryName;
    private readonly object _syncLock = new();
    private StreamWriter? _writer;
    private string? _currentDateStamp;
    private bool _disposed;

    public FileRedactedLogWriter(string logDirectory, string categoryName = "FOLIO")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        _logDirectory = logDirectory;
        _categoryName = categoryName;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);

        string message = PathRedactor.Scrub(formatter(state, exception));
        string? safeException = exception is null
            ? null
            : string.Concat(exception.GetType().Name, ": ", PathRedactor.Scrub(exception.Message));

        var payload = new
        {
            ts = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            level = logLevel.ToString(),
            category = _categoryName,
            eventId = eventId.Id,
            message,
            exception = safeException
        };

        string line = JsonSerializer.Serialize(payload);
        string dateStamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            EnsureWriter(dateStamp);
            _writer?.WriteLine(line);
            _writer?.Flush();
        }
    }

    private void EnsureWriter(string dateStamp)
    {
        if (_writer is not null && string.Equals(_currentDateStamp, dateStamp, StringComparison.Ordinal))
        {
            return;
        }

        _writer?.Dispose();
        Directory.CreateDirectory(_logDirectory);
        string logFilePath = Path.Join(_logDirectory, string.Concat("folio-", dateStamp, ".log"));
        FileStream stream = new(logFilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        _writer = new StreamWriter(stream);
        _currentDateStamp = dateStamp;
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }
}
