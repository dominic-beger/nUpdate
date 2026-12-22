using System.Globalization;
using nUpdate.Administration.TransferInterface;
using nUpdate.Administration.ViewModels;
using nUpdate.Administration.Views.Controls;

namespace nUpdate.Tests.Administration.App;

public class TransferProtocolNamesTests
{
    [Theory]
    [InlineData(TransferProtocol.Sftp, "SFTP")]
    [InlineData(TransferProtocol.Https, "HTTPS (PHP script)")]
    [InlineData(TransferProtocol.FtpsExplicit, "FTPS (explicit TLS)")]
    [InlineData(TransferProtocol.FtpsImplicit, "FTPS (implicit TLS)")]
    [InlineData(TransferProtocol.Ftp, "FTP (unencrypted)")]
    [InlineData(TransferProtocol.Plugin, "Plugin")]
    [InlineData((TransferProtocol)99, "99")]
    public void Names_SayWhatSetsTheProtocolsApart(TransferProtocol protocol, string display)
    {
        TransferProtocolNames.Display(protocol).ShouldBe(display);
        Converters.ProtocolName.Convert(protocol, typeof(string), null, CultureInfo.InvariantCulture).ShouldBe(display);
    }
}
