-- FOLIO Initial Schema (Version 1)
-- Aligns strictly with Architecture.md §5 and Rules.md DATA-06.

CREATE TABLE IF NOT EXISTS SchemaVersion (
    Version INTEGER PRIMARY KEY,
    AppliedAtUtc TEXT NOT NULL,
    Description TEXT NOT NULL
) STRICT;

CREATE TABLE IF NOT EXISTS RootFolder (
    Id TEXT PRIMARY KEY,
    CanonicalPath TEXT NOT NULL UNIQUE,
    DisplayName TEXT NOT NULL,
    IsEnabled INTEGER NOT NULL CHECK (IsEnabled IN (0, 1)),
    AddedAtUtc TEXT NOT NULL
) STRICT;

CREATE TABLE IF NOT EXISTS ScanSession (
    Id TEXT PRIMARY KEY,
    RootFolderId TEXT NOT NULL,
    Status TEXT NOT NULL,
    DiscoveredCount INTEGER NOT NULL,
    ProcessedCount INTEGER NOT NULL,
    SkippedAccessCount INTEGER NOT NULL,
    SkippedSymlinkCount INTEGER NOT NULL,
    StartedAtUtc TEXT NOT NULL,
    CompletedAtUtc TEXT,
    FOREIGN KEY (RootFolderId) REFERENCES RootFolder(Id) ON DELETE CASCADE
) STRICT;

CREATE TABLE IF NOT EXISTS DuplicateGroup (
    Id TEXT PRIMARY KEY,
    Sha256Hex TEXT NOT NULL,
    ByteSize INTEGER NOT NULL,
    FileCount INTEGER NOT NULL CHECK (FileCount >= 2),
    PrimaryFileId TEXT NOT NULL,
    CreatedAtUtc TEXT NOT NULL,
    UNIQUE (Sha256Hex, ByteSize)
) STRICT;

CREATE TABLE IF NOT EXISTS ScannedFile (
    Id TEXT PRIMARY KEY,
    ScanSessionId TEXT NOT NULL,
    RootFolderId TEXT NOT NULL,
    CanonicalPath TEXT NOT NULL,
    RelativePath TEXT NOT NULL,
    FileName TEXT NOT NULL,
    Extension TEXT NOT NULL,
    DetectedMediaKind TEXT NOT NULL,
    SignatureFormat TEXT NOT NULL,
    ExtensionMismatch INTEGER NOT NULL CHECK (ExtensionMismatch IN (0, 1)),
    ByteSize INTEGER NOT NULL CHECK (ByteSize >= 0),
    CreatedUtc TEXT NOT NULL,
    ModifiedUtc TEXT NOT NULL,
    VolumeSerialNumber INTEGER NOT NULL,
    FileIndex INTEGER NOT NULL,
    Sha256Hex TEXT,
    DuplicateGroupId TEXT,
    DurationSeconds REAL,
    ThumbnailKey TEXT,
    ExifSummaryJson TEXT,
    ScanStatus TEXT NOT NULL,
    ErrorCode TEXT,
    DiscoveredAtUtc TEXT NOT NULL,
    UNIQUE (RootFolderId, CanonicalPath),
    FOREIGN KEY (ScanSessionId) REFERENCES ScanSession(Id) ON DELETE CASCADE,
    FOREIGN KEY (RootFolderId) REFERENCES RootFolder(Id) ON DELETE CASCADE,
    FOREIGN KEY (DuplicateGroupId) REFERENCES DuplicateGroup(Id) ON DELETE SET NULL
) STRICT;

CREATE TABLE IF NOT EXISTS ClassificationResult (
    Id TEXT PRIMARY KEY,
    ScannedFileId TEXT NOT NULL UNIQUE,
    ModelId TEXT NOT NULL,
    ModelVersion TEXT NOT NULL,
    ModelSha256 TEXT NOT NULL,
    PredictedCategory TEXT NOT NULL,
    ConfidenceScore REAL NOT NULL,
    IsLowConfidence INTEGER NOT NULL CHECK (IsLowConfidence IN (0, 1)),
    ConfidenceThreshold REAL NOT NULL,
    ExplanationSummary TEXT NOT NULL,
    TopCandidatesJson TEXT NOT NULL,
    SignalBreakdownJson TEXT NOT NULL,
    UserOverrideCategory TEXT,
    ClassifiedAtUtc TEXT NOT NULL,
    FOREIGN KEY (ScannedFileId) REFERENCES ScannedFile(Id) ON DELETE CASCADE
) STRICT;

CREATE TABLE IF NOT EXISTS OrganisationBatch (
    Id TEXT PRIMARY KEY,
    Mode TEXT NOT NULL,
    DestinationRootCanonicalPath TEXT NOT NULL,
    Status TEXT NOT NULL,
    PlannedFileCount INTEGER NOT NULL,
    CompletedFileCount INTEGER NOT NULL,
    FailedFileCount INTEGER NOT NULL,
    TotalPlannedBytes INTEGER NOT NULL,
    CreatedAtUtc TEXT NOT NULL,
    ApprovedAtUtc TEXT,
    CompletedAtUtc TEXT,
    UndoneAtUtc TEXT
) STRICT;

CREATE TABLE IF NOT EXISTS JournalEntry (
    Id TEXT PRIMARY KEY,
    BatchId TEXT NOT NULL,
    ScannedFileId TEXT NOT NULL,
    OperationType TEXT NOT NULL,
    SourceCanonicalPath TEXT NOT NULL,
    SourceVolumeSerialNumber INTEGER NOT NULL,
    SourceFileIndex INTEGER NOT NULL,
    SourceSha256Hex TEXT NOT NULL,
    SourceByteSize INTEGER NOT NULL,
    PlannedDestCanonicalPath TEXT NOT NULL,
    ActualDestCanonicalPath TEXT,
    CollisionRenamed INTEGER NOT NULL CHECK (CollisionRenamed IN (0, 1)),
    Status TEXT NOT NULL,
    ErrorCode TEXT,
    UpdatedAtUtc TEXT NOT NULL,
    FOREIGN KEY (BatchId) REFERENCES OrganisationBatch(Id) ON DELETE CASCADE,
    FOREIGN KEY (ScannedFileId) REFERENCES ScannedFile(Id)
) STRICT;

CREATE INDEX IF NOT EXISTS idx_scansession_root ON ScanSession(RootFolderId, StartedAtUtc);
CREATE INDEX IF NOT EXISTS idx_scannedfile_session ON ScannedFile(ScanSessionId);
CREATE INDEX IF NOT EXISTS idx_scannedfile_bytesize ON ScannedFile(ByteSize);
CREATE INDEX IF NOT EXISTS idx_scannedfile_sha256 ON ScannedFile(Sha256Hex);
CREATE INDEX IF NOT EXISTS idx_journal_batch ON JournalEntry(BatchId, Status);
