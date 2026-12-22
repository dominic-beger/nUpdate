using nUpdate.Administration.Core.Models;

namespace nUpdate.Administration.Core.Transfer;

/// <summary>Where a project reaches <c>nupdate-transfer.php</c>.</summary>
public static class HttpsTransferEndpoint
{
    /// <summary>
    ///     <see cref="TransferInterface.TransferSettings.EndpointUrl" /> when it is an absolute http(s) URL, else that
    ///     path (by default <c>nupdate-transfer.php</c>) relative to the update URL, next to the feed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The URL is relative and the update URL is not valid.</exception>
    public static Uri Resolve(UpdateProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var configured = project.Transfer.EndpointUrl?.Trim();
        if (string.IsNullOrEmpty(configured))
            return project.Resolve(HttpsTransferScript.ScriptFileName);
        return IsWebUrl(configured) ? new Uri(configured) : project.Resolve(configured);
    }

    /// <summary>An absolute http or https URL; a path like "/x" is an absolute file URI on Unix and does not count.</summary>
    public static bool IsWebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
