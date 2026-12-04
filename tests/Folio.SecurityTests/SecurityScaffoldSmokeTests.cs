using Xunit;

namespace Folio.SecurityTests;

public sealed class SecurityScaffoldSmokeTests
{
    [Fact]
    public void SecurityModule_IntegrityLevel_IsAsInvoker()
    {
        Assert.Equal("asInvoker", Folio.Security.SecurityModule.IntegrityLevel);
    }
}
