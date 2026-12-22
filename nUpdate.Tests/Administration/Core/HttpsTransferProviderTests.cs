using System.IO.Abstractions.TestingHelpers;
using System.Net;
using System.Security.Cryptography;
using nUpdate.Administration.Core.Transfer;
using nUpdate.Administration.TransferInterface;
using nUpdate.Tests.Administration.Support;
using nUpdate.Tests.Support;

namespace nUpdate.Tests.Administration.Core;

public sealed class HttpsTransferProviderTests : IDisposable
{
    private static readonly Uri Endpoint = new("https://updates.example.com/demo/nupdate-transfer.php");

    private readonly FakeTransferScript _server = new();
    private readonly MockFileSystem _fileSystem = new();

    public HttpsTransferProviderTests() => _fileSystem.AddDirectory("/local");

    public void Dispose() => _server.Dispose();

    private HttpsTransferProvider Provider(bool secretInHeaderOnly = false, bool ownsClient = false) =>
        new(Endpoint, FakeTransferScript.Secret, _server.CreateClient(), ownsClient, secretInHeaderOnly, _fileSystem)
        {
            RetryDelay = TimeSpan.Zero,
        };

    private async Task<HttpsTransferProvider> ConnectedAsync(bool secretInHeaderOnly = false)
    {
        var provider = Provider(secretInHeaderOnly);
        await provider.ConnectAsync();
        return provider;
    }

    private byte[] AddLocalFile(string path, int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        _fileSystem.AddFile(path, new MockFileData(bytes));
        return bytes;
    }

    private static HttpResponseMessage Status(HttpStatusCode status, string? body = null, string? version = "1") =>
        new HttpResponseMessage(status) { Content = new StringContent(body ?? string.Empty) }.Versioned(version);

    [Fact]
    public void Constructor_RefusesMissingArgumentsAndPlainHttp()
    {
        var client = _server.CreateClient();
        Should.Throw<ArgumentNullException>(() => new HttpsTransferProvider(null!, "s", client, false, false, _fileSystem));
        Should.Throw<ArgumentException>(() => new HttpsTransferProvider(Endpoint, "", client, false, false, _fileSystem));
        Should.Throw<ArgumentNullException>(() => new HttpsTransferProvider(Endpoint, "s", null!, false, false, _fileSystem));
        Should.Throw<ArgumentNullException>(() => new HttpsTransferProvider(Endpoint, "s", client, false, false, null!));
        Should.Throw<TransferException>(() => new HttpsTransferProvider(new Uri("http://example.com/x.php"), "s",
            client, false, false, _fileSystem)).Message.ShouldContain("has to be reached over HTTPS");
        Should.Throw<TransferException>(() => new HttpsTransferProvider(new Uri("x.php", UriKind.Relative), "s",
            client, false, false, _fileSystem));
    }

    [Fact]
    public async Task Connect_ReadsTheServerInfoAndSendsTheSecret()
    {
        var provider = Provider();
        provider.Server.ShouldBeNull();

        await provider.ConnectAsync();

        provider.Server!.ScriptVersion.ShouldBe(1);
        provider.Server.PhpVersion.ShouldBe("8.3.0");
        provider.Server.MaxChunkSize.ShouldBe(8 * 1024 * 1024);
        _server.Requests.Single().ShouldBe(("info", "Bearer " + FakeTransferScript.Secret, FakeTransferScript.Secret));
    }

    [Fact]
    public async Task Connect_LeavesAuthorizationToBasicAuthentication()
    {
        await ConnectedAsync(secretInHeaderOnly: true);
        _server.Requests.Single().ShouldBe(("info", null, FakeTransferScript.Secret));
    }

    [Fact]
    public async Task Connect_FillsInWhatTheServerLeftOut()
    {
        _server.Interceptions.Enqueue(_ => _server.Json(new { api = "nupdate-transfer" }));
        var provider = await ConnectedAsync();
        provider.Server!.PhpVersion.ShouldBe("unknown");
        provider.Server.MaxChunkSize.ShouldBe(HttpsTransferProvider.MaximumChunkSize);
    }

    [Theory]
    [InlineData(null, "did not answer as the nUpdate transfer script")]
    [InlineData("x", "did not answer as the nUpdate transfer script")]
    [InlineData("0", "is outdated (version 0")]
    [InlineData("2", "is newer (version 2)")]
    public async Task Connect_RefusesOtherScriptVersions(string? version, string message)
    {
        _server.Version = version;
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message.ShouldContain(message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, null, "There is no nUpdate transfer script")]
    [InlineData(HttpStatusCode.Unauthorized, null, "refused access")]
    [InlineData(HttpStatusCode.Forbidden, null, "refused access")]
    [InlineData(HttpStatusCode.InternalServerError, null, "did not answer as")]
    [InlineData(HttpStatusCode.Unauthorized, "1", "rejected the transfer secret")]
    [InlineData(HttpStatusCode.OK, "1", "is not JSON")]
    public async Task Connect_ExplainsWhatIsWrong(HttpStatusCode status, string? version, string message)
    {
        _server.Interceptions.Enqueue(_ => Status(status, "<html>", version));
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message.ShouldContain(message);
    }

    [Fact]
    public async Task Connect_RefusesAnotherApi()
    {
        _server.Interceptions.Enqueue(_ => _server.Json(new { api = "something" }));
        await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync());
        _server.Interceptions.Enqueue(_ => _server.Json(new[] { 1 }));
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message.ShouldContain("not JSON");
    }

    [Fact]
    public async Task Requests_TurnNetworkFailuresIntoTransferExceptions()
    {
        _server.Interceptions.Enqueue(_ => throw new HttpRequestException("refused"));
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message.ShouldContain("refused");
        _server.Interceptions.Enqueue(_ => throw new TaskCanceledException());
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message
            .ShouldContain("did not answer info within 60 seconds");
        _server.Stalls.Enqueue(TimeSpan.FromMinutes(1));
        var impatient = new HttpsTransferProvider(Endpoint, FakeTransferScript.Secret, _server.CreateClient(), false, false,
            _fileSystem)
        { RequestTimeout = TimeSpan.FromMilliseconds(50) };
        (await Should.ThrowAsync<TransferException>(() => impatient.ConnectAsync())).Message
            .ShouldContain("did not answer info within 0 seconds");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _server.Interceptions.Enqueue(_ => throw new TaskCanceledException());
        await Should.ThrowAsync<TaskCanceledException>(() => Provider().ConnectAsync(cancelled.Token));
    }

    [Fact]
    public async Task Operations_NeedAConnection()
    {
        var provider = Provider();
        await Should.ThrowAsync<InvalidOperationException>(() => provider.FileExistsAsync("x.zip"));
        await Should.ThrowAsync<InvalidOperationException>(() => provider.CreateDirectoryAsync("x"));
        await Should.ThrowAsync<InvalidOperationException>(() => provider.UploadFileAsync("/a.zip", "a.zip"));
        await Should.ThrowAsync<InvalidOperationException>(() => provider.DownloadFileAsync("a.zip", "/a.zip"));
    }

    [Fact]
    public async Task Directories_AreCreatedListedRenamedAndDeleted()
    {
        await using var provider = await ConnectedAsync();
        await provider.CreateDirectoryAsync("/packages/1.0.0/");
        _server.Files["packages/1.0.0/win.zip"] = [1, 2, 3];
        _server.Files["packages/link.lnk"] = [];

        (await provider.DirectoryExistsAsync("packages\\1.0.0")).ShouldBeTrue();
        (await provider.FileExistsAsync("packages/1.0.0/win.zip")).ShouldBeTrue();
        (await provider.FileExistsAsync("packages/1.0.0")).ShouldBeFalse();
        (await provider.DirectoryExistsAsync("missing")).ShouldBeFalse();
        var items = await provider.ListAsync("packages", recursive: true);
        items.Select(i => (i.Name, i.FullPath, i.Size, i.ItemType)).ShouldBe([
            ("1.0.0", "packages/1.0.0", 0L, ServerItemType.Directory),
            ("win.zip", "packages/1.0.0/win.zip", 3L, ServerItemType.File),
            ("link.lnk", "packages/link.lnk", 0L, ServerItemType.Other),
        ]);
        items[0].Modified.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1700000000));
        items[1].Modified.ShouldBeNull();

        await provider.RenameAsync("packages/1.0.0/win.zip", "packages/1.0.0/linux.zip");
        _server.Files.Keys.ShouldContain("packages/1.0.0/linux.zip");
        await provider.DeleteFileAsync("packages/1.0.0/linux.zip");
        _server.Files.Keys.ShouldNotContain("packages/1.0.0/linux.zip");
        await provider.DeleteDirectoryAsync("packages");
        _server.Directories.ShouldBeEmpty();
        await Should.ThrowAsync<ArgumentNullException>(() => provider.FileExistsAsync(null!));
    }

    [Fact]
    public async Task Refusals_NameTheOperationAndThePath()
    {
        await using var provider = await ConnectedAsync();
        (await Should.ThrowAsync<TransferException>(() => provider.RenameAsync("missing.zip", "x.zip"))).Message
            .ShouldBe("The transfer script refused rename of \"missing.zip\" (HTTP 404): The path does not exist.");

        _server.Interceptions.Enqueue(_ => _server.Error(HttpStatusCode.Forbidden, "protected", "No."));
        (await Should.ThrowAsync<TransferException>(() => provider.ListAsync("", false))).Message
            .ShouldBe("The transfer script refused list of the script's folder (HTTP 403): No.");

        _server.Interceptions.Enqueue(_ => Status(HttpStatusCode.Conflict, "{}"));
        (await Should.ThrowAsync<TransferException>(() => provider.DeleteFileAsync("d"))).Message
            .ShouldEndWith("(HTTP 409): Conflict");
        _server.Interceptions.Enqueue(_ => Status(HttpStatusCode.Conflict, """{"error":{}}"""));
        (await Should.ThrowAsync<TransferException>(() => provider.DeleteFileAsync("d"))).Message
            .ShouldEndWith("(HTTP 409): Conflict");
        _server.Interceptions.Enqueue(_ => Status(HttpStatusCode.Conflict, "not json"));
        (await Should.ThrowAsync<TransferException>(() => provider.DeleteFileAsync("d"))).Message
            .ShouldEndWith("(HTTP 409): Conflict");
        _server.Interceptions.Enqueue(_ => Status(HttpStatusCode.BadGateway, version: null));
        (await Should.ThrowAsync<TransferException>(() => provider.DeleteFileAsync("d"))).Message
            .ShouldContain("did not answer as the nUpdate transfer script");
    }

    [Fact]
    public async Task Upload_SendsChunksAndFinishesWithTheChecksum()
    {
        _server.MaxChunkSize = 300 * 1024;
        var bytes = AddLocalFile("/local/win.zip", 700 * 1024);
        await using var provider = await ConnectedAsync();
        var reports = new List<TransferProgress>();

        await provider.UploadFileAsync("/local/win.zip", "/packages/1.0.0/win.zip", new SyncProgress<TransferProgress>(reports));

        _server.Files["packages/1.0.0/win.zip"].ShouldBe(bytes);
        _server.ChunkSizes.ShouldBe([300 * 1024, 300 * 1024, 100 * 1024]);
        reports.Select(r => r.BytesTransferred).ShouldBe([300 * 1024L, 600 * 1024L, 700 * 1024L]);
        reports.ShouldAllBe(r => r.TotalBytes == 700 * 1024);
        _server.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task Upload_SendsAnEmptyFile()
    {
        AddLocalFile("/local/empty.json", 0);
        await using var provider = await ConnectedAsync();
        await provider.UploadFileAsync("/local/empty.json", "empty.json");
        _server.Files["empty.json"].ShouldBeEmpty();
        await Should.ThrowAsync<ArgumentException>(() => provider.UploadFileAsync("", "x.zip"));
    }

    [Fact]
    public async Task Upload_HalvesTheChunksWhenTheServerRefusesTheirSize()
    {
        _server.AcceptsChunksUpTo = 2 * 1024 * 1024;
        var bytes = AddLocalFile("/local/big.zip", 5 * 1024 * 1024);
        await using var provider = await ConnectedAsync();

        await provider.UploadFileAsync("/local/big.zip", "big.zip");

        _server.Files["big.zip"].ShouldBe(bytes);
        // The whole file fits the first chunk of 8 MiB; halving what was sent gives 2.5 MiB, then 1.25 MiB, which fits.
        const int fits = 1280 * 1024;
        _server.ChunkSizes.ShouldBe([5 * 1024 * 1024, 2560 * 1024, fits, fits, fits, fits]);

        // The next file starts with the size the server took.
        _server.ChunkSizes.Clear();
        AddLocalFile("/local/next.zip", 2 * fits);
        await provider.UploadFileAsync("/local/next.zip", "next.zip");
        _server.ChunkSizes.ShouldBe([fits, fits]);
    }

    [Fact]
    public async Task Upload_HalvesAChunkThatTakesTooLong()
    {
        _server.MaxChunkSize = 600 * 1024;
        var bytes = AddLocalFile("/local/win.zip", 700 * 1024);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => throw new TaskCanceledException()); // the timeout of the first chunk

        await provider.UploadFileAsync("/local/win.zip", "win.zip");

        _server.Files["win.zip"].ShouldBe(bytes);
        _server.ChunkSizes.ShouldBe([600 * 1024, 300 * 1024, 300 * 1024, 100 * 1024]);
    }

    [Fact]
    public async Task Upload_ContinuesFromTheOffsetAConflictNames()
    {
        _server.MaxChunkSize = 300 * 1024;
        var bytes = AddLocalFile("/local/win.zip", 700 * 1024);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => null);
        _server.Interceptions.Enqueue(request =>
        {
            // Stored, but the answer gets lost, and so does the answer to the question how far the server is.
            _server.Uploads.Single().Value.AddRange(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            throw new HttpRequestException("reset");
        });
        _server.Interceptions.Enqueue(_ => throw new HttpRequestException("reset"));

        await provider.UploadFileAsync("/local/win.zip", "win.zip");

        _server.Files["win.zip"].ShouldBe(bytes);
        // The chunk sent again is refused with 409, which names the offset: no further question needed.
        _server.Requests.Select(r => r.Operation).ShouldBe([
            "info", "upload-chunk", "upload-chunk", "upload-status", "upload-chunk", "upload-chunk", "upload-finish"
        ]);
    }

    [Fact]
    public async Task Upload_GivesUpBelowTheSmallestChunk()
    {
        _server.MaxChunkSize = 300 * 1024;
        _server.AcceptsChunksUpTo = 100 * 1024;
        AddLocalFile("/local/big.zip", 700 * 1024);
        await using var provider = await ConnectedAsync();

        (await Should.ThrowAsync<TransferException>(() => provider.UploadFileAsync("/local/big.zip", "big.zip")))
            .Message.ShouldContain("refuses even chunks of 256 KiB");
        _server.ChunkSizes.ShouldBe([300 * 1024, 256 * 1024]);
    }

    [Fact]
    public async Task Upload_RetriesAfterALostAnswer()
    {
        _server.MaxChunkSize = 300 * 1024;
        var bytes = AddLocalFile("/local/win.zip", 700 * 1024);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => null);
        _server.Interceptions.Enqueue(request =>
        {
            // The second chunk is stored, but its answer gets lost: the provider asks where the server stands.
            _server.Uploads.Single().Value.AddRange(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            throw new HttpRequestException("reset");
        });

        await provider.UploadFileAsync("/local/win.zip", "win.zip");

        _server.Files["win.zip"].ShouldBe(bytes);
        _server.Requests.Select(r => r.Operation).ShouldBe([
            "info", "upload-chunk", "upload-chunk", "upload-status", "upload-chunk", "upload-finish"
        ]);
        _server.ChunkSizes.ShouldBe([300 * 1024, 300 * 1024, 100 * 1024]);
    }

    [Fact]
    public async Task Upload_SendsAChunkAgainWhenTheOffsetIsWrong()
    {
        _server.MaxChunkSize = 300 * 1024;
        var bytes = AddLocalFile("/local/win.zip", 400 * 1024);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => _server.Error(HttpStatusCode.Conflict, "offset_mismatch", "Wrong."));
        _server.Interceptions.Enqueue(_ => throw new HttpRequestException("status lost")); // upload-status fails
        _server.Interceptions.Enqueue(_ => _server.Json(new { received = 0 })); // a chunk that stored nothing
        _server.Interceptions.Enqueue(_ => null);

        await provider.UploadFileAsync("/local/win.zip", "win.zip");

        _server.Files["win.zip"].ShouldBe(bytes);
    }

    [Fact]
    public async Task Upload_GivesUpAfterThreeRetriesInARow()
    {
        AddLocalFile("/local/win.zip", 1000);
        await using var provider = await ConnectedAsync();
        for (var i = 0; i < 8; i++)
            _server.Interceptions.Enqueue(request => request.RequestUri!.Query.Contains("upload-chunk")
                ? Status(HttpStatusCode.ServiceUnavailable)
                : null);

        (await Should.ThrowAsync<TransferException>(() => provider.UploadFileAsync("/local/win.zip", "win.zip")))
            .Message.ShouldContain("failed 4 times in a row");
        _server.ChunkSizes.Count.ShouldBe(4);
    }

    [Fact]
    public async Task Operations_FailWhenTheScriptDoesNotAnswerWith204()
    {
        await using var provider = await ConnectedAsync();
        // A PHP warning before the script's answer leaves the status at 200.
        _server.Interceptions.Enqueue(_ => _server.Json(new { }));
        (await Should.ThrowAsync<TransferException>(() => provider.CreateDirectoryAsync("packages"))).Message
            .ShouldContain("answered mkdir of \"packages\" with HTTP 200 instead of 204");
    }

    [Fact]
    public async Task Connect_ExplainsARedirect()
    {
        _server.Interceptions.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.MovedPermanently)
        { Headers = { Location = new Uri("https://www.example.com/nupdate-transfer.php") } });
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message.ShouldBe(
            $"{Endpoint} redirects to https://www.example.com/nupdate-transfer.php (HTTP 301). Enter the address the script really has as the script URL.");
        _server.Interceptions.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.Found));
        (await Should.ThrowAsync<TransferException>(() => Provider().ConnectAsync())).Message
            .ShouldContain("redirects to another address (HTTP 302)");
    }

    [Fact]
    public async Task Upload_FailsWhenTheServerDoesNotSayWhatItReceived()
    {
        AddLocalFile("/local/win.zip", 1000);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => _server.Json(new { }));
        (await Should.ThrowAsync<TransferException>(() => provider.UploadFileAsync("/local/win.zip", "win.zip")))
            .Message.ShouldContain("did not say how much of \"win.zip\" it received");
    }

    [Fact]
    public async Task Upload_ReportsAChecksumMismatch()
    {
        AddLocalFile("/local/win.zip", 1000);
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ => _server.Json(new { received = 1000 })); // claims a chunk it dropped
        (await Should.ThrowAsync<TransferException>(() => provider.UploadFileAsync("/local/win.zip", "win.zip")))
            .Message.ShouldContain("(HTTP 422)");
    }

    [Fact]
    public async Task Download_WritesTheFileAndReportsProgress()
    {
        var bytes = RandomNumberGenerator.GetBytes(200_000);
        _server.Files["packages/1.0.0/win.zip"] = bytes;
        await using var provider = await ConnectedAsync();
        var reports = new List<TransferProgress>();

        await provider.DownloadFileAsync("packages/1.0.0/win.zip", "/local/win.zip",
            new SyncProgress<TransferProgress>(reports));
        await provider.DownloadFileAsync("packages/1.0.0/win.zip", "/local/again.zip");

        _fileSystem.File.ReadAllBytes("/local/win.zip").ShouldBe(bytes);
        _fileSystem.File.ReadAllBytes("/local/again.zip").ShouldBe(bytes);
        reports.Last().BytesTransferred.ShouldBe(200_000);
        reports.ShouldAllBe(r => r.TotalBytes == 200_000);
        (await Should.ThrowAsync<TransferException>(() => provider.DownloadFileAsync("missing.zip", "/local/m.zip")))
            .Message.ShouldContain("(HTTP 404)");
        await Should.ThrowAsync<ArgumentException>(() => provider.DownloadFileAsync("x.zip", ""));
    }

    [Fact]
    public async Task Download_CopesWithoutALength()
    {
        await using var provider = await ConnectedAsync();
        _server.Interceptions.Enqueue(_ =>
        {
            var response = Status(HttpStatusCode.OK);
            response.Content = new StreamContent(new UnseekableStream([1, 2, 3]));
            return response;
        });
        var reports = new List<TransferProgress>();
        await provider.DownloadFileAsync("x.zip", "/local/x.zip", new SyncProgress<TransferProgress>(reports));
        reports.Single().TotalBytes.ShouldBe(3);
    }

    [Fact]
    public async Task Dispose_DisposesAnOwnedClientOnly()
    {
        var shared = _server.CreateClient();
        await new HttpsTransferProvider(Endpoint, "s", shared, false, false, _fileSystem).DisposeAsync();
        (await shared.GetAsync(Endpoint)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var owned = _server.CreateClient();
        await new HttpsTransferProvider(Endpoint, "s", owned, true, false, _fileSystem).DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await owned.GetAsync(Endpoint));
    }

    /// <summary>A body whose length the client cannot know in advance.</summary>
    private sealed class UnseekableStream(byte[] buffer) : MemoryStream(buffer)
    {
        public override bool CanSeek => false;
    }
}
