using System.Security.Cryptography;
using System.Text;
using DotNet.Testcontainers.Builders;
using nUpdate.Administration.Core.Transfer;
using nUpdate.Administration.TransferInterface;
using nUpdate.Tests.Integration.Support;

namespace nUpdate.Tests.Integration;

/// <summary>The HTTPS provider against nupdate-transfer.php in Apache with PHP 8.3, and in PHP 7.4.</summary>
[Collection(ServerCollectionFixture.Name)]
[Trait("Category", "Integration")]
public sealed class HttpsTransferProviderTests(ServerFixture server) : IDisposable
{
    private readonly IntegrationContext _context = new(server);

    public void Dispose() => _context.Dispose();

    [DockerFact]
    public async Task Https_PassesTheTransferContract()
    {
        await _context.Server.ResetAsync();
        await using var transfer = await _context.ConnectHttpsAsync();

        var info = ((HttpsTransferProvider)transfer).Server!;
        info.ScriptVersion.ShouldBe(HttpsTransferScript.ProtocolVersion);
        info.PhpVersion.ShouldStartWith("8.3.");
        info.MaxChunkSize.ShouldBe(1024 * 1024 - 64 * 1024); // post_max_size = 1M, minus room for the headers
        await TransferContract.ExerciseAsync(_context, transfer, "https", ".zip");
        await TransferContract.ExerciseAsync(_context, transfer, "https-json", ".json");
    }

    [DockerFact]
    public async Task Https_UploadsLargeFilesInChunks()
    {
        await _context.Server.ResetAsync();
        var bytes = RandomNumberGenerator.GetBytes(2_500_000);
        var local = _context.WriteBytes("large.zip", bytes);
        await using var transfer = await _context.ConnectHttpsAsync();

        var progress = new List<TransferProgress>();
        await transfer.UploadFileAsync(local, "packages/1.0.0/large.zip",
            new nUpdate.Tests.Support.SyncProgress<TransferProgress>(progress));

        (await _context.HttpClient.GetByteArrayAsync(_context.Server.HttpsBaseUrl + "packages/1.0.0/large.zip"))
            .ShouldBe(bytes);
        progress.Count.ShouldBe(3); // three chunks of at most 960 KiB
        progress.Last().BytesTransferred.ShouldBe(2_500_000);
        // The finished upload left nothing behind but the empty index file that keeps the folder from being listed.
        (await _context.Server.ExecInPhpAsync("ls", "/var/www/html/.nupdate-transfer/uploads")).Stdout.Trim()
            .ShouldBe("index.html");
    }

    [DockerFact]
    public async Task Https_SendsSmallerChunksWhenTheWebServerRefusesLargeRequests()
    {
        await _context.Server.ResetAsync();
        var bytes = RandomNumberGenerator.GetBytes(1_500_000);
        var local = _context.WriteBytes("limited.zip", bytes);
        // Below /limited/, Apache answers 413 for requests over 512 KiB before PHP sees them.
        await using var transfer = await _context.ConnectHttpsAsync("limited");

        await transfer.UploadFileAsync(local, "limited.zip");

        (await _context.HttpClient.GetByteArrayAsync(_context.Server.HttpsBaseUrl + "limited/limited.zip"))
            .ShouldBe(bytes);
    }

    [DockerFact]
    public async Task Https_ExplainsWhatIsWrongWithTheScript()
    {
        await _context.Server.ResetAsync();
        (await Should.ThrowAsync<TransferException>(() => _context.ConnectHttpsAsync(secret: "wrong")))
            .Message.ShouldContain("rejected the transfer secret");
        (await ConnectFailureAsync("missing")).ShouldContain("There is no nUpdate transfer script");

        // An old script, as a copy of nUpdate Administration 4 years from now would find it
        await _context.Server.PutFileAsync(Encoding.UTF8.GetBytes(HttpsTransferScript.Script.Replace(
                "const NUPDATE_TRANSFER_VERSION = 1;", "const NUPDATE_TRANSFER_VERSION = 0;", StringComparison.Ordinal)),
            "outdated/nupdate-transfer.php");
        await _context.Server.PutFileAsync(Encoding.UTF8.GetBytes(
            HttpsTransferScript.RenderConfig(IntegrationContext.TransferSecret)), "outdated/nupdate-transfer.config.php");
        (await ConnectFailureAsync("outdated")).ShouldContain("is outdated (version 0");

        // A redirect would turn uploads into GET requests: the address has to be the script's own.
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        await _context.Server.PutFileAsync(
            "Redirect 301 /moved/nupdate-transfer.php /nupdate-transfer.php\n"u8.ToArray(), "moved/.htaccess");
        (await ConnectFailureAsync("moved")).ShouldContain("/moved/nupdate-transfer.php redirects to https://");
    }

    private async Task<string> ConnectFailureAsync(string folder)
    {
        var project = new nUpdate.Administration.Core.Models.UpdateProject
        { UpdateUrl = _context.Server.HttpBaseUrl, Transfer = _context.HttpsSettings(folder) };
        await using var transfer = _context.ProjectTransfers.Create(project,
            new nUpdate.Administration.Core.Models.ProjectSecrets { TransferPassword = IntegrationContext.TransferSecret });
        return (await Should.ThrowAsync<TransferException>(() => transfer.ConnectAsync())).Message;
    }

    /// <summary>
    ///     The oldest PHP the script supports, with its built-in web server: the provider talks to it over plain HTTP
    ///     through a handler that rewrites the https URL it insists on.
    /// </summary>
    [DockerFact]
    public async Task Php74_RunsTheTransferScript()
    {
        await using var php = await StartBuiltInServerAsync("php:7.4-cli");
        foreach (var script in new[] { "/www/nupdate-transfer.php", "/lint/nupdate-statistics.php" })
        {
            var lint = await php.ExecAsync(["php", "-l", script]);
            lint.ExitCode.ShouldBe(0, lint.Stdout + lint.Stderr);
        }

        await ExerciseBuiltInServerAsync(php, "7.4.");
    }

    /// <summary>Shared hosts often disable functions such as set_time_limit, which PHP 8 then does not know at all.</summary>
    [DockerFact]
    public async Task Php83_RunsTheTransferScriptWithFunctionsDisabled()
    {
        await using var php = await StartBuiltInServerAsync(ServerFixture.PhpImage,
            "-d", "disable_functions=set_time_limit,chmod,ini_set,ini_get,apache_request_headers");
        await ExerciseBuiltInServerAsync(php, "8.3.");
    }

    private static async Task<DotNet.Testcontainers.Containers.IContainer> StartBuiltInServerAsync(string image,
        params string[] options)
    {
        var php = new ContainerBuilder(image)
            .WithResourceMapping(Encoding.UTF8.GetBytes(HttpsTransferScript.Script),
                FilePath.Of("/www/nupdate-transfer.php"))
            .WithResourceMapping(Encoding.UTF8.GetBytes(HttpsTransferScript.RenderConfig(IntegrationContext.TransferSecret)),
                FilePath.Of("/www/nupdate-transfer.config.php"))
            .WithResourceMapping(Encoding.UTF8.GetBytes(StatisticsScriptSource()),
                FilePath.Of("/lint/nupdate-statistics.php"))
            .WithCommand(["php", "-d", "post_max_size=1M", .. options, "-S", "0.0.0.0:8000", "-t", "/www"])
            .WithPortBinding(8000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8000))
            .Build();
        await php.StartAsync();
        return php;
    }

    private async Task ExerciseBuiltInServerAsync(DotNet.Testcontainers.Containers.IContainer php, string version)
    {
        using var handler = new RewritingHandler(new Uri($"http://{php.Hostname}:{php.GetMappedPublicPort(8000)}/"));
        await using var transfer = new HttpsTransferProvider(new Uri("https://php.test/nupdate-transfer.php"),
            IntegrationContext.TransferSecret, new HttpClient(handler, disposeHandler: false), ownsClient: true,
            secretInHeaderOnly: false, _context.FileSystem);
        await transfer.ConnectAsync();
        transfer.Server!.PhpVersion.ShouldStartWith(version);
        await TransferContract.ExerciseAsync(_context, transfer, "php", ".zip");

        var bytes = RandomNumberGenerator.GetBytes(2_100_000);
        await transfer.UploadFileAsync(_context.WriteBytes("php-large.zip", bytes), "large.zip");
        var downloaded = Path.Combine(_context.Root, "php-large-download.zip");
        await transfer.DownloadFileAsync("large.zip", downloaded);
        (await File.ReadAllBytesAsync(downloaded)).ShouldBe(bytes);
    }

    private static string StatisticsScriptSource()
    {
        using var stream = typeof(HttpsTransferScript).Assembly
            .GetManifestResourceStream("nUpdate.Administration.Core.Resources.nupdate-statistics.php")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Sends requests for any https URL to a plain HTTP server instead.</summary>
    private sealed class RewritingHandler(Uri target) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(target, request.RequestUri!.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
