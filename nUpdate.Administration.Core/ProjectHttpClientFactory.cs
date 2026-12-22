using System.Net;
using nUpdate.Administration.Core.Models;
using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.Core;

/// <summary>Creates HTTP clients configured with a project's proxy and HTTP authentication.</summary>
public interface IProjectHttpClientFactory
{
    HttpClient Create(UpdateProject project, ProjectSecrets secrets);

    /// <summary>
    ///     A client for <c>nupdate-transfer.php</c>: it follows no redirects, which would turn uploads into GET
    ///     requests and carry the secret elsewhere, and it has no overall timeout, because the HTTPS transfer gives each
    ///     request one that fits its size.
    /// </summary>
    HttpClient CreateTransferClient(UpdateProject project, ProjectSecrets secrets);
}

public sealed class ProjectHttpClientFactory : IProjectHttpClientFactory
{
    private readonly HttpMessageHandler? _handler;

    public ProjectHttpClientFactory()
    {
    }

    /// <summary>For tests: every created client sends through the given handler.</summary>
    public ProjectHttpClientFactory(HttpMessageHandler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public HttpClient Create(UpdateProject project, ProjectSecrets secrets) => Create(project, secrets, false);

    public HttpClient CreateTransferClient(UpdateProject project, ProjectSecrets secrets) =>
        Create(project, secrets, true);

    private HttpClient Create(UpdateProject project, ProjectSecrets secrets, bool forTransfer)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(secrets);
        return _handler is not null
            ? Configure(new HttpClient(_handler, disposeHandler: false), forTransfer)
            : CreateClient(project.Transfer.Proxy, secrets.ProxyPassword, project.HttpAuthentication,
                secrets.HttpAuthenticationPassword, forTransfer);
    }

    /// <summary>
    ///     A client with the given proxy and HTTP authentication and the user agent; with a 60 second timeout, or for
    ///     the HTTPS transfer without redirects and without a timeout of its own (see <see cref="CreateTransferClient" />).
    /// </summary>
    internal static HttpClient CreateClient(ProxySettings? proxy, string? proxyPassword,
        HttpAuthenticationSettings? authentication, string? authenticationPassword, bool forTransfer) =>
        Configure(new HttpClient(CreateHandler(proxy, proxyPassword, authentication, authenticationPassword, forTransfer),
            disposeHandler: true), forTransfer);

    internal static HttpClientHandler CreateHandler(ProxySettings? proxy, string? proxyPassword,
        HttpAuthenticationSettings? authentication, string? authenticationPassword, bool forTransfer)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = !forTransfer };
        if (proxy is not null && !string.IsNullOrEmpty(proxy.Address))
        {
            var webProxy = new WebProxy(proxy.Address);
            if (!string.IsNullOrEmpty(proxy.Username))
                webProxy.Credentials = new NetworkCredential(proxy.Username, proxyPassword);
            handler.Proxy = webProxy;
            handler.UseProxy = true;
        }

        if (authentication is not null && !string.IsNullOrEmpty(authentication.Username))
        {
            handler.Credentials = new NetworkCredential(authentication.Username, authenticationPassword);
            handler.PreAuthenticate = true;
        }

        return handler;
    }

    private static HttpClient Configure(HttpClient client, bool forTransfer)
    {
        client.Timeout = forTransfer ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            $"nUpdate.Administration/{typeof(ProjectHttpClientFactory).Assembly.GetName().Version!.ToString(2)}");
        client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        { NoCache = true };
        return client;
    }
}
