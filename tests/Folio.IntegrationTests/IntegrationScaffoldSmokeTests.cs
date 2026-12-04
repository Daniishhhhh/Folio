using Xunit;

namespace Folio.IntegrationTests;

public sealed class IntegrationScaffoldSmokeTests
{
    [Fact]
    public void PersistenceModule_DatabaseName_IsIndexDb()
    {
        Assert.Equal("index.db", Folio.Persistence.PersistenceModule.DatabaseFileName);
    }
}
