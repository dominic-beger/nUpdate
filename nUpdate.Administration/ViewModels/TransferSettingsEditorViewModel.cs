using System.IO.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using nUpdate.Administration.Core.Models;
using nUpdate.Administration.Core.Projects;
using nUpdate.Administration.Core.Security;
using nUpdate.Administration.Core.Transfer;
using nUpdate.Administration.Services;
using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.ViewModels;

/// <summary>Edits <see cref="TransferSettings" /> plus the matching secrets; shared by the new-project and settings dialogs.</summary>
public partial class TransferSettingsEditorViewModel(
    IProjectService projects,
    IDialogService dialogs,
    IFilePickerService files,
    IClipboardService clipboard,
    IFileSystem fileSystem)
    : ViewModelBase
{
    private readonly IProjectService _projects = projects ?? throw new ArgumentNullException(nameof(projects));
    private readonly IDialogService _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
    private readonly IFilePickerService _files = files ?? throw new ArgumentNullException(nameof(files));
    private readonly IClipboardService _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
    private readonly IFileSystem _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));

    private Func<string> _updateUrl = () => string.Empty;
    private Func<HttpAuthenticationSettings?> _httpAuthentication = () => null;
    private Func<string?> _httpAuthenticationPassword = () => null;

    /// <summary>The HTTPS secret while another protocol is chosen, so switching back keeps it.</summary>
    private string? _httpsSecret;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFtp))]
    [NotifyPropertyChangedFor(nameof(IsSftp))]
    [NotifyPropertyChangedFor(nameof(IsPlugin))]
    [NotifyPropertyChangedFor(nameof(IsHttps))]
    [NotifyPropertyChangedFor(nameof(IsServer))]
    private TransferProtocol _protocol = TransferProtocol.Sftp;

    [ObservableProperty] private string _endpointUrl = string.Empty;

    [ObservableProperty] private string _host = string.Empty;

    [ObservableProperty] private int _port = 22;

    [ObservableProperty] private string _directory = "/";

    [ObservableProperty] private string _username = string.Empty;

    [ObservableProperty] private string _password = string.Empty;

    [ObservableProperty] private bool _usePassiveMode = true;

    [ObservableProperty] private string? _trustedCertificateFingerprint;

    [ObservableProperty] private string _sftpPrivateKeyPath = string.Empty;

    [ObservableProperty] private string _sftpKeyPassphrase = string.Empty;

    [ObservableProperty] private string? _trustedHostKeyFingerprint;

    [ObservableProperty] private string _pluginAssemblyPath = string.Empty;

    [ObservableProperty] private bool _useProxy;

    [ObservableProperty] private string _proxyAddress = string.Empty;

    [ObservableProperty] private string _proxyUsername = string.Empty;

    [ObservableProperty] private string _proxyPassword = string.Empty;

    [ObservableProperty] private string? _testResult;

    [ObservableProperty] private bool _isTesting;

    /// <summary>SFTP first: it is the recommended protocol and the default for new projects.</summary>
    public IReadOnlyList<TransferProtocol> Protocols { get; } =
    [
        TransferProtocol.Sftp, TransferProtocol.Https, TransferProtocol.FtpsExplicit, TransferProtocol.FtpsImplicit,
        TransferProtocol.Ftp, TransferProtocol.Plugin
    ];

    public bool IsFtp =>
        Protocol is TransferProtocol.Ftp or TransferProtocol.FtpsExplicit or TransferProtocol.FtpsImplicit;

    public bool IsSftp => Protocol == TransferProtocol.Sftp;

    public bool IsPlugin => Protocol == TransferProtocol.Plugin;

    public bool IsHttps => Protocol == TransferProtocol.Https;

    /// <summary>FTP, FTPS or SFTP: a server with host, port, user and directory.</summary>
    public bool IsServer => !IsPlugin && !IsHttps;

    public string ScriptFileName => HttpsTransferScript.ScriptFileName;

    /// <summary>Where the script is looked for while the script URL stays empty.</summary>
    public string EndpointPlaceholder
    {
        get
        {
            try
            {
                return HttpsTransferEndpoint.Resolve(new UpdateProject
                { UpdateUrl = _updateUrl(), Transfer = new TransferSettings { Protocol = TransferProtocol.Https } })
                    .ToString();
            }
            catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
            {
                return $"Empty: {ScriptFileName} next to the feed";
            }
        }
    }

    /// <summary>
    ///     The update URL and the HTTP authentication of the project, which HTTPS transfer needs: the script lies next to
    ///     the feed by default, and the web server may ask for the same login as the clients.
    /// </summary>
    public void SetContext(Func<string> updateUrl, Func<HttpAuthenticationSettings?> httpAuthentication,
        Func<string?> httpAuthenticationPassword)
    {
        _updateUrl = updateUrl ?? throw new ArgumentNullException(nameof(updateUrl));
        _httpAuthentication = httpAuthentication ?? throw new ArgumentNullException(nameof(httpAuthentication));
        _httpAuthenticationPassword = httpAuthenticationPassword ??
                                      throw new ArgumentNullException(nameof(httpAuthenticationPassword));
        UpdateUrlChanged();
    }

    /// <summary>Tells the editor that the update URL of the context changed.</summary>
    public void UpdateUrlChanged() => OnPropertyChanged(nameof(EndpointPlaceholder));

    partial void OnProtocolChanged(TransferProtocol oldValue, TransferProtocol newValue)
    {
        Port = newValue switch
        {
            TransferProtocol.Sftp when Port is 21 or 990 => 22,
            TransferProtocol.FtpsImplicit when Port is 21 or 22 => 990,
            TransferProtocol.Ftp or TransferProtocol.FtpsExplicit when Port is 22 or 990 => 21,
            _ => Port,
        };
        // HTTPS uses a generated secret instead of a password; it never becomes the password of another protocol.
        if (newValue == TransferProtocol.Https)
        {
            Password = _httpsSecret ??= SecretGenerator.CreateSecret();
        }
        else if (oldValue == TransferProtocol.Https)
        {
            _httpsSecret = Password;
            Password = string.Empty;
        }
    }

    public void Load(TransferSettings settings, ProjectSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        // The secret of an HTTPS project is kept, never replaced by one the protocol switch would generate.
        _httpsSecret = settings.Protocol == TransferProtocol.Https ? secrets.TransferPassword ?? string.Empty : null;
        Protocol = settings.Protocol;
        Host = settings.Host;
        Port = settings.Port;
        Directory = settings.Directory;
        Username = settings.Username;
        Password = secrets.TransferPassword ?? string.Empty;
        EndpointUrl = settings.EndpointUrl ?? string.Empty;
        UsePassiveMode = settings.UsePassiveMode;
        TrustedCertificateFingerprint = settings.TrustedCertificateFingerprint;
        SftpPrivateKeyPath = settings.SftpPrivateKeyPath ?? string.Empty;
        SftpKeyPassphrase = secrets.SftpKeyPassphrase ?? string.Empty;
        TrustedHostKeyFingerprint = settings.TrustedHostKeyFingerprint;
        PluginAssemblyPath = settings.PluginAssemblyPath ?? string.Empty;
        UseProxy = settings.Proxy is not null;
        ProxyAddress = settings.Proxy?.Address ?? string.Empty;
        ProxyUsername = settings.Proxy?.Username ?? string.Empty;
        ProxyPassword = secrets.ProxyPassword ?? string.Empty;
    }

    public TransferSettings ToSettings() => new()
    {
        Protocol = Protocol,
        Host = IsHttps ? string.Empty : Host.Trim(),
        Port = Port,
        Directory = IsHttps || string.IsNullOrWhiteSpace(Directory) ? "/" : Directory.Trim(),
        Username = IsHttps ? string.Empty : Username.Trim(),
        EndpointUrl = IsHttps && !string.IsNullOrWhiteSpace(EndpointUrl) ? EndpointUrl.Trim() : null,
        UsePassiveMode = UsePassiveMode,
        TrustedCertificateFingerprint = TrustedCertificateFingerprint,
        SftpPrivateKeyPath = string.IsNullOrWhiteSpace(SftpPrivateKeyPath) ? null : SftpPrivateKeyPath.Trim(),
        TrustedHostKeyFingerprint = TrustedHostKeyFingerprint,
        PluginAssemblyPath = string.IsNullOrWhiteSpace(PluginAssemblyPath) ? null : PluginAssemblyPath.Trim(),
        Proxy = UseProxy && !string.IsNullOrWhiteSpace(ProxyAddress)
            ? new ProxySettings
            {
                Address = ProxyAddress.Trim(),
                Username = string.IsNullOrWhiteSpace(ProxyUsername) ? null : ProxyUsername.Trim()
            }
            : null,
    };

    /// <summary>Writes the secret fields into the given secrets.</summary>
    public void ApplySecrets(ProjectSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        secrets.TransferPassword = string.IsNullOrEmpty(Password) ? null : Password;
        secrets.SftpKeyPassphrase = string.IsNullOrEmpty(SftpKeyPassphrase) ? null : SftpKeyPassphrase;
        secrets.ProxyPassword = string.IsNullOrEmpty(ProxyPassword) ? null : ProxyPassword;
    }

    /// <summary>A validation message, or <c>null</c> when the settings are complete.</summary>
    public string? Validate()
    {
        if (IsPlugin)
            return string.IsNullOrWhiteSpace(PluginAssemblyPath) ? "Choose the plugin assembly." : null;
        if (IsHttps)
            return ValidateHttps();
        if (string.IsNullOrWhiteSpace(Host))
            return "Enter the server host name.";
        if (Port is < 1 or > 65535)
            return "The port must be between 1 and 65535.";
        if (string.IsNullOrWhiteSpace(Username))
            return "Enter the user name.";
        if (IsSftp && string.IsNullOrEmpty(Password) && string.IsNullOrWhiteSpace(SftpPrivateKeyPath))
            return "Enter a password or choose a private key file.";
        if (!IsSftp && string.IsNullOrEmpty(Password))
            return "Enter the password.";
        return null;
    }

    private string? ValidateHttps()
    {
        if (string.IsNullOrEmpty(Password))
            return "Generate a transfer secret, then export the server files again.";
        var configured = EndpointUrl.Trim();
        if (!HttpsTransferEndpoint.IsWebUrl(configured) && configured.IndexOfAny(['/', '\\']) >= 0)
            return "The script publishes into its own folder, so it has to lie in the folder of the update URL. Enter only its file name, or its full https:// address.";
        Uri endpoint;
        try
        {
            endpoint = HttpsTransferEndpoint.Resolve(ContextProject());
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            return "Enter a valid update URL first: the transfer script lies next to the feed.";
        }

        if (endpoint.Scheme == Uri.UriSchemeHttps)
            return null;
        return string.IsNullOrWhiteSpace(EndpointUrl)
            ? "The update URL uses http. Enter the https:// URL of the transfer script, which needs an encrypted connection."
            : "The script URL has to start with https://.";
    }

    /// <summary>A project with the context's update URL and HTTP authentication and the settings of this editor.</summary>
    private UpdateProject ContextProject() => new()
    {
        UpdateUrl = _updateUrl(),
        HttpAuthentication = _httpAuthentication(),
        Transfer = ToSettings(),
    };

    [RelayCommand]
    private Task CopySecretAsync() => _clipboard.SetTextAsync(Password);

    /// <summary>Replaces the transfer secret; the server keeps accepting only the old one until the files are exported again.</summary>
    [RelayCommand]
    private async Task GenerateSecretAsync()
    {
        if (!await _dialogs.ConfirmAsync("Generate a new transfer secret?",
                $"The transfer script on the server accepts only the current secret. After generating a new one, export the server files and replace {HttpsTransferScript.ConfigFileName} on the server before you publish.",
                "Generate", "Cancel"))
            return;
        Password = _httpsSecret = SecretGenerator.CreateSecret();
    }

    /// <summary>Saves <c>nupdate-transfer.php</c> and its configuration with the hash of the current secret into a folder.</summary>
    [RelayCommand]
    private async Task ExportServerFilesAsync()
    {
        if (string.IsNullOrEmpty(Password))
        {
            await _dialogs.ShowErrorAsync("Export failed", "Generate a transfer secret first.");
            return;
        }

        var folder = await _files.PickFolderAsync("Choose where to save the server files");
        if (folder is null)
            return;
        try
        {
            await HttpsTransferScript.ExportAsync(_fileSystem, folder, Password);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowErrorAsync("Export failed", ex.Message);
            return;
        }

        await _dialogs.ShowInfoAsync("Server files exported",
            $"Upload {HttpsTransferScript.ScriptFileName} and {HttpsTransferScript.ConfigFileName} from {folder} into the folder of the update URL, then test the connection.");
    }

    [RelayCommand]
    private async Task BrowseKeyFileAsync()
    {
        var path = await _files.PickFileAsync("Choose the SSH private key", FileTypeFilter.All);
        if (path is not null)
            SftpPrivateKeyPath = path;
    }

    [RelayCommand]
    private async Task BrowsePluginAsync()
    {
        var path = await _files.PickFileAsync("Choose the transfer plugin",
            new FileTypeFilter("Assemblies", "*.dll", "*.exe"), FileTypeFilter.All);
        if (path is not null)
            PluginAssemblyPath = path;
    }

    /// <summary>Tests the connection, offering to trust an unknown certificate or host key.</summary>
    [RelayCommand]
    public async Task<bool> TestConnectionAsync()
    {
        var problem = Validate();
        if (problem is not null)
        {
            TestResult = problem;
            return false;
        }

        IsTesting = true;
        TestResult = "Connecting...";
        try
        {
            while (true)
            {
                var project = ContextProject();
                var secrets = new ProjectSecrets { HttpAuthenticationPassword = _httpAuthenticationPassword() };
                ApplySecrets(secrets);
                try
                {
                    var server = await _projects.TestConnectionAsync(project, secrets);
                    TestResult = server is null
                        ? "Connection successful."
                        : $"Connection successful: transfer script version {server.ScriptVersion}, PHP {server.PhpVersion}.";
                    return true;
                }
                catch (UntrustedServerException ex) when (ex.Fingerprint is not null)
                {
                    var what = IsSftp ? "host key" : "certificate";
                    var trust = await _dialogs.ConfirmAsync($"Unknown {what}",
                        $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.Subject}{Environment.NewLine}SHA-256: {ex.Fingerprint}{Environment.NewLine}{Environment.NewLine}Trust this {what}?",
                        "Trust", "Cancel");
                    if (!trust)
                    {
                        TestResult = $"The {what} was not trusted.";
                        return false;
                    }

                    if (IsSftp)
                        TrustedHostKeyFingerprint = ex.Fingerprint;
                    else
                        TrustedCertificateFingerprint = ex.Fingerprint;
                }
                catch (Exception ex) when (ex is TransferException or InvalidOperationException or FileNotFoundException
                                               or NotSupportedException or ArgumentException or UriFormatException)
                {
                    TestResult = ex.Message;
                    return false;
                }
            }
        }
        finally
        {
            IsTesting = false;
        }
    }
}
