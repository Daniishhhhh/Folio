using System;
using System.Reflection;

namespace Folio.Core;

/// <summary>
/// Resolves application branding and assembly-derived version labels without hardcoding version strings in UI markup (Task 5.6B).
/// </summary>
public static class AppMetadata
{
    public static string FormatVersionHeading(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        Version? version = assembly.GetName().Version;
        if (version is not null)
        {
            return $"FOLIO v{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        }

        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIndex = info.IndexOf('+', StringComparison.Ordinal);
            string clean = plusIndex > 0 ? info[..plusIndex] : info;
            return $"FOLIO v{clean.Trim()}";
        }

        return "FOLIO v1.0.0";
    }
}
