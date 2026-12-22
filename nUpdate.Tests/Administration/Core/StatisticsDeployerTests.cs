using nUpdate.Administration.Core.Statistics;

namespace nUpdate.Tests.Administration.Core;

public class StatisticsDeployerTests
{
    [Fact]
    public void Constructor_ValidatesArguments()
    {
        var context = new Support.AdminTestContext();
        Should.Throw<ArgumentNullException>(() =>
            new StatisticsDeployer(null!, context.ProjectTransfers, context.Statistics));
        Should.Throw<ArgumentNullException>(() =>
            new StatisticsDeployer(context.FileSystem, null!, context.Statistics));
        Should.Throw<ArgumentNullException>(() =>
            new StatisticsDeployer(context.FileSystem, context.ProjectTransfers, null!));
        new StatisticsDeployer(context.FileSystem, context.ProjectTransfers, context.Statistics).ShouldNotBeNull();
    }
}
