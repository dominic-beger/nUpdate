using System.IO.Abstractions;
using nUpdate.Administration.Core.Models;
using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.Core.Transfer;

/// <summary>Creates the transfer provider of a project.</summary>
public interface IProjectTransferFactory
{
    /// <exception cref="TransferException">The HTTPS script URL does not use https.</exception>
    /// <exception cref="InvalidOperationException">The project lacks the update URL or the transfer secret HTTPS needs.</exception>
    ITransferProvider Create(UpdateProject project, ProjectSecrets secrets);
}

/// <summary>
///     HTTPS needs more than the transfer settings: the update URL the script lies next to, and the project's HTTP
///     client with its proxy and HTTP authentication. Every other protocol goes through
///     <see cref="ITransferProviderFactory" />.
/// </summary>
public sealed class ProjectTransferFactory(
    ITransferProviderFactory transfers,
    IProjectHttpClientFactory httpClients,
    IFileSystem fileSystem)
    : IProjectTransferFactory
{
    private readonly ITransferProviderFactory _transfers = transfers ?? throw new ArgumentNullException(nameof(transfers));

    private readonly IProjectHttpClientFactory _httpClients =
        httpClients ?? throw new ArgumentNullException(nameof(httpClients));

    private readonly IFileSystem _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

    public ITransferProvider Create(UpdateProject project, ProjectSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(secrets);
        if (project.Transfer.Protocol != TransferProtocol.Https)
            return _transfers.Create(project.Transfer, secrets.ToTransferCredentials());

        var endpoint = HttpsTransferEndpoint.Resolve(project);
        HttpsTransferProvider.RequireHttps(endpoint);
        if (string.IsNullOrEmpty(secrets.TransferPassword))
            throw new InvalidOperationException("The project has no transfer secret. Enter the project credentials first.");
        // Basic authentication occupies the Authorization header; the script reads the secret from its own header then.
        return new HttpsTransferProvider(endpoint, secrets.TransferPassword,
            _httpClients.CreateTransferClient(project, secrets),
            ownsClient: true, secretInHeaderOnly: !string.IsNullOrEmpty(project.HttpAuthentication?.Username),
            _fileSystem);
    }
}
