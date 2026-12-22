using nUpdate.Administration.TransferInterface;
using nUpdate.Tests.Support;

namespace nUpdate.Tests.Integration.Support;

/// <summary>Exercises every operation of <see cref="ITransferProvider" /> on a connected provider; each provider has to pass it.</summary>
public static class TransferContract
{
    /// <param name="context">Writes the local files.</param>
    /// <param name="transfer">A connected provider.</param>
    /// <param name="prefix">Names the files and folders, so providers sharing a server do not collide.</param>
    /// <param name="extension">The extension of the files; the HTTPS script only writes .zip and .json files.</param>
    public static async Task ExerciseAsync(IntegrationContext context, ITransferProvider transfer, string prefix,
        string extension = ".txt")
    {
        var directory = $"{prefix}-dir";
        (await transfer.DirectoryExistsAsync(directory)).ShouldBeFalse();
        await transfer.CreateDirectoryAsync($"{directory}/nested");
        (await transfer.DirectoryExistsAsync(directory)).ShouldBeTrue();
        (await transfer.DirectoryExistsAsync($"{directory}/nested")).ShouldBeTrue();

        var local = context.WriteFile($"{prefix}{extension}", "hello " + prefix);
        var progress = new List<TransferProgress>();
        await transfer.UploadFileAsync(local, $"{directory}/nested/{prefix}{extension}",
            new SyncProgress<TransferProgress>(progress));
        (await transfer.FileExistsAsync($"{directory}/nested/{prefix}{extension}")).ShouldBeTrue();
        (await transfer.FileExistsAsync($"{directory}/nested/missing{extension}")).ShouldBeFalse();
        progress.ShouldNotBeEmpty();

        var listing = await transfer.ListAsync(directory, recursive: false);
        listing.Single().Name.ShouldBe("nested");
        listing.Single().ItemType.ShouldBe(ServerItemType.Directory);
        var deep = await transfer.ListAsync(directory, recursive: true);
        deep.ShouldContain(i =>
            i.Name == $"{prefix}{extension}" && i.ItemType == ServerItemType.File && i.Size == ("hello " + prefix).Length);

        var downloaded = Path.Combine(context.Root, $"{prefix}-download{extension}");
        await transfer.DownloadFileAsync($"{directory}/nested/{prefix}{extension}", downloaded,
            new SyncProgress<TransferProgress>(progress));
        File.ReadAllText(downloaded).ShouldBe("hello " + prefix);

        await transfer.RenameAsync($"{directory}/nested/{prefix}{extension}", $"{directory}/nested/renamed{extension}");
        (await transfer.FileExistsAsync($"{directory}/nested/renamed{extension}")).ShouldBeTrue();
        await transfer.DeleteFileAsync($"{directory}/nested/renamed{extension}");
        await transfer.DeleteFileAsync($"{directory}/nested/renamed{extension}");
        (await transfer.FileExistsAsync($"{directory}/nested/renamed{extension}")).ShouldBeFalse();

        await transfer.UploadFileAsync(local, $"{directory}/nested/again{extension}");
        await transfer.DeleteDirectoryAsync(directory);
        await transfer.DeleteDirectoryAsync(directory);
        (await transfer.DirectoryExistsAsync(directory)).ShouldBeFalse();
    }
}
