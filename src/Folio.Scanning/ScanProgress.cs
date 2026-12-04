using System;
using Folio.Core;

namespace Folio.Scanning;

public sealed record ScanProgress(
    Guid SessionId,
    Guid RootFolderId,
    ScanSessionStatus Status,
    long DiscoveredCount,
    long ProcessedCount,
    long SkippedAccessCount,
    long SkippedSymlinkCount,
    TimeSpan Elapsed,
    string StageLabel);
