using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;

namespace Folio.Persistence;

/// <summary>
/// Encrypts and atomically persists local settings payloads using Windows DPAPI
/// (<see cref="DataProtectionScope.CurrentUser"/>) so security-relevant preferences such as
/// model acquisition refusal cannot be read or altered trivially as plaintext JSON (Task 5.3).
/// </summary>
public sealed class SettingsProtectionService
{
    private static readonly JsonSerializerOptions FallbackSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IRedactedLogger? _logger;

    public SettingsProtectionService(IRedactedLogger? logger = null)
    {
        _logger = logger;
    }

    public async Task WriteProtectedAsync(
        string path,
        object settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        byte[] plainBytes = settings is UserSettings userSettings
            ? JsonSerializer.SerializeToUtf8Bytes(userSettings, UserSettingsJsonContext.Default.UserSettings)
            : JsonSerializer.SerializeToUtf8Bytes(settings, settings.GetType(), FallbackSerializerOptions);

        byte[] cipherBytes = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        string encodedCiphertext = Convert.ToBase64String(cipherBytes);

        string tempPath = string.Concat(path, ".", Guid.NewGuid().ToString("N"), ".tmp");
        await using (FileStream stream = new(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true))
        {
            byte[] encodedBytes = Encoding.UTF8.GetBytes(encodedCiphertext);
            await stream.WriteAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            _logger?.LogSafeDebug("Prepared DPAPI-protected settings payload ({0} bytes).", encodedBytes.Length);
        }

        if (!File.Exists(path))
        {
            File.Move(tempPath, path);
        }
        else
        {
            File.Replace(tempPath, path, destinationBackupFileName: null);
        }
    }

    public async Task<T?> ReadProtectedAsync<T>(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            return default;
        }

        try
        {
            string encodedCiphertext = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(encodedCiphertext))
            {
                return default;
            }

            byte[] cipherBytes = Convert.FromBase64String(encodedCiphertext.Trim());
            byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);

            if (typeof(T) == typeof(UserSettings))
            {
                UserSettings? typed = JsonSerializer.Deserialize(plainBytes, UserSettingsJsonContext.Default.UserSettings);
                return typed is T castValue ? castValue : default;
            }

            return JsonSerializer.Deserialize<T>(plainBytes, FallbackSerializerOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            _logger?.LogSafeWarning("Protected settings file could not be read ({0}); falling back to defaults.", ex.GetType().Name);
            return default;
        }
    }
}
