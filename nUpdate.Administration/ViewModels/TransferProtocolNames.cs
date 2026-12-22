using nUpdate.Administration.TransferInterface;

namespace nUpdate.Administration.ViewModels;

/// <summary>How the protocols are named in the user interface.</summary>
public static class TransferProtocolNames
{
    /// <summary>The name in the protocol picker, on the project card and in the summary; it says what sets the protocols apart.</summary>
    public static string Display(TransferProtocol protocol) => protocol switch
    {
        TransferProtocol.Sftp => "SFTP",
        TransferProtocol.Https => "HTTPS (PHP script)",
        TransferProtocol.FtpsExplicit => "FTPS (explicit TLS)",
        TransferProtocol.FtpsImplicit => "FTPS (implicit TLS)",
        TransferProtocol.Ftp => "FTP (unencrypted)",
        TransferProtocol.Plugin => "Plugin",
        _ => protocol.ToString(),
    };
}
