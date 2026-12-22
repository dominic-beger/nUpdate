using System.Net;
using System.Security.Cryptography;
using System.Web;
using Newtonsoft.Json;

namespace nUpdate.Tests.Administration.Support;

/// <summary>
///     An in-memory stand-in for <c>nupdate-transfer.php</c> that keeps files and directories in dictionaries, with knobs
///     for the answers a real server gives when something goes wrong.
/// </summary>
public sealed class FakeTransferScript : HttpMessageHandler
{
    public const string Secret = "transfer-secret";

    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Directories { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<byte>> Uploads { get; } = new(StringComparer.Ordinal);

    /// <summary>The value of the version header; <c>null</c> leaves the header out.</summary>
    public string? Version { get; set; } = "1";

    public long MaxChunkSize { get; set; } = 8 * 1024 * 1024;

    /// <summary>Chunks larger than this are answered with 413.</summary>
    public long AcceptsChunksUpTo { get; set; } = long.MaxValue;

    /// <summary>Answers to give instead of the normal one, in order; <c>null</c> entries let the request through.</summary>
    public Queue<Func<HttpRequestMessage, HttpResponseMessage?>> Interceptions { get; } = new();

    /// <summary>Operation, Authorization header and X-nUpdate-Secret header of every request.</summary>
    public List<(string Operation, string? Authorization, string? Secret)> Requests { get; } = [];

    /// <summary>The size of every chunk that was sent.</summary>
    public List<int> ChunkSizes { get; } = [];

    /// <summary>Pauses before the next answers, in order, as a slow server does; the client's timeout cuts them short.</summary>
    public Queue<TimeSpan> Stalls { get; } = new();

    public HttpClient CreateClient() => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var operation = query["operation"] ?? string.Empty;
        request.Headers.TryGetValues("X-nUpdate-Secret", out var secrets);
        Requests.Add((operation, request.Headers.Authorization?.ToString(), secrets?.Single()));
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (operation == "upload-chunk")
            ChunkSizes.Add(body.Length);
        if (Stalls.TryDequeue(out var stall))
            await Task.Delay(stall, cancellationToken);
        if (Interceptions.TryDequeue(out var intercept) && intercept(request) is { } replaced)
            return replaced;
        return Answer(request.Method, operation, query, body);
    }

    private HttpResponseMessage Answer(HttpMethod method, string operation,
        System.Collections.Specialized.NameValueCollection query, byte[] body)
    {
        var path = query["path"] ?? string.Empty;
        switch (operation)
        {
            case "info":
                return Json(new { api = "nupdate-transfer", version = 1, php = "8.3.0", maxChunkSize = MaxChunkSize });
            case "exists":
                return Json(new
                {
                    type = Files.ContainsKey(path) ? "file" : Directories.Contains(path) ? "directory" : null
                });
            case "list":
                var prefix = path.Length == 0 ? string.Empty : path + "/";
                var items = Directories.Where(d => d.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(d => new { name = d[(d.LastIndexOf('/') + 1)..], path = d, size = 0L, modified = (long?)1700000000, type = "directory" })
                    .Concat(Files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(f => new
                    {
                        name = f.Key[(f.Key.LastIndexOf('/') + 1)..],
                        path = f.Key,
                        size = (long)f.Value.Length,
                        modified = (long?)null,
                        type = f.Key.EndsWith(".lnk", StringComparison.Ordinal) ? "other" : "file"
                    }));
                return Json(new { items });
            case "mkdir":
                Directories.Add(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent).Versioned(Version);
            case "delete":
                Files.Remove(path);
                return new HttpResponseMessage(HttpStatusCode.NoContent).Versioned(Version);
            case "rmdir":
                Directories.RemoveWhere(d => d == path || d.StartsWith(path + "/", StringComparison.Ordinal));
                foreach (var file in Files.Keys.Where(f => f.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
                    Files.Remove(file);
                return new HttpResponseMessage(HttpStatusCode.NoContent).Versioned(Version);
            case "rename":
                if (!Files.Remove(path, out var moved))
                    return Error(HttpStatusCode.NotFound, "not_found", "The path does not exist.");
                Files[query["to"]!] = moved;
                return new HttpResponseMessage(HttpStatusCode.NoContent).Versioned(Version);
            case "download":
                return Files.TryGetValue(path, out var content)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                        .Versioned(Version)
                    : Error(HttpStatusCode.NotFound, "not_found", "The file does not exist.");
            case "upload-chunk":
                {
                    if (method != HttpMethod.Post)
                        return Error(HttpStatusCode.MethodNotAllowed, "method_not_allowed", "Use POST.");
                    if (body.Length > AcceptsChunksUpTo)
                        return Error(HttpStatusCode.RequestEntityTooLarge, "chunk_too_large", "Send smaller chunks.");
                    var upload = Upload(query["upload"]!);
                    var offset = long.Parse(query["offset"]!, System.Globalization.CultureInfo.InvariantCulture);
                    if (offset != upload.Count)
                        return Json(new { error = new { code = "offset_mismatch", message = "Wrong offset.", received = upload.Count } },
                            HttpStatusCode.Conflict);
                    upload.AddRange(body);
                    return Json(new { received = upload.Count });
                }
            case "upload-status":
                return Json(new { received = Upload(query["upload"]!).Count });
            case "upload-finish":
                {
                    var upload = Upload(query["upload"]!).ToArray();
                    var size = long.Parse(query["size"]!, System.Globalization.CultureInfo.InvariantCulture);
                    if (upload.Length != size || Convert.ToHexStringLower(SHA256.HashData(upload)) != query["sha256"])
                        return Error((HttpStatusCode)422, "checksum_mismatch", "The file does not match.");
                    Files[path] = upload;
                    Uploads.Remove(query["upload"]!);
                    return new HttpResponseMessage(HttpStatusCode.NoContent).Versioned(Version);
                }
            default:
                return Error(HttpStatusCode.BadRequest, "unknown_operation", "Unknown operation.");
        }
    }

    private List<byte> Upload(string id)
    {
        if (!Uploads.TryGetValue(id, out var upload))
            Uploads[id] = upload = [];
        return upload;
    }

    public HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new HttpResponseMessage(status) { Content = new StringContent(JsonConvert.SerializeObject(value)) }
            .Versioned(Version);

    public HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        Json(new { error = new { code, message } }, status);
}

internal static class ResponseExtensions
{
    public static HttpResponseMessage Versioned(this HttpResponseMessage response, string? version)
    {
        if (version is not null)
            response.Headers.Add("X-nUpdate-Transfer-Version", version);
        return response;
    }
}
