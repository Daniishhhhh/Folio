using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Folio.Core;
using Folio.Persistence;
using Folio.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Folio.UnitTests;

public sealed class SettingsProtectionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SettingsProtectionService _service;

    public SettingsProtectionTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("folio_dpapi_settings_").FullName;
        _service = new SettingsProtectionService(new RedactedLogger(NullLogger.Instance));
    }

    [Fact]
    public async Task WriteProtectedAsync_ThenReadProtectedAsync_RoundTripsIdenticalValuesWithoutPlaintextJson()
    {
        string settingsPath = Path.Join(_tempDir, "settings.json");
        UserSettings input = new(
            ModelAcquisitionDeclinedPermanently: true,
            LastModelAcquisitionPromptVersion: "siglip-v1");

        await _service.WriteProtectedAsync(settingsPath, input, CancellationToken.None);

        Assert.True(File.Exists(settingsPath));

        string diskContent = await File.ReadAllTextAsync(settingsPath);
        Assert.DoesNotContain("modelAcquisitionDeclinedPermanently", diskContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("siglip-v1", diskContent, StringComparison.Ordinal);
        Assert.ThrowsAny<JsonException>(() =>
        {
            using JsonDocument _ = JsonDocument.Parse(diskContent);
        });

        UserSettings? output = await _service.ReadProtectedAsync<UserSettings>(settingsPath, CancellationToken.None);
        Assert.NotNull(output);
        Assert.Equal(input, output);
    }

    [Fact]
    public async Task ReadProtectedAsync_WhenLegacyPlaintextJsonExists_ReturnsDefaultWithoutThrowing()
    {
        string legacyPath = Path.Join(_tempDir, "legacy-settings.json");
        await File.WriteAllTextAsync(
            legacyPath,
            """{"modelAcquisitionDeclinedPermanently": true, "lastModelAcquisitionPromptVersion": "siglip-v1"}""");

        UserSettings? result = await _service.ReadProtectedAsync<UserSettings>(legacyPath, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task ReadProtectedAsync_WhenFileMissing_ReturnsDefaultWithoutThrowing()
    {
        string missingPath = Path.Join(_tempDir, "does-not-exist.json");

        UserSettings? result = await _service.ReadProtectedAsync<UserSettings>(missingPath, CancellationToken.None);

        Assert.Null(result);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
