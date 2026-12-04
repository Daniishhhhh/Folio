using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;

namespace Folio.Persistence;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(UserSettings))]
internal sealed partial class UserSettingsJsonContext : JsonSerializerContext
{
}

public interface IUserSettingsStore
{
    Task<UserSettings> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(UserSettings settings, CancellationToken cancellationToken);
}

/// <summary>
/// Persists user model acquisition consent preferences under %LOCALAPPDATA%\FOLIO\settings.json
/// via DPAPI encryption and atomic temp-write + replace without polluting SQLite (Tasks 4.3E &amp; 5.3).
/// </summary>
public sealed class UserSettingsStore : IUserSettingsStore
{
    private readonly AppDataPaths _paths;
    private readonly SettingsProtectionService _protectionService;

    public UserSettingsStore(AppDataPaths paths, IRedactedLogger logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _paths = paths;
        _protectionService = new SettingsProtectionService(logger);
    }

    public async Task<UserSettings> LoadAsync(CancellationToken cancellationToken)
    {
        UserSettings? loaded = await _protectionService
            .ReadProtectedAsync<UserSettings>(_paths.SettingsFilePath, cancellationToken)
            .ConfigureAwait(false);

        return loaded ?? new UserSettings();
    }

    public async Task SaveAsync(UserSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _paths.EnsureDirectoriesCreated();

        await _protectionService
            .WriteProtectedAsync(_paths.SettingsFilePath, settings, cancellationToken)
            .ConfigureAwait(false);
    }
}
