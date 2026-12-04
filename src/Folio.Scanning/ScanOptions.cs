using System;
using System.Collections.Generic;

namespace Folio.Scanning;

/// <summary>
/// Configuration options for <see cref="FolderScannerService"/> (Rules.md SEC-01, UI-04).
/// </summary>
public sealed class ScanOptions
{
    public static IReadOnlySet<string> DefaultExcludedDirectoryNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "$SysReset",
        "Recovery",
        ".git",
        "node_modules"
    };

    public IReadOnlySet<string> ExcludedDirectoryNames { get; init; } = DefaultExcludedDirectoryNames;

    public bool FollowReparsePoints { get; init; }

    public int PersistBatchSize { get; init; } = 250;

    public TimeSpan ProgressThrottleInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public int ProgressThrottleItemStep { get; init; } = 50;
}
