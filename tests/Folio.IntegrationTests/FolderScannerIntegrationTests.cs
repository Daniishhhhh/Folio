using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Scanning;
using Folio.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Folio.IntegrationTests;

public sealed class FolderScannerIntegrationTests
{
    private sealed class CapturingSink : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task ScanAsync_IndexesNormalFiles_SkipsExclusionsAndNtfsJunction_AndRedactsAllLogs()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "FolioScanTest_" + Guid.NewGuid().ToString("N"));
        string dbDir = Path.Join(baseDir, "AppData");
        string rootDir = Path.Join(baseDir, "UserPhotos");
        string outsideDir = Path.Join(baseDir, "OutsideSensitive");
        string junctionPath = Path.Join(rootDir, "ExternalLink");

        try
        {
            Directory.CreateDirectory(Path.Join(rootDir, "Vacation2026"));
            Directory.CreateDirectory(Path.Join(rootDir, ".git"));
            Directory.CreateDirectory(Path.Join(rootDir, "node_modules", "pkg"));
            Directory.CreateDirectory(outsideDir);

            File.WriteAllBytes(Path.Join(rootDir, "cover.jpg"), [0xFF, 0xD8, 0xFF]);
            File.WriteAllBytes(Path.Join(rootDir, "Vacation2026", "clip.mp4"), [0x00, 0x00, 0x00, 0x18]);
            File.WriteAllText(Path.Join(rootDir, ".git", "config"), "ignored");
            File.WriteAllText(Path.Join(rootDir, "node_modules", "pkg", "index.js"), "ignored");
            File.WriteAllText(Path.Join(outsideDir, "secret.txt"), "must not be scanned");

            RunCommand("cmd.exe", ["/c", "mklink", "/J", junctionPath, outsideDir]);

            CapturingSink logSink = new();
            RedactedLogger logger = new(logSink);

            SqliteConnectionFactory factory = new(Path.Join(dbDir, "index.db"));
            DatabaseMigrator migrator = new(factory, logger);
            await migrator.InitializeAndMigrateAsync(CancellationToken.None);

            RootFolderRepository rootRepo = new(factory);
            ScanSessionRepository sessionRepo = new(factory);
            ScannedFileRepository fileRepo = new(factory);

            PathGuard guard = new([]);
            Assert.True(guard.TryInspectRootCandidate(rootDir, allowReparsePoints: false, out PathGuardResult rootResult));
            RootFolder root = await rootRepo.AddOrEnableAsync(rootResult.CanonicalPath!, "UserPhotos", CancellationToken.None);

            FolderScannerService scanner = new(sessionRepo, fileRepo, logger);
            List<ScanProgress> updates = [];
            Progress<ScanProgress> progress = new(p => updates.Add(p));

            ScanSession session = await scanner.ScanAsync(root, new ScanOptions(), progress, CancellationToken.None);

            Assert.Equal(ScanSessionStatus.Completed, session.Status);
            Assert.Equal(2L, session.ProcessedCount);
            Assert.True(session.SkippedSymlinkCount >= 1L);

            IReadOnlyList<ScannedFile> persisted = await fileRepo.GetRecentAsync(10, CancellationToken.None);
            Assert.Equal(2, persisted.Count);
            Assert.All(persisted, f => Assert.Equal("UNINSPECTED", f.SignatureFormat));
            Assert.DoesNotContain(persisted, f => f.FileName.Equals("secret.txt", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(persisted, f => f.FileName.Equals("config", StringComparison.OrdinalIgnoreCase));

            // Confirm zero raw personal paths leaked into INFO+ log lines
            Assert.NotEmpty(logSink.Messages);
            foreach (string msg in logSink.Messages)
            {
                Assert.DoesNotContain("UserPhotos", msg, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Vacation2026", msg, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("OutsideSensitive", msg, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath, recursive: false);
            }

            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ScanAsync_SkipsAccessDeniedDirectoryWithoutAbortingSiblings()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "FolioAclTest_" + Guid.NewGuid().ToString("N"));
        string dbDir = Path.Join(baseDir, "AppData");
        string rootDir = Path.Join(baseDir, "Root");
        string deniedDir = Path.Join(rootDir, "LockedSubfolder");
        string allowedDir = Path.Join(rootDir, "AllowedSubfolder");
        string currentUser = Environment.UserName;

        try
        {
            Directory.CreateDirectory(deniedDir);
            Directory.CreateDirectory(allowedDir);
            File.WriteAllText(Path.Join(deniedDir, "hidden.txt"), "locked");
            File.WriteAllText(Path.Join(allowedDir, "visible.txt"), "accessible");

            RunCommand("icacls.exe", [deniedDir, "/deny", $"{currentUser}:(OI)(CI)R"]);

            RedactedLogger logger = new(new CapturingSink());
            SqliteConnectionFactory factory = new(Path.Join(dbDir, "index.db"));
            await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

            RootFolderRepository rootRepo = new(factory);
            ScanSessionRepository sessionRepo = new(factory);
            ScannedFileRepository fileRepo = new(factory);

            PathGuard guard = new([]);
            Assert.True(guard.TryInspectRootCandidate(rootDir, allowReparsePoints: false, out PathGuardResult rootResult));
            RootFolder root = await rootRepo.AddOrEnableAsync(rootResult.CanonicalPath!, "Root", CancellationToken.None);

            FolderScannerService scanner = new(sessionRepo, fileRepo, logger);
            ScanSession session = await scanner.ScanAsync(root, new ScanOptions(), null, CancellationToken.None);

            Assert.Equal(ScanSessionStatus.Completed, session.Status);
            Assert.Equal(1L, session.ProcessedCount);
            Assert.True(session.SkippedAccessCount >= 1L);

            IReadOnlyList<ScannedFile> files = await fileRepo.GetRecentAsync(10, CancellationToken.None);
            Assert.Single(files);
            Assert.Equal("visible.txt", files[0].FileName);
        }
        finally
        {
            if (Directory.Exists(deniedDir))
            {
                RunCommand("icacls.exe", [deniedDir, "/remove:d", currentUser], ignoreExitCode: true);
            }

            SqliteConnection.ClearAllPools();
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ScanAsync_CancelsCleanlyAndPersistsCancelledSession()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "FolioCancelTest_" + Guid.NewGuid().ToString("N"));
        string dbDir = Path.Join(baseDir, "AppData");
        string rootDir = Path.Join(baseDir, "LargeTree");

        try
        {
            Directory.CreateDirectory(rootDir);
            for (int d = 0; d < 10; d++)
            {
                string sub = Path.Join(rootDir, $"dir_{d:D2}");
                Directory.CreateDirectory(sub);
                for (int f = 0; f < 40; f++)
                {
                    File.WriteAllBytes(Path.Join(sub, $"file_{f:D2}.dat"), [1, 2]);
                }
            }

            RedactedLogger logger = new(new CapturingSink());
            SqliteConnectionFactory factory = new(Path.Join(dbDir, "index.db"));
            await new DatabaseMigrator(factory, logger).InitializeAndMigrateAsync(CancellationToken.None);

            RootFolderRepository rootRepo = new(factory);
            ScanSessionRepository sessionRepo = new(factory);
            ScannedFileRepository fileRepo = new(factory);

            PathGuard guard = new([]);
            Assert.True(guard.TryInspectRootCandidate(rootDir, allowReparsePoints: false, out PathGuardResult rootResult));
            RootFolder root = await rootRepo.AddOrEnableAsync(rootResult.CanonicalPath!, "LargeTree", CancellationToken.None);

            using CancellationTokenSource cts = new();
            FolderScannerService scanner = new(sessionRepo, fileRepo, logger);

            ScanOptions options = new()
            {
                PersistBatchSize = 20,
                ProgressThrottleInterval = TimeSpan.Zero,
                ProgressThrottleItemStep = 10
            };

            IProgress<ScanProgress> cancellingProgress = new Progress<ScanProgress>(p =>
            {
                if (p.ProcessedCount >= 20)
                {
                    cts.Cancel();
                }
            });

            Stopwatch cancelWatch = Stopwatch.StartNew();
            ScanSession session = await scanner.ScanAsync(root, options, cancellingProgress, cts.Token);
            cancelWatch.Stop();

            Assert.Equal(ScanSessionStatus.Cancelled, session.Status);
            Assert.True(cancelWatch.Elapsed < TimeSpan.FromSeconds(5));

            ScanSession? latest = await sessionRepo.GetLatestAsync(CancellationToken.None);
            Assert.NotNull(latest);
            Assert.Equal(ScanSessionStatus.Cancelled, latest!.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }

    private static void RunCommand(string fileName, string[] args, bool ignoreExitCode = false)
    {
        ProcessStartInfo psi = new()
        {
            FileName = fileName,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        Assert.NotNull(proc);
        proc!.WaitForExit(10_000);
        if (!ignoreExitCode)
        {
            Assert.Equal(0, proc.ExitCode);
        }
    }
}
