using System;
using System.Reflection;
using Folio.Core;
using Xunit;

namespace Folio.UnitTests;

public sealed class AppMetadataTests
{
    [Fact]
    public void FormatVersionHeading_ReadsAssemblyVersionWithoutHardcoding()
    {
        Assembly coreAssembly = typeof(AppMetadata).Assembly;
        string heading = AppMetadata.FormatVersionHeading(coreAssembly);

        Version? ver = coreAssembly.GetName().Version;
        Assert.NotNull(ver);
        Assert.Equal($"FOLIO v{ver!.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}", heading);
    }
}
