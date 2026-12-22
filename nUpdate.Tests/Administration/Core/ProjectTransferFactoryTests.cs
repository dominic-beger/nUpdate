using nUpdate.Administration.Core.Models;
using nUpdate.Administration.Core.Transfer;
using nUpdate.Administration.TransferInterface;
using nUpdate.Tests.Administration.Support;

namespace nUpdate.Tests.Administration.Core;

public class ProjectTransferFactoryTests
{
    private readonly AdminTestContext _context = new();

    private UpdateProject HttpsProject(string? endpoint = null)
    {
        var project = _context.NewProject();
        project.Transfer = new TransferSettings { Protocol = TransferProtocol.Https, EndpointUrl = endpoint };
        return project;
    }

    [Theory]
    [InlineData(null, "https://updates.example.com/demo/nupdate-transfer.php")]
    [InlineData(" ", "https://updates.example.com/demo/nupdate-transfer.php")]
    [InlineData("tools/upload.php", "https://updates.example.com/demo/tools/upload.php")]
    [InlineData("/upload.php", "https://updates.example.com/upload.php")]
    [InlineData("https://other.example.com/x.php", "https://other.example.com/x.php")]
    [InlineData("http://other.example.com/x.php", "http://other.example.com/x.php")]
    public void Endpoint_ResolvesAgainstTheUpdateUrl(string? configured, string expected)
    {
        HttpsTransferEndpoint.Resolve(HttpsProject(configured)).ToString().ShouldBe(expected);
    }

    [Fact]
    public void Endpoint_NeedsAValidUpdateUrlForRelativePaths()
    {
        var project = HttpsProject();
        project.UpdateUrl = "not a url";
        Should.Throw<InvalidOperationException>(() => HttpsTransferEndpoint.Resolve(project));
        project.Transfer.EndpointUrl = "https://other.example.com/x.php";
        HttpsTransferEndpoint.Resolve(project).Host.ShouldBe("other.example.com");
        Should.Throw<ArgumentNullException>(() => HttpsTransferEndpoint.Resolve(null!));
    }

    [Fact]
    public async Task Create_HandsOtherProtocolsToTheTransferFactory()
    {
        var project = _context.NewProject();
        var secrets = AdminTestContext.NewSecrets();
        await using var transfer = _context.ProjectTransfers.Create(project, secrets);
        transfer.ShouldBeSameAs(_context.Transfer);
        _context.TransferFactory.Received().Create(project.Transfer,
            Arg.Is<TransferCredentials>(c => c.Password == "ftp-secret"));
    }

    [Fact]
    public async Task Create_BuildsTheHttpsProvider()
    {
        await using var transfer = _context.ProjectTransfers.Create(HttpsProject(),
            new ProjectSecrets { TransferPassword = "secret" });
        transfer.ShouldBeOfType<HttpsTransferProvider>();
        _context.TransferFactory.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task Create_SendsTheSecretBesideBasicAuthentication()
    {
        _context.Http.On(_ => true, (_, _) =>
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"api":"nupdate-transfer"}""") };
            response.Headers.Add("X-nUpdate-Transfer-Version", "1");
            return Task.FromResult(response);
        });
        var project = HttpsProject();
        await using (var plain = _context.ProjectTransfers.Create(project, new ProjectSecrets { TransferPassword = "s" }))
            await plain.ConnectAsync();
        project.HttpAuthentication = new HttpAuthenticationSettings { Username = "web" };
        await using (var basic = _context.ProjectTransfers.Create(project, new ProjectSecrets { TransferPassword = "s" }))
            await basic.ConnectAsync();

        _context.Http.Requests[0].Headers.Authorization!.Scheme.ShouldBe("Bearer");
        _context.Http.Requests[1].Headers.Authorization.ShouldBeNull();
        _context.Http.Requests.ShouldAllBe(r => r.Headers.GetValues("X-nUpdate-Secret").Single() == "s");
    }

    [Fact]
    public void Create_RefusesPlainHttpAndAMissingSecret()
    {
        Should.Throw<TransferException>(() =>
            _context.ProjectTransfers.Create(HttpsProject("http://other.example.com/x.php"),
                new ProjectSecrets { TransferPassword = "s" }));
        Should.Throw<InvalidOperationException>(() =>
            _context.ProjectTransfers.Create(HttpsProject(), new ProjectSecrets())).Message.ShouldContain("secret");
    }

    [Fact]
    public void Constructor_And_Create_ValidateArguments()
    {
        Should.Throw<ArgumentNullException>(() =>
            new ProjectTransferFactory(null!, _context.HttpClientFactory, _context.FileSystem));
        Should.Throw<ArgumentNullException>(() =>
            new ProjectTransferFactory(_context.TransferFactory, null!, _context.FileSystem));
        Should.Throw<ArgumentNullException>(() =>
            new ProjectTransferFactory(_context.TransferFactory, _context.HttpClientFactory, null!));
        Should.Throw<ArgumentNullException>(() => _context.ProjectTransfers.Create(null!, new ProjectSecrets()));
        Should.Throw<ArgumentNullException>(() => _context.ProjectTransfers.Create(_context.NewProject(), null!));
    }
}
