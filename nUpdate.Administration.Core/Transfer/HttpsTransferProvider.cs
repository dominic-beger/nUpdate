using System.Globalization;
using System.IO.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.Core.Transfer;

/// <summary>What <c>nupdate-transfer.php</c> reported when the provider connected.</summary>
public sealed class HttpsServerInfo(int scriptVersion, string phpVersion, long maxChunkSize)
{
    /// <summary>The protocol version of the script, <see cref="HttpsTransferScript.ProtocolVersion" />.</summary>
    public int ScriptVersion { get; } = scriptVersion;

    /// <summary>The PHP version of the server, as PHP reports it.</summary>
    public string PhpVersion { get; } = phpVersion;

    /// <summary>The largest chunk the server accepts in one request, in bytes.</summary>
    public long MaxChunkSize { get; } = maxChunkSize;
}

/// <summary>
///     Publishes through <c>nupdate-transfer.php</c> (see <see cref="HttpsTransferScript" />) over HTTPS. Files go up in
///     chunks: as large as the script allows (at most 8 MiB), halved whenever the server answers 413 or a chunk takes too
///     long, and sent again up to three times from the offset the server has; the script checks size and SHA-256 before
///     the file appears.
/// </summary>
public sealed class HttpsTransferProvider : ITransferProvider
{
    internal const int MinimumChunkSize = 256 * 1024;

    internal const int MaximumChunkSize = 8 * 1024 * 1024;

    /// <summary>How often a chunk is sent again before the upload fails; progress on the server starts the count anew.</summary>
    internal const int Retries = 3;

    /// <summary>The slowest upload that still succeeds: a chunk may take a second per 32 KiB on top of the request timeout.</summary>
    private const int SlowestUploadBytesPerSecond = 32 * 1024;

    /// <summary>The script hashes a finished upload: a second per 16 MiB on top of the request timeout.</summary>
    private const int SlowestHashBytesPerSecond = 16 * 1024 * 1024;

    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly IFileSystem _fileSystem;
    private readonly bool _ownsClient;
    private readonly string _secret;
    private readonly bool _secretInHeaderOnly;

    /// <summary>The size of the next chunk; it only shrinks, so later files skip the sizes the server refused.</summary>
    private int _chunkSize = MaximumChunkSize;

    /// <param name="endpoint">The URL of <c>nupdate-transfer.php</c>; it has to use https.</param>
    /// <param name="secret">The transfer secret whose hash the script's configuration holds.</param>
    /// <param name="client">
    ///     The client the requests go through (proxy, HTTP authentication). It should follow no redirects and have no
    ///     timeout: the provider gives every request one that fits its size (see
    ///     <see cref="IProjectHttpClientFactory.CreateTransferClient" />).
    /// </param>
    /// <param name="ownsClient">Whether disposing the provider disposes the client.</param>
    /// <param name="secretInHeaderOnly">
    ///     Send the secret only as <c>X-nUpdate-Secret</c>, because <c>Authorization</c> carries HTTP basic
    ///     authentication.
    /// </param>
    /// <param name="fileSystem">Reads uploads and writes downloads.</param>
    /// <exception cref="TransferException">The endpoint does not use https.</exception>
    public HttpsTransferProvider(Uri endpoint, string secret, HttpClient client, bool ownsClient,
        bool secretInHeaderOnly, IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        RequireHttps(endpoint);
        _endpoint = endpoint;
        _secret = secret;
        _ownsClient = ownsClient;
        _secretInHeaderOnly = secretInHeaderOnly;
    }

    /// <exception cref="TransferException">The endpoint does not use https: the secret would travel in clear text.</exception>
    internal static void RequireHttps(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps)
            throw new TransferException(
                $"The transfer script has to be reached over HTTPS, but its URL is {endpoint}. Enter an https:// URL for the script.");
    }

    /// <summary>What the script reported on <see cref="ConnectAsync" />; <c>null</c> before.</summary>
    public HttpsServerInfo? Server { get; private set; }

    /// <summary>The pause before a chunk is sent again, multiplied by the number of failed attempts.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the script may take to answer; uploads get more time by their size.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "info", [], null, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Headers.TryGetValues(HttpsTransferScript.VersionHeader, out var values) ||
            !int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            throw NotTheScript(response);
        if (version < HttpsTransferScript.ProtocolVersion)
            throw new TransferException(
                $"The transfer script at {_endpoint} is outdated (version {version}; this nUpdate Administration needs version {HttpsTransferScript.ProtocolVersion}). Export the server files in the project settings and replace {HttpsTransferScript.ScriptFileName} on the server.");
        if (version > HttpsTransferScript.ProtocolVersion)
            throw new TransferException(
                $"The transfer script at {_endpoint} is newer (version {version}) than this nUpdate Administration, which speaks version {HttpsTransferScript.ProtocolVersion}. Update nUpdate Administration.");
        var info = await ReadJsonAsync(response, "info", string.Empty, cancellationToken).ConfigureAwait(false);
        if (info.Value<string>("api") != "nupdate-transfer")
            throw NotTheScript(response);
        Server = new HttpsServerInfo(version, info.Value<string>("php") ?? "unknown",
            info.Value<long?>("maxChunkSize") ?? MaximumChunkSize);
        _chunkSize = (int)Math.Clamp(Server.MaxChunkSize, 1, MaximumChunkSize);
    }

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken cancellationToken = default) =>
        await TypeAsync(remotePath, cancellationToken).ConfigureAwait(false) == "file";

    public async Task<bool> DirectoryExistsAsync(string remotePath, CancellationToken cancellationToken = default) =>
        await TypeAsync(remotePath, cancellationToken).ConfigureAwait(false) == "directory";

    public async Task<IReadOnlyList<ServerItem>> ListAsync(string remotePath, bool recursive,
        CancellationToken cancellationToken = default)
    {
        var path = Normalize(remotePath);
        var result = await GetJsonAsync("list", path, [("path", path), ("recursive", recursive ? "1" : "0")],
            cancellationToken).ConfigureAwait(false);
        return result["items"]!.Select(item => new ServerItem(
            item.Value<string>("name")!,
            item.Value<string>("path")!,
            item.Value<long>("size"),
            item.Value<long?>("modified") is { } modified ? DateTimeOffset.FromUnixTimeSeconds(modified) : null,
            item.Value<string>("type") switch
            {
                "file" => ServerItemType.File,
                "directory" => ServerItemType.Directory,
                _ => ServerItemType.Other,
            })).ToList();
    }

    public Task CreateDirectoryAsync(string remotePath, CancellationToken cancellationToken = default) =>
        PostAsync("mkdir", remotePath, [], cancellationToken);

    public Task DeleteFileAsync(string remotePath, CancellationToken cancellationToken = default) =>
        PostAsync("delete", remotePath, [], cancellationToken);

    public Task DeleteDirectoryAsync(string remotePath, CancellationToken cancellationToken = default) =>
        PostAsync("rmdir", remotePath, [], cancellationToken);

    public Task RenameAsync(string remotePath, string newRemotePath, CancellationToken cancellationToken = default) =>
        PostAsync("rename", remotePath, [("to", Normalize(newRemotePath))], cancellationToken);

    public async Task UploadFileAsync(string localPath, string remotePath,
        IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        Connected();
        var path = Normalize(remotePath);
        var upload = Guid.NewGuid().ToString("N");
        await using var stream = _fileSystem.File.OpenRead(localPath);
        var length = stream.Length;
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)
            .ConfigureAwait(false));
        var buffer = new byte[_chunkSize];
        long offset = 0;
        var failures = 0;
        while (true)
        {
            var size = Math.Min(_chunkSize, buffer.Length);
            stream.Position = offset;
            var count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, size), size, throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            var (outcome, received) = await SendChunkAsync(upload, offset, buffer, count, path, cancellationToken)
                .ConfigureAwait(false);
            if (outcome == ChunkOutcome.TooLarge)
            {
                if (_chunkSize <= MinimumChunkSize)
                    throw new TransferException(
                        $"The server refuses even chunks of {MinimumChunkSize / 1024} KiB for \"{path}\" (HTTP 413). Allow larger requests for {_endpoint}.");
                ShrinkChunks(count);
                continue;
            }

            if (outcome != ChunkOutcome.Stored)
            {
                if (outcome == ChunkOutcome.TimedOut)
                    ShrinkChunks(count);
                if (++failures > Retries)
                    throw new TransferException(
                        $"Uploading \"{path}\" through {_endpoint} failed {failures} times in a row; the connection or the server is not reliable enough.");
                await Task.Delay(RetryDelay * failures, cancellationToken).ConfigureAwait(false);
                received ??= await TryReceivedAsync(upload, path, cancellationToken).ConfigureAwait(false);
            }

            // Progress on the server means the chunk arrived, even when its answer did not.
            if (received > offset)
                failures = 0;
            offset = received ?? offset;
            progress?.Report(new TransferProgress(offset, length));
            if (outcome == ChunkOutcome.Stored && offset >= length)
                break;
        }

        await PostAsync("upload-finish", path,
            [("upload", upload), ("size", length.ToString(CultureInfo.InvariantCulture)), ("sha256", sha256)],
            TimeoutFor(length, SlowestHashBytesPerSecond), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Halves the chunks, starting from what was sent, so a small file does not go up at full size again.</summary>
    private void ShrinkChunks(int sent) =>
        _chunkSize = Math.Max(MinimumChunkSize, Math.Min(_chunkSize, sent) / 2);

    private TimeSpan TimeoutFor(long bytes, int bytesPerSecond) =>
        RequestTimeout + TimeSpan.FromSeconds((double)bytes / bytesPerSecond);

    public async Task DownloadFileAsync(string remotePath, string localPath,
        IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        Connected();
        var path = Normalize(remotePath);
        using var response = await SendAsync(HttpMethod.Get, "download", [("path", path)], null, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, "download", path, cancellationToken).ConfigureAwait(false);
        var total = response.Content.Headers.ContentLength ?? 0;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = _fileSystem.File.Create(localPath);
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
            progress?.Report(new TransferProgress(copied, Math.Max(total, copied)));
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsClient)
            _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private enum ChunkOutcome
    {
        Stored,
        TooLarge,
        TimedOut,
        Failed,
    }

    /// <returns>What became of the chunk, and how many bytes the server has, when its answer said so.</returns>
    private async Task<(ChunkOutcome Outcome, long? Received)> SendChunkAsync(string upload, long offset,
        byte[] buffer, int count, string path, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(buffer, 0, count);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(HttpMethod.Post, "upload-chunk",
                [("upload", upload), ("offset", offset.ToString(CultureInfo.InvariantCulture))], content,
                TimeoutFor(count, SlowestUploadBytesPerSecond), cancellationToken).ConfigureAwait(false);
        }
        catch (TransferException ex)
        {
            return (ex.InnerException is OperationCanceledException ? ChunkOutcome.TimedOut : ChunkOutcome.Failed,
                null);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                return (ChunkOutcome.TooLarge, null);
            // 409: the server has a different offset, usually because the answer to an earlier chunk got lost.
            if (response.StatusCode == HttpStatusCode.Conflict)
                return (ChunkOutcome.Failed, (await TryReadJsonAsync(response, cancellationToken).ConfigureAwait(false))?
                    ["error"]?.Value<long?>("received"));
            if ((int)response.StatusCode >= 500)
                return (ChunkOutcome.Failed, null);
            var received = Received(await ReadJsonAsync(response, "upload-chunk", path, cancellationToken)
                .ConfigureAwait(false), path);
            // A chunk that stored nothing would repeat forever; it counts as a failed attempt.
            return (received > offset || count == 0 ? ChunkOutcome.Stored : ChunkOutcome.Failed, received);
        }
    }

    /// <summary>How many bytes of the upload the server has; <c>null</c> when it cannot say right now.</summary>
    private async Task<long?> TryReceivedAsync(string upload, string path, CancellationToken cancellationToken)
    {
        try
        {
            return Received(await GetJsonAsync("upload-status", path, [("upload", upload)], cancellationToken)
                .ConfigureAwait(false), path);
        }
        catch (TransferException)
        {
            // The chunk is sent again from the same offset; a wrong one is answered with 409 and the right one.
            return null;
        }
    }

    private long Received(JObject answer, string path) =>
        answer.Value<long?>("received") ?? throw new TransferException(
            $"The transfer script at {_endpoint} did not say how much of \"{path}\" it received.");

    private async Task<string?> TypeAsync(string remotePath, CancellationToken cancellationToken)
    {
        var path = Normalize(remotePath);
        var result = await GetJsonAsync("exists", path, [("path", path)], cancellationToken).ConfigureAwait(false);
        return result.Value<string?>("type");
    }

    private async Task<JObject> GetJsonAsync(string operation, string path,
        (string Name, string Value)[] parameters, CancellationToken cancellationToken)
    {
        Connected();
        using var response = await SendAsync(HttpMethod.Get, operation, parameters, null, cancellationToken)
            .ConfigureAwait(false);
        return await ReadJsonAsync(response, operation, path, cancellationToken).ConfigureAwait(false);
    }

    private Task PostAsync(string operation, string remotePath, (string Name, string Value)[] parameters,
        CancellationToken cancellationToken) => PostAsync(operation, remotePath, parameters, null, cancellationToken);

    private async Task PostAsync(string operation, string remotePath, (string Name, string Value)[] parameters,
        TimeSpan? timeout, CancellationToken cancellationToken)
    {
        Connected();
        var path = Normalize(remotePath);
        using var response = await SendAsync(HttpMethod.Post, operation, [("path", path), .. parameters], null,
            timeout, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, operation, path, cancellationToken).ConfigureAwait(false);
        // The script answers these with 204 only; anything else means PHP printed an error before the script could.
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new TransferException(
                $"The transfer script answered {operation} of {Target(path)} with HTTP {(int)response.StatusCode} instead of 204, so it may not have happened. Check the PHP error log of the web server.");
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string operation,
        (string Name, string Value)[] parameters, HttpContent? content, CancellationToken cancellationToken) =>
        SendAsync(method, operation, parameters, content, null, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string operation,
        (string Name, string Value)[] parameters, HttpContent? content, TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var query = new StringBuilder("operation=").Append(operation);
        foreach (var (name, value) in parameters)
            query.Append('&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        using var request = new HttpRequestMessage(method, new UriBuilder(_endpoint) { Query = query.ToString() }.Uri);
        request.Content = content;
        if (!_secretInHeaderOnly)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        request.Headers.Add("X-nUpdate-Secret", _secret);
        var limit = timeout ?? RequestTimeout;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(limit);
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TransferException($"The transfer script at {_endpoint} could not be reached: {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransferException(
                $"The transfer script at {_endpoint} did not answer {operation} within {limit.TotalSeconds:0} seconds.", ex);
        }
    }

    private async Task<JObject> ReadJsonAsync(HttpResponseMessage response, string operation, string path,
        CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, operation, path, cancellationToken).ConfigureAwait(false);
        return await TryReadJsonAsync(response, cancellationToken).ConfigureAwait(false) ??
               throw new TransferException(
                   $"The transfer script at {_endpoint} sent an answer to {operation} that is not JSON. Check that the web server runs PHP for {HttpsTransferScript.ScriptFileName}.");
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, string path,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        if (!response.Headers.Contains(HttpsTransferScript.VersionHeader))
            throw NotTheScript(response);
        var message = (await TryReadJsonAsync(response, cancellationToken).ConfigureAwait(false))?["error"]?
            .Value<string>("message") ?? response.ReasonPhrase;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new TransferException(
                $"The transfer script at {_endpoint} rejected the transfer secret. Export the server files again and replace {HttpsTransferScript.ConfigFileName} on the server.");
        throw new TransferException(
            $"The transfer script refused {operation} of {Target(path)} (HTTP {(int)response.StatusCode}): {message}");
    }

    private static string Target(string path) => path.Length == 0 ? "the script's folder" : $"\"{path}\"";

    private TransferException NotTheScript(HttpResponseMessage response) =>
        new((int)response.StatusCode is >= 300 and < 400
            ? $"{_endpoint} redirects to {response.Headers.Location?.ToString() ?? "another address"} (HTTP {(int)response.StatusCode}). Enter the address the script really has as the script URL."
            : response.StatusCode switch
            {
                HttpStatusCode.NotFound =>
                    $"There is no nUpdate transfer script at {_endpoint}. Export the server files and upload them into the folder of the update URL.",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    $"The web server refused access to {_endpoint} (HTTP {(int)response.StatusCode}). Check the HTTP authentication of the project.",
                _ =>
                    $"The server did not answer as the nUpdate transfer script at {_endpoint} (HTTP {(int)response.StatusCode}). Check that the web server runs PHP for {HttpsTransferScript.ScriptFileName}.",
            });

    private static async Task<JObject?> TryReadJsonAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JToken.Parse(text) as JObject;
        }
        catch (Newtonsoft.Json.JsonReaderException)
        {
            return null;
        }
    }

    private HttpsServerInfo Connected() =>
        Server ?? throw new InvalidOperationException("The HTTPS transfer is not connected.");

    private static string Normalize(string remotePath)
    {
        ArgumentNullException.ThrowIfNull(remotePath);
        return remotePath.Replace('\\', '/').Trim('/');
    }
}
