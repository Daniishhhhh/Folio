using System;
using System.IO;

namespace Folio.Persistence;

/// <summary>
/// Resolves protected per-user storage directories strictly inside %LOCALAPPDATA%\FOLIO\ (Rules.md PRIV-05).
/// </summary>
public sealed class AppDataPaths
{
    public string RootDirectory { get; }
    public string DatabasePath { get; }
    public string LogsDirectory { get; }
    public string ThumbnailsDirectory { get; }
    public string ModelsDirectory { get; }
    public string SettingsFilePath { get; }

    public AppDataPaths(string? customRootDirectory = null)
    {
        string baseRoot = string.IsNullOrWhiteSpace(customRootDirectory)
            ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FOLIO")
            : customRootDirectory;

        RootDirectory = baseRoot;
        DatabasePath = Path.Join(baseRoot, "index.db");
        LogsDirectory = Path.Join(baseRoot, "logs");
        ThumbnailsDirectory = Path.Join(baseRoot, "thumbnails");
        ModelsDirectory = Path.Join(baseRoot, "models");
        SettingsFilePath = Path.Join(baseRoot, "settings.json");
    }

    public void EnsureDirectoriesCreated()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(ThumbnailsDirectory);
        Directory.CreateDirectory(ModelsDirectory);
    }
}
