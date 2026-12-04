using Xunit;

namespace Folio.UnitTests;

public sealed class SolutionScaffoldSmokeTests
{
    [Fact]
    public void CoreModule_ProductName_IsFolio()
    {
        Assert.Equal("FOLIO", Folio.Core.CoreModule.ProductName);
    }
}
