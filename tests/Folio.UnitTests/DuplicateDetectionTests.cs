using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Organisation;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Folio.UnitTests;

public sealed class DuplicateDetectionTests : IDisposable
{
    private readonly string _tempRoot;

    public DuplicateDetectionTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("folio_dup_unit_").FullName;
    }

    [Fact]
    public async Task ComputeStreamSha256HexAsync_Known64Bytes_MatchesStandardDigest()
    {
        byte[] input = new byte[64];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (byte)(i * 3 + 1);
        }

        string expectedHex = Convert.ToHexStringLower(SHA256.HashData(input));
        using var stream = new MemoryStream(input, writable: false);

        string actualHex = await DuplicateDetectionService.ComputeStreamSha256HexAsync(stream, CancellationToken.None);

        Assert.Equal(expectedHex, actualHex);
        Assert.Equal(64, actualHex.Length);
    }

    [Fact]
    public async Task DetectDuplicatesAsync_FileModifiedBetweenScanAndHash_SkipsCleanlyWithoutCrash()
    {
        string mediaDir = Path.Join(_tempRoot, "UserPhotos");
        Directory.CreateDirectory(mediaDir);
        string dbPath = Path.Join(_tempRoot, "index.db");

        byte[] payload = Enumerable.Repeat((byte)0x42, 1024).ToArray();
        string fileA = Path.Join(mediaDir, "SecretCamera_A.bin");
        string fileB = Path.Join(mediaDir, "SecretCamera_B.bin");
        await File.WriteAllBytesAsync(fileA, payload);
        await File.WriteAllBytesAsync(fileB, payload);

        var logs = new ConcurrentQueue<string>();
        IRedactedLogger logger = new RedactedLogger(new DebugCapturingLogger(logs));
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

        var rootRepo = new RootFolderRepository(factory);
        var sessionRepo = new ScanSessionRepository(factory);
        var fileRepo = new ScannedFileRepository(factory);
        var dupRepo = new DuplicateGroupRepository(factory);

        RootFolder root = await rootRepo.AddOrEnableAsync(mediaDir, "UserPhotos", CancellationToken.None);
        var scanner = new FolderScannerService(sessionRepo, fileRepo, logger);
        ScanSession session = await scanner.ScanAsync(root, new ScanOptions(), progress: null, CancellationToken.None);

        // Mutate fileA on disk after scan so ByteSize no longer matches DB snapshot.
        await File.WriteAllBytesAsync(fileA, Enumerable.Repeat((byte)0x42, 1500).ToArray());

        var service = new DuplicateDetectionService(sessionRepo, rootRepo, fileRepo, dupRepo, logger);
        DuplicateSummary summary = await service.DetectDuplicatesAsync(session.Id, progress: null, CancellationToken.None);

        Assert.Equal(2, summary.TotalCandidatesInspected);
        Assert.Equal(1, summary.TotalHashesComputed);
        Assert.Equal(0, summary.TotalDuplicateGroups);
        Assert.Contains(summary.HashErrors, e => e.Reason == DuplicateHashErrorReason.SizeChangedSinceScan);
        Assert.All(logs, line => Assert.DoesNotContain("SecretCamera_A", line, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class DebugCapturingLogger(ConcurrentQueue<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            logs.Enqueue(formatter(state, exception));
        }
    }
}
