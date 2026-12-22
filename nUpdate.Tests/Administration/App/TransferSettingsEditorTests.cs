using nUpdate.Administration.Core.Models;
using nUpdate.Administration.Core.Transfer;
using nUpdate.Administration.Services;
using nUpdate.Administration.TransferInterface;
using nUpdate.Administration.ViewModels;

namespace nUpdate.Tests.Administration.App;

/// <summary>The transfer settings editor used by the wizard and the settings dialog.</summary>
public class TransferSettingsEditorTests
{
    private readonly AppTestContext _context = new();

    private TransferSettingsEditorViewModel Transfer => _context.Factory.Create<TransferSettingsEditorViewModel>();

    [Fact]
    public void TransferEditor_AdjustsDefaultPortsPerProtocol()
    {
        var editor = Transfer;
        editor.Protocol.ShouldBe(TransferProtocol.Sftp); // the recommended default
        editor.Port.ShouldBe(22);
        editor.Protocols[0].ShouldBe(TransferProtocol.Sftp);
        editor.Protocol = TransferProtocol.Ftp;
        editor.Port.ShouldBe(21);
        editor.Protocol = TransferProtocol.Sftp;
        editor.Port.ShouldBe(22);
        editor.Protocol = TransferProtocol.FtpsImplicit;
        editor.Port.ShouldBe(990);
        editor.Protocol = TransferProtocol.FtpsExplicit;
        editor.Port.ShouldBe(21);
        editor.Port = 8021;
        editor.Protocol = TransferProtocol.Sftp;
        editor.Port.ShouldBe(8021);
        editor.Protocol = TransferProtocol.Plugin;
        editor.Port.ShouldBe(8021);
        editor.IsPlugin.ShouldBeTrue();
    }

    [Fact]
    public void TransferEditor_RoundTripsSettingsAndSecrets()
    {
        var editor = Transfer;
        var settings = new TransferSettings
        {
            Protocol = TransferProtocol.Sftp,
            Host = "h",
            Port = 2222,
            Directory = "/d",
            Username = "u",
            UsePassiveMode = false,
            TrustedCertificateFingerprint = "cert",
            SftpPrivateKeyPath = "/key",
            TrustedHostKeyFingerprint = "host",
            PluginAssemblyPath = null,
            Proxy = new ProxySettings { Address = "http://proxy", Username = "pu" },
        };
        editor.Load(settings,
            new ProjectSecrets { TransferPassword = "pw", SftpKeyPassphrase = "pass", ProxyPassword = "pp" });

        editor.IsSftp.ShouldBeTrue();
        editor.IsFtp.ShouldBeFalse();
        editor.IsPlugin.ShouldBeFalse();
        editor.Port.ShouldBe(2222);
        editor.UseProxy.ShouldBeTrue();
        var back = editor.ToSettings();
        back.Protocol.ShouldBe(TransferProtocol.Sftp);
        back.Host.ShouldBe("h");
        back.Directory.ShouldBe("/d");
        back.SftpPrivateKeyPath.ShouldBe("/key");
        back.TrustedHostKeyFingerprint.ShouldBe("host");
        back.Proxy!.Address.ShouldBe("http://proxy");
        back.Proxy.Username.ShouldBe("pu");
        var secrets = new ProjectSecrets();
        editor.ApplySecrets(secrets);
        secrets.TransferPassword.ShouldBe("pw");
        secrets.SftpKeyPassphrase.ShouldBe("pass");
        secrets.ProxyPassword.ShouldBe("pp");

        editor.Directory = " ";
        editor.SftpPrivateKeyPath = " ";
        editor.PluginAssemblyPath = " ";
        editor.ProxyUsername = "";
        editor.Password = "";
        editor.SftpKeyPassphrase = "";
        editor.ProxyPassword = "";
        var cleared = editor.ToSettings();
        cleared.Directory.ShouldBe("/");
        cleared.SftpPrivateKeyPath.ShouldBeNull();
        cleared.PluginAssemblyPath.ShouldBeNull();
        cleared.Proxy!.Username.ShouldBeNull();
        editor.UseProxy = false;
        editor.ToSettings().Proxy.ShouldBeNull();
        editor.ApplySecrets(secrets);
        secrets.TransferPassword.ShouldBeNull();
        secrets.SftpKeyPassphrase.ShouldBeNull();
        secrets.ProxyPassword.ShouldBeNull();
        editor.Protocols.ShouldBe([
            TransferProtocol.Sftp, TransferProtocol.Https, TransferProtocol.FtpsExplicit, TransferProtocol.FtpsImplicit,
            TransferProtocol.Ftp, TransferProtocol.Plugin
        ]);
        Should.Throw<ArgumentNullException>(() => editor.Load(null!, new ProjectSecrets()));
        Should.Throw<ArgumentNullException>(() => editor.Load(settings, null!));
        Should.Throw<ArgumentNullException>(() => editor.ApplySecrets(null!));
    }

    [Fact]
    public void TransferEditor_LoadsSettingsWithoutOptionalParts()
    {
        var editor = _context.Factory.Create<TransferSettingsEditorViewModel>();
        editor.Load(
            new TransferSettings
            {
                Protocol = TransferProtocol.Plugin,
                PluginAssemblyPath = "/p.dll",
                Proxy = new ProxySettings { Address = "http://p" }
            }, new ProjectSecrets());
        editor.PluginAssemblyPath.ShouldBe("/p.dll");
        editor.SftpPrivateKeyPath.ShouldBe("");
        editor.Password.ShouldBe("");
        editor.ProxyUsername.ShouldBe("");
        editor.UseProxy.ShouldBeTrue();
        editor.ProxyAddress = " ";
        editor.ToSettings().Proxy.ShouldBeNull();

        editor.Port = 21;
        editor.Protocol = TransferProtocol.FtpsImplicit;
        editor.Port.ShouldBe(990);
        editor.Protocol = TransferProtocol.Ftp;
        editor.Port.ShouldBe(21);
        editor.Port = 22;
        editor.Protocol = TransferProtocol.FtpsImplicit;
        editor.Port.ShouldBe(990);
        editor.Protocol = TransferProtocol.Sftp;
        editor.Port.ShouldBe(22);
        editor.Port = 990;
        editor.Protocol = TransferProtocol.FtpsImplicit;
        editor.Port.ShouldBe(990);
        editor.Protocol = TransferProtocol.Sftp;
        editor.Port.ShouldBe(22);
        editor.Protocol = TransferProtocol.Plugin;
        editor.Port.ShouldBe(22);
    }

    [Fact]
    public void TransferEditor_Validates()
    {
        var editor = Transfer;
        editor.Protocol = TransferProtocol.Ftp;
        editor.Validate().ShouldBe("Enter the server host name.");
        editor.Host = "h";
        editor.Port = 0;
        editor.Validate().ShouldBe("The port must be between 1 and 65535.");
        editor.Port = 21;
        editor.Validate().ShouldBe("Enter the user name.");
        editor.Username = "u";
        editor.Validate().ShouldBe("Enter the password.");
        editor.Password = "p";
        editor.Validate().ShouldBeNull();
        editor.Protocol = TransferProtocol.Sftp;
        editor.Password = "";
        editor.Validate().ShouldBe("Enter a password or choose a private key file.");
        editor.SftpPrivateKeyPath = "/key";
        editor.Validate().ShouldBeNull();
        editor.Protocol = TransferProtocol.Plugin;
        editor.Validate().ShouldBe("Choose the plugin assembly.");
        editor.PluginAssemblyPath = "/p.dll";
        editor.Validate().ShouldBeNull();
    }

    [Fact]
    public async Task TransferEditor_BrowsesFiles()
    {
        var editor = Transfer;
        _context.Files.PickFileAsync(Arg.Any<string>(), Arg.Any<FileTypeFilter[]>()).Returns("/picked");
        await editor.BrowseKeyFileCommand.ExecuteAsync(null);
        editor.SftpPrivateKeyPath.ShouldBe("/picked");
        await editor.BrowsePluginCommand.ExecuteAsync(null);
        editor.PluginAssemblyPath.ShouldBe("/picked");
        _context.Files.PickFileAsync(Arg.Any<string>(), Arg.Any<FileTypeFilter[]>()).Returns((string?)null);
        editor.SftpPrivateKeyPath = "keep";
        await editor.BrowseKeyFileCommand.ExecuteAsync(null);
        editor.SftpPrivateKeyPath.ShouldBe("keep");
        await editor.BrowsePluginCommand.ExecuteAsync(null);
        editor.PluginAssemblyPath.ShouldBe("/picked");
    }

    [Fact]
    public async Task TransferEditor_TestConnection_HandlesTrustAndErrors()
    {
        var editor = Transfer;
        editor.Protocol = TransferProtocol.Ftp;
        (await editor.TestConnectionAsync()).ShouldBeFalse();
        editor.TestResult.ShouldBe("Enter the server host name.");

        editor.Host = "h";
        editor.Username = "u";
        editor.Password = "p";
        (await editor.TestConnectionAsync()).ShouldBeTrue();
        editor.TestResult.ShouldBe("Connection successful.");
        editor.IsTesting.ShouldBeFalse();

        _context.Projects.TestConnectionAsync(Arg.Any<UpdateProject>(), Arg.Any<ProjectSecrets>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new TransferException("refused"));
        (await editor.TestConnectionAsync()).ShouldBeFalse();
        editor.TestResult.ShouldBe("refused");

        var calls = 0;
        _context.Projects.TestConnectionAsync(Arg.Any<UpdateProject>(), Arg.Any<ProjectSecrets>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
                calls++ == 0
                    ? Task.FromException<HttpsServerInfo?>(new UntrustedServerException("unknown", "abc", "CN=h"))
                    : Task.FromResult<HttpsServerInfo?>(null));
        _context.Dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(true);
        (await editor.TestConnectionAsync()).ShouldBeTrue();
        editor.TrustedCertificateFingerprint.ShouldBe("abc");

        editor.Protocol = TransferProtocol.Sftp;
        calls = 0;
        (await editor.TestConnectionAsync()).ShouldBeTrue();
        editor.TrustedHostKeyFingerprint.ShouldBe("abc");

        calls = 0;
        _context.Dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(false);
        (await editor.TestConnectionAsync()).ShouldBeFalse();
        editor.TestResult.ShouldBe("The host key was not trusted.");

        // Without a fingerprint there is nothing to trust; the exception is reported like any other transfer error.
        _context.Projects.TestConnectionAsync(Arg.Any<UpdateProject>(), Arg.Any<ProjectSecrets>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new UntrustedServerException("no fingerprint"));
        (await editor.TestConnectionAsync()).ShouldBeFalse();
        editor.TestResult.ShouldBe("no fingerprint");
    }

    [Fact]
    public async Task TransferEditor_ReportsInvalidSettingsInsteadOfThrowing()
    {
        var editor = _context.Factory.Create<TransferSettingsEditorViewModel>();
        editor.Host = "h";
        editor.Username = "u";
        editor.Password = "p";
        _context.Projects.TestConnectionAsync(Arg.Any<UpdateProject>(), Arg.Any<ProjectSecrets>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArgumentException("bad proxy"));
        (await editor.TestConnectionAsync()).ShouldBeFalse();
        editor.TestResult.ShouldBe("bad proxy");
    }

    private TransferSettingsEditorViewModel HttpsEditor(string updateUrl = "https://updates.example.com/demo/")
    {
        var editor = Transfer;
        editor.SetContext(() => updateUrl, () => null, () => null);
        editor.Protocol = TransferProtocol.Https;
        return editor;
    }

    [Fact]
    public void Https_GeneratesASecretThatNeverBecomesAnotherPassword()
    {
        var editor = Transfer;
        editor.Password = "sftp password";
        editor.Protocol = TransferProtocol.Https;
        editor.IsHttps.ShouldBeTrue();
        editor.IsServer.ShouldBeFalse();
        var secret = editor.Password;
        secret.Length.ShouldBeGreaterThan(20);
        secret.ShouldNotBe("sftp password");

        editor.Protocol = TransferProtocol.Sftp;
        editor.Password.ShouldBeEmpty();
        editor.IsServer.ShouldBeTrue();
        editor.Protocol = TransferProtocol.Https;
        editor.Password.ShouldBe(secret); // switching back keeps the secret
        editor.ScriptFileName.ShouldBe("nupdate-transfer.php");
    }

    [Fact]
    public void Https_LoadsAndSavesTheScriptUrlAndTheSecret()
    {
        var editor = Transfer;
        editor.Load(new TransferSettings
        {
            Protocol = TransferProtocol.Https,
            Host = "old.example.com",
            Username = "old",
            Directory = "/old",
            EndpointUrl = "https://other.example.com/x.php",
        }, new ProjectSecrets { TransferPassword = "stored secret" });
        editor.Password.ShouldBe("stored secret");
        editor.EndpointUrl.ShouldBe("https://other.example.com/x.php");

        var settings = editor.ToSettings();
        settings.Protocol.ShouldBe(TransferProtocol.Https);
        settings.EndpointUrl.ShouldBe("https://other.example.com/x.php");
        settings.Host.ShouldBeEmpty();
        settings.Username.ShouldBeEmpty();
        settings.Directory.ShouldBe("/");

        editor.Protocol = TransferProtocol.Ftp;
        editor.Protocol = TransferProtocol.Https;
        editor.Password.ShouldBe("stored secret");
        editor.EndpointUrl = " ";
        editor.ToSettings().EndpointUrl.ShouldBeNull();
        editor.Protocol = TransferProtocol.Sftp;
        editor.EndpointUrl = "https://other.example.com/x.php";
        editor.ToSettings().EndpointUrl.ShouldBeNull();
    }

    [Fact]
    public void Https_ValidatesTheSecretAndTheEncryptedConnection()
    {
        var editor = HttpsEditor();
        editor.Validate().ShouldBeNull();
        editor.EndpointUrl = "http://other.example.com/x.php";
        editor.Validate().ShouldBe("The script URL has to start with https://.");
        editor.EndpointUrl = "x.php"; // a renamed script, still next to the feed
        editor.Validate().ShouldBeNull();
        // The script publishes into its own folder, so another folder would put the feed in the wrong place.
        editor.EndpointUrl = "tools/x.php";
        editor.Validate()!.ShouldStartWith("The script publishes into its own folder");
        editor.EndpointUrl = "..\\x.php";
        editor.Validate()!.ShouldStartWith("The script publishes into its own folder");
        editor.EndpointUrl = "x.php";
        editor.Password = string.Empty;
        editor.Validate()!.ShouldStartWith("Generate a transfer secret");

        var plain = HttpsEditor("http://updates.example.com/");
        plain.Validate()!.ShouldStartWith("The update URL uses http.");
        plain.EndpointUrl = "https://secure.example.com/nupdate-transfer.php";
        plain.Validate().ShouldBeNull();

        HttpsEditor("not a url").Validate()!.ShouldStartWith("Enter a valid update URL first");
        Should.Throw<ArgumentNullException>(() => editor.SetContext(null!, () => null, () => null));
        Should.Throw<ArgumentNullException>(() => editor.SetContext(() => "", null!, () => null));
        Should.Throw<ArgumentNullException>(() => editor.SetContext(() => "", () => null, null!));
    }

    [Fact]
    public async Task Https_CopiesAndRegeneratesTheSecretAfterAsking()
    {
        var editor = HttpsEditor();
        var secret = editor.Password;
        await editor.CopySecretCommand.ExecuteAsync(null);
        await _context.Clipboard.Received().SetTextAsync(secret);

        _context.Dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), "Generate", "Cancel").Returns(false);
        await editor.GenerateSecretCommand.ExecuteAsync(null);
        editor.Password.ShouldBe(secret);

        _context.Dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), "Generate", "Cancel").Returns(true);
        await editor.GenerateSecretCommand.ExecuteAsync(null);
        editor.Password.ShouldNotBe(secret);
        var generated = editor.Password;
        editor.Protocol = TransferProtocol.Sftp;
        editor.Protocol = TransferProtocol.Https;
        editor.Password.ShouldBe(generated);
    }

    [Fact]
    public async Task Https_ExportsTheServerFilesWithTheCurrentSecret()
    {
        var editor = HttpsEditor();
        _context.Files.PickFolderAsync(Arg.Any<string>()).Returns((string?)null);
        await editor.ExportServerFilesCommand.ExecuteAsync(null);
        await _context.Dialogs.DidNotReceiveWithAnyArgs().ShowInfoAsync(default!, default!);

        _context.Files.PickFolderAsync(Arg.Any<string>()).Returns("/export");
        await editor.ExportServerFilesCommand.ExecuteAsync(null);
        _context.FileSystem.File.ReadAllText("/export/nupdate-transfer.php").ShouldBe(HttpsTransferScript.Script);
        _context.FileSystem.File.ReadAllText("/export/nupdate-transfer.config.php")
            .ShouldBe(HttpsTransferScript.RenderConfig(editor.Password));
        await _context.Dialogs.Received().ShowInfoAsync("Server files exported", Arg.Is<string>(m => m.Contains("/export")));

        _context.FileSystem.AddFile("/blocked", new System.IO.Abstractions.TestingHelpers.MockFileData("a file"));
        _context.Files.PickFolderAsync(Arg.Any<string>()).Returns("/blocked");
        await editor.ExportServerFilesCommand.ExecuteAsync(null);
        await _context.Dialogs.Received().ShowErrorAsync("Export failed", Arg.Any<string>());

        // Without a secret there is nothing to export, and no folder is asked for.
        _context.Files.ClearReceivedCalls();
        editor.Password = string.Empty;
        await editor.ExportServerFilesCommand.ExecuteAsync(null);
        await _context.Dialogs.Received().ShowErrorAsync("Export failed", "Generate a transfer secret first.");
        await _context.Files.DidNotReceiveWithAnyArgs().PickFolderAsync(default!);
    }

    [Fact]
    public void Https_ShowsWhereTheScriptIsLookedFor()
    {
        var updateUrl = "https://updates.example.com/demo/";
        var editor = Transfer;
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        editor.EndpointPlaceholder.ShouldBe("Empty: nupdate-transfer.php next to the feed");
        editor.SetContext(() => updateUrl, () => null, () => null);
        editor.EndpointPlaceholder.ShouldBe("https://updates.example.com/demo/nupdate-transfer.php");
        changed.ShouldContain(nameof(editor.EndpointPlaceholder));

        changed.Clear();
        updateUrl = "https://other.example.com/";
        editor.UpdateUrlChanged();
        changed.ShouldBe([nameof(editor.EndpointPlaceholder)]);
        editor.EndpointPlaceholder.ShouldBe("https://other.example.com/nupdate-transfer.php");
        updateUrl = "not a URL";
        editor.EndpointPlaceholder.ShouldBe("Empty: nupdate-transfer.php next to the feed");
    }

    [Fact]
    public void Https_LoadsAProjectWithoutItsSecretWithoutMakingANewOne()
    {
        // A new secret would no longer match the configuration on the server.
        var editor = Transfer;
        editor.Load(new TransferSettings { Protocol = TransferProtocol.Https }, new ProjectSecrets());
        editor.Password.ShouldBeEmpty();
        editor.Protocol = TransferProtocol.Sftp;
        editor.Protocol = TransferProtocol.Https;
        editor.Password.ShouldBeEmpty();
    }

    [Fact]
    public async Task Https_TestsTheConnectionWithTheProjectContext()
    {
        var editor = Transfer;
        editor.SetContext(() => "https://updates.example.com/demo/",
            () => new HttpAuthenticationSettings { Username = "web" }, () => "web password");
        editor.Protocol = TransferProtocol.Https;
        UpdateProject? tested = null;
        ProjectSecrets? secrets = null;
        _context.Projects.TestConnectionAsync(Arg.Do<UpdateProject>(p => tested = p),
                Arg.Do<ProjectSecrets>(s => secrets = s), Arg.Any<CancellationToken>())
            .Returns(new HttpsServerInfo(1, "8.3.0", 1000));

        (await editor.TestConnectionAsync()).ShouldBeTrue();

        editor.TestResult.ShouldBe("Connection successful: transfer script version 1, PHP 8.3.0.");
        tested!.UpdateUrl.ShouldBe("https://updates.example.com/demo/");
        tested.HttpAuthentication!.Username.ShouldBe("web");
        tested.Transfer.Protocol.ShouldBe(TransferProtocol.Https);
        secrets!.HttpAuthenticationPassword.ShouldBe("web password");
        secrets.TransferPassword.ShouldBe(editor.Password);
    }
}
