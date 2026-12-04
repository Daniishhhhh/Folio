using System;
using System.Collections.Generic;
using System.IO;
using Folio.Security;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Folio.UnitTests;

public sealed class RedactedLoggerTests
{
    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public void LogSafeInfo_RedactsWindowsPathAndPreservesNonPathMetadata()
    {
        CapturingLogger inner = new();
        RedactedLogger logger = new(inner);
        const string sensitivePath = @"C:\Users\Alice\Pictures\Vacation\IMG_2026.jpg";
        Guid fileId = Guid.NewGuid();

        logger.LogSafeInfo("Processed file {FileId} at {Path}", fileId, sensitivePath);

        Assert.Single(inner.Entries);
        (LogLevel level, string message) = inner.Entries[0];
        Assert.Equal(LogLevel.Information, level);
        Assert.Contains(PathRedactor.RedactedToken, message, StringComparison.Ordinal);
        Assert.Contains(fileId.ToString(), message, StringComparison.Ordinal);
        Assert.DoesNotContain(sensitivePath, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IMG_2026.jpg", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogSafeError_RedactsQuotedPathsWithSpacesAndUncPaths()
    {
        CapturingLogger inner = new();
        RedactedLogger logger = new(inner);
        InvalidOperationException ex = new(@"Access denied to 'C:\Users\Bob\Family Archive\secret shot.png' and \\nas\backup\vault.db");

        logger.LogSafeError(ex, "Scan failed on {Target}", @"\\?\D:\Personal Folder\doc.pdf");

        Assert.Single(inner.Entries);
        (LogLevel level, string message) = inner.Entries[0];
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains(PathRedactor.RedactedToken, message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bob", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Family Archive", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nas", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Personal", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FileRedactedLogWriter_WritesSanitizedLogLineToDisk()
    {
        string tempDir = Path.Join(Path.GetTempPath(), "FolioLogTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using (FileRedactedLogWriter writer = new(tempDir, "FOLIO.Test"))
            {
                RedactedLogger logger = new(writer);
                logger.LogSafeInfo("Skipped {Path}", @"C:\Users\PrivateUser\Documents\tax_2026.pdf");
            }

            string[] files = Directory.GetFiles(tempDir, "*.log");
            Assert.Single(files);
            string contents = File.ReadAllText(files[0]);
            Assert.Contains(PathRedactor.RedactedToken, contents, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateUser", contents, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("tax_2026.pdf", contents, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
