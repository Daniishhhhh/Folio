namespace Folio.Core;

public enum ScanSessionStatus
{
    Running,
    Completed,
    Cancelled,
    Failed
}

public enum MediaKind
{
    Photo,
    Video,
    Document,
    Miscellaneous,
    Unreadable
}

public enum FileScanStatus
{
    Discovered,
    Inspected,
    SkippedPermission,
    SkippedReparsePoint,
    Failed
}

public enum MediaCategory
{
    Screenshots,
    NightAndMood,
    GoldenHour,
    SkyAndSea,
    PortraitShots,
    EverydayPhotos,
    QuickClips,
    BRoll,
    LongTakes,
    Documents,
    Miscellaneous,
    ReviewRequired
}

public enum OrganisationMode
{
    Copy,
    Move
}

public enum BatchStatus
{
    Draft,
    PreFlightValidated,
    Approved,
    Executing,
    Completed,
    PartialFailure,
    Failed,
    UndoPlanned,
    Undoing,
    Undone,
    UndoFailed
}

public enum JournalEntryStatus
{
    Planned,
    InProgress,
    Verified,
    Failed,
    RolledBack,
    UndoFailed
}

public enum JournalUndoStatus
{
    Pending,
    Undone,
    UndoSkippedModified,
    UndoSkippedConflict,
    UndoFailed
}

public enum PathGuardError
{
    None,
    InvalidInput,
    NotFound,
    AccessDenied,
    PathTooLong,
    ReparsePointBlocked,
    OutsideAuthorisedRoots,
    OsFailure
}

public enum DetectedType
{
    Jpeg,
    Png,
    Gif,
    WebP,
    Heic,
    Avif,
    Mp4,
    Mov,
    Avi,
    Mkv,
    Pdf,
    Zip,
    SevenZip,
    Rar,
    Bmp,
    Unknown,
    Unreadable
}

public enum VideoCategory
{
    QuickClip,
    BRoll,
    LongTake,
    ReviewRequired
}
