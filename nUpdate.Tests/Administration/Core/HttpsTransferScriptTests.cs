using System.IO.Abstractions.TestingHelpers;
using nUpdate.Administration.Core.Security;
using nUpdate.Administration.Core.Statistics;
using nUpdate.Administration.Core.Transfer;

namespace nUpdate.Tests.Administration.Core;

public class HttpsTransferScriptTests
{
    [Fact]
    public void Script_SpeaksTheProtocolVersionOfTheProvider()
    {
        HttpsTransferScript.Script.ShouldStartWith("<?php");
        HttpsTransferScript.Script.ShouldContain(
            $"const NUPDATE_TRANSFER_VERSION = {HttpsTransferScript.ProtocolVersion};");
        HttpsTransferScript.Script.ShouldContain($"'{HttpsTransferScript.ScriptFileName}', '{HttpsTransferScript.ConfigFileName}'");
        HttpsTransferScript.Script.ShouldContain($"header('{HttpsTransferScript.VersionHeader}: '");
        // What the provider and the statistics deployment rely on
        HttpsTransferScript.Script.ShouldContain(
            $"const NUPDATE_TRANSFER_MAX_CHUNK = {HttpsTransferProvider.MaximumChunkSize};");
        HttpsTransferScript.Script.ShouldContain(
            $"const NUPDATE_TRANSFER_STATISTICS_FILES = ['{StatisticsScript.ScriptFileName}', '{StatisticsScript.ConfigFileName}'];");
    }

    [Fact]
    public void RenderConfig_StoresOnlyTheHashOfTheSecret()
    {
        var config = HttpsTransferScript.RenderConfig("secret");
        config.ShouldStartWith("<?php\n");
        config.ShouldContain($"$nupdateTransferSecretHash = '{SecretGenerator.HashSecret("secret")}';");
        config.ShouldNotContain("'secret'");
        Should.Throw<ArgumentException>(() => HttpsTransferScript.RenderConfig(""));
    }

    [Fact]
    public async Task Export_WritesBothFilesAndReplacesOldOnes()
    {
        var fileSystem = new MockFileSystem();
        fileSystem.AddFile("/out/nupdate-transfer.config.php", new MockFileData("old"));

        await HttpsTransferScript.ExportAsync(fileSystem, "/out/server", "secret");
        await HttpsTransferScript.ExportAsync(fileSystem, "/out", "secret");

        fileSystem.File.ReadAllText("/out/server/nupdate-transfer.php").ShouldBe(HttpsTransferScript.Script);
        fileSystem.File.ReadAllText("/out/nupdate-transfer.config.php")
            .ShouldBe(HttpsTransferScript.RenderConfig("secret"));
        await Should.ThrowAsync<ArgumentNullException>(() => HttpsTransferScript.ExportAsync(null!, "/out", "s"));
        await Should.ThrowAsync<ArgumentException>(() => HttpsTransferScript.ExportAsync(fileSystem, " ", "s"));
        await Should.ThrowAsync<ArgumentException>(() => HttpsTransferScript.ExportAsync(fileSystem, "/out", ""));
    }
}
