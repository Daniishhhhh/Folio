-- FOLIO Sprint 4 Migration (Version 2)
-- Adds DuplicateGroup explicit user-keeper tracking and JournalEntry audit timestamps/undo status (Conflict 2 & 3 Rulings).

ALTER TABLE DuplicateGroup ADD COLUMN UserSelectedKeeper INTEGER NOT NULL DEFAULT 0 CHECK (UserSelectedKeeper IN (0, 1));

ALTER TABLE JournalEntry ADD COLUMN UndoStatus TEXT;
ALTER TABLE JournalEntry ADD COLUMN ExecutedAtUtc TEXT;
ALTER TABLE JournalEntry ADD COLUMN VerifiedAtUtc TEXT;
