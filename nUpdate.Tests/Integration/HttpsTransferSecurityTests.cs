using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using nUpdate.Tests.Integration.Support;

namespace nUpdate.Tests.Integration;

/// <summary>
///     Raw requests to nupdate-transfer.php in Apache: what the script refuses to anyone, and to a client with the
///     secret.
/// </summary>
[Collection(ServerCollectionFixture.Name)]
[Trait("Category", "Integration")]
public sealed class HttpsTransferSecurityTests(ServerFixture server) : IDisposable
{
    private readonly IntegrationContext _context = new(server);

    public void Dispose() => _context.Dispose();

    private string Script => _context.Server.HttpsBaseUrl + "nupdate-transfer.php";

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string query, byte[]? body = null,
        string? secret = IntegrationContext.TransferSecret, bool bearer = false)
    {
        using var request = new HttpRequestMessage(method, Script + "?" + query);
        if (body is not null)
            request.Content = new ByteArrayContent(body);
        if (secret is not null && bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        else if (secret is not null)
            request.Headers.Add("X-nUpdate-Secret", secret);
        return await _context.HttpClient.SendAsync(request);
    }

    private async Task<(HttpStatusCode Status, string? Code, JObject? Body)> CallAsync(HttpMethod method, string query,
        byte[]? body = null, string? secret = IntegrationContext.TransferSecret, bool bearer = false)
    {
        using var response = await SendAsync(method, query, body, secret, bearer);
        response.Headers.GetValues("X-nUpdate-Transfer-Version").Single().ShouldBe("1");
        var text = await response.Content.ReadAsStringAsync();
        var json = text.Length == 0 ? null : JObject.Parse(text);
        return (response.StatusCode, json?["error"]?.Value<string>("code"), json);
    }

    /// <summary>Uploads a file in one chunk and returns the status of finishing it under the path.</summary>
    private async Task<(HttpStatusCode Status, string? Code)> UploadAsync(string path, byte[] content)
    {
        var upload = Guid.NewGuid().ToString("N");
        (await CallAsync(HttpMethod.Post, $"operation=upload-chunk&upload={upload}&offset=0", content)).Status
            .ShouldBe(HttpStatusCode.OK);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var (status, code, _) = await CallAsync(HttpMethod.Post,
            $"operation=upload-finish&upload={upload}&path={Uri.EscapeDataString(path)}&size={content.Length}&sha256={sha256}");
        return (status, code);
    }

    private async Task<bool> ExistsOnServerAsync(string path) =>
        (await _context.Server.ExecInPhpAsync("test", "-e", "/var/www/html/" + path)).ExitCode == 0;

    [DockerFact]
    public async Task Requests_NeedTheSecret()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);

        (await CallAsync(HttpMethod.Get, "operation=info", secret: null)).Code.ShouldBe("unauthorized");
        (await CallAsync(HttpMethod.Get, "operation=info", secret: "wrong")).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync(HttpMethod.Get, "operation=info", secret: "wrong", bearer: true)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await CallAsync(HttpMethod.Get, "operation=info")).Status.ShouldBe(HttpStatusCode.OK);
        (await CallAsync(HttpMethod.Get, "operation=info", bearer: true)).Body!.Value<string>("api")
            .ShouldBe("nupdate-transfer");
        (await CallAsync(HttpMethod.Get, "operation=unknown")).Code.ShouldBe("unknown_operation");
        var wrongMethod = await SendAsync(HttpMethod.Get, "operation=upload-chunk&upload=0&offset=0");
        wrongMethod.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        wrongMethod.Content.Headers.Allow.ShouldBe(["POST"]);
    }

    [DockerFact]
    public async Task Paths_StayInTheFolderOfTheScript()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        await _context.Server.ExecInPhpAsync("ln", "-s", "/etc", "/var/www/html/etc-link");

        foreach (var path in new[]
                 {
                     "../x.zip", "/etc/passwd", "a//b.zip", "a/./b.zip", "a\\b.zip", "a%00.zip", "a:b.zip", "x.zip.",
                     "x.zip ", "nupdate-transfer.php.", "caf%E9.zip",
                 })
            (await CallAsync(HttpMethod.Get, "operation=exists&path=" + Uri.EscapeDataString(path).Replace("%25", "%", StringComparison.Ordinal)))
                .Code.ShouldBe("invalid_path", path);
        (await CallAsync(HttpMethod.Get, "operation=exists&path=.htaccess")).Code.ShouldBe("forbidden_name");
        (await CallAsync(HttpMethod.Get, "operation=exists&path=.nupdate-transfer")).Code.ShouldBe("forbidden_name");
        (await CallAsync(HttpMethod.Get, "operation=list&path=etc-link")).Code.ShouldBe("outside_root");
        (await CallAsync(HttpMethod.Get, "operation=exists&path=etc-link/passwd")).Code.ShouldBe("outside_root");
        (await CallAsync(HttpMethod.Post, "operation=mkdir&path=etc-link/nupdate")).Code.ShouldBe("outside_root");
        (await UploadAsync("etc-link/x.zip", [1])).Code.ShouldBe("outside_root");
        (await CallAsync(HttpMethod.Post, "operation=rmdir&path=etc-link")).Code.ShouldBe("outside_root");
        (await CallAsync(HttpMethod.Post, "operation=delete&path=etc-link")).Code.ShouldBe("outside_root");
        (await _context.Server.ExecInPhpAsync("test", "-e", "/etc/passwd")).ExitCode.ShouldBe(0);
    }

    [DockerFact]
    public async Task Answers_StayCleanOnHostsThatShowErrors()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        await _context.Server.PutFileAsync("php_flag display_errors on\n"u8.ToArray(), ".htaccess");
        await _context.Server.PutFileAsync([1], "blocker.zip");

        // mkdir warns that blocker.zip exists; shown, the warning would turn the failure into a 200.
        var (status, code) = await UploadAsync("blocker.zip/x.zip", [1, 2, 3]);
        status.ShouldBe(HttpStatusCode.InternalServerError);
        code.ShouldBe("io_error");
    }

    [DockerFact]
    public async Task Lists_LeaveOutNamesThatAreNoUtf8()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        await _context.Server.ExecInPhpAsync("sh", "-c",
            "touch \"/var/www/html/$(printf 'caf\\351.zip')\" /var/www/html/ok.zip");

        var list = await CallAsync(HttpMethod.Get, "operation=list&path=");

        list.Status.ShouldBe(HttpStatusCode.OK);
        list.Body!["items"]!.Select(i => i.Value<string>("name")).ShouldBe(
            ["nupdate-transfer.config.php", "nupdate-transfer.php", "ok.zip"], ignoreOrder: true);
    }

    [DockerFact]
    public async Task Writes_OnlyDataFilesAndTheStatisticsScript()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);

        foreach (var name in new[] { "evil.php", "evil.php.zip", "evil.PHP5.json", "evil.phtml", "x.phar.zip", "x.txt",
                     "zip", "sub/nupdate-statistics.php", ".hidden.zip", "nupdate-transfer.php" })
        {
            var (status, _) = await UploadAsync(name, [1, 2, 3]);
            status.ShouldBe(HttpStatusCode.Forbidden, name);
        }

        (await UploadAsync("packages/1.0.0/win-x64.zip", [1, 2, 3])).Status.ShouldBe(HttpStatusCode.NoContent);
        (await UploadAsync("nupdate.json", "{}"u8.ToArray())).Status.ShouldBe(HttpStatusCode.NoContent);
        (await UploadAsync("nupdate-statistics.php", "<?php"u8.ToArray())).Status.ShouldBe(HttpStatusCode.NoContent);
        (await UploadAsync("nupdate-statistics.config.php", "<?php"u8.ToArray())).Status
            .ShouldBe(HttpStatusCode.NoContent);
        (await _context.HttpClient.GetByteArrayAsync(_context.Server.HttpsBaseUrl + "packages/1.0.0/win-x64.zip"))
            .ShouldBe([1, 2, 3]);

        (await CallAsync(HttpMethod.Post, "operation=rename&path=nupdate.json&to=nupdate.php")).Code
            .ShouldBe("forbidden_name");
        (await CallAsync(HttpMethod.Post, "operation=rename&path=nupdate-statistics.php&to=x.zip")).Code
            .ShouldBe("forbidden_name");
        (await CallAsync(HttpMethod.Post, "operation=rename&path=nupdate.json&to=feed.json")).Status
            .ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync(HttpMethod.Get, "operation=download&path=nupdate-statistics.config.php")).Code
            .ShouldBe("forbidden_name");
        (await CallAsync(HttpMethod.Get, "operation=download&path=feed.json")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [DockerFact]
    public async Task OwnFiles_AreNeverChanged()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        await _context.Server.ExecInPhpAsync("sh", "-c", "echo legacy > /var/www/html/statistics.php");

        foreach (var query in new[]
                 {
                     "operation=delete&path=nupdate-transfer.php", "operation=delete&path=NUPDATE-TRANSFER.CONFIG.PHP",
                     "operation=rename&path=nupdate-transfer.php&to=x.zip", "operation=rmdir&path=",
                     "operation=download&path=nupdate-transfer.config.php",
                 })
            (await CallAsync(query.Contains("download") ? HttpMethod.Get : HttpMethod.Post, query)).Code
                .ShouldBe("protected", query);

        // Other files may be deleted, such as the statistics script of nUpdate 3 and 4.
        (await CallAsync(HttpMethod.Post, "operation=delete&path=statistics.php")).Status
            .ShouldBe(HttpStatusCode.NoContent);
        (await ExistsOnServerAsync("statistics.php")).ShouldBeFalse();
        (await ExistsOnServerAsync("nupdate-transfer.php")).ShouldBeTrue();
        (await ExistsOnServerAsync("nupdate-transfer.config.php")).ShouldBeTrue();
    }

    [DockerFact]
    public async Task Uploads_AreCheckedAndKeptOutOfReach()
    {
        await _context.Server.ResetAsync();
        await _context.Server.InstallTransferScriptAsync(IntegrationContext.TransferSecret);
        var upload = Guid.NewGuid().ToString("N");

        var wrongOffset = await CallAsync(HttpMethod.Post, $"operation=upload-chunk&upload={upload}&offset=5", [1]);
        wrongOffset.Code.ShouldBe("offset_mismatch");
        wrongOffset.Body!["error"]!.Value<long>("received").ShouldBe(0);
        (await CallAsync(HttpMethod.Post, $"operation=upload-chunk&upload={upload}&offset=0", [1, 2])).Body!
            .Value<long>("received").ShouldBe(2);
        (await CallAsync(HttpMethod.Post, "operation=upload-chunk&upload=../../x&offset=0", [1])).Code
            .ShouldBe("invalid_request");

        // The part file is neither listed nor served.
        using (var part = await _context.HttpClient.GetAsync(
                   $"{_context.Server.HttpsBaseUrl}.nupdate-transfer/uploads/{upload}.part"))
            part.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // The script takes no chunk over the size it announced, 1M (post_max_size) minus room for the headers.
        (await CallAsync(HttpMethod.Post, $"operation=upload-chunk&upload={upload}&offset=2",
            RandomNumberGenerator.GetBytes(1_200_000))).Code.ShouldBe("chunk_too_large");
        (await CallAsync(HttpMethod.Get, $"operation=upload-status&upload={upload}")).Body!.Value<long>("received")
            .ShouldBe(2);

        (await CallAsync(HttpMethod.Post,
                $"operation=upload-finish&upload={upload}&path=x.zip&size=2&sha256={new string('0', 64)}"))
            .Code.ShouldBe("checksum_mismatch");
        (await CallAsync(HttpMethod.Get, $"operation=upload-status&upload={upload}")).Body!.Value<long>("received")
            .ShouldBe(0); // the broken upload is gone
        (await ExistsOnServerAsync("x.zip")).ShouldBeFalse();

        // An upload that was never finished disappears after a day.
        (await CallAsync(HttpMethod.Post, $"operation=upload-chunk&upload={upload}&offset=0", [1])).Status
            .ShouldBe(HttpStatusCode.OK);
        await _context.Server.ExecInPhpAsync("touch", "-d", "2 days ago",
            $"/var/www/html/.nupdate-transfer/uploads/{upload}.part");
        (await CallAsync(HttpMethod.Get, "operation=info")).Status.ShouldBe(HttpStatusCode.OK);
        (await ExistsOnServerAsync($".nupdate-transfer/uploads/{upload}.part")).ShouldBeFalse();
    }
}
