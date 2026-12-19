using System.IO;
using System.Threading.Tasks;
using Foundatio.Storage;
using Xunit;

namespace Foundatio.Tests.Storage;

public class FolderFileStorageTests : FileStorageTestsBase
{
    public FolderFileStorageTests(ITestOutputHelper output) : base(output) { }

    protected override IFileStorage GetStorage()
    {
        return new FolderFileStorage(o => o.Folder("|DataDirectory|\\temp"));
    }

    [Fact]
    public override Task CanGetEmptyFileListOnMissingDirectoryAsync()
    {
        return base.CanGetEmptyFileListOnMissingDirectoryAsync();
    }

    [Fact]
    public override Task CanGetFileListForSingleFolderAsync()
    {
        return base.CanGetFileListForSingleFolderAsync();
    }

    [Fact]
    public override Task CanGetPagedFileListForSingleFolderAsync()
    {
        return base.CanGetPagedFileListForSingleFolderAsync();
    }

    [Fact]
    public override Task CanGetFileListForSingleFileAsync()
    {
        return base.CanGetFileListForSingleFileAsync();
    }

    [Fact]
    public override Task CanGetFileInfoAsync()
    {
        return base.CanGetFileInfoAsync();
    }

    [Fact]
    public override Task CanGetNonExistentFileInfoAsync()
    {
        return base.CanGetNonExistentFileInfoAsync();
    }

    [Fact]
    public override Task CanSaveFilesAsync()
    {
        return base.CanSaveFilesAsync();
    }

    [Fact]
    public override Task CanManageFilesAsync()
    {
        return base.CanManageFilesAsync();
    }

    [Fact]
    public override Task CanRenameFilesAsync()
    {
        return base.CanRenameFilesAsync();
    }

    [Theory]
    [InlineData("missing.json")]
    [InlineData("missing-folder/source.json")]
    public async Task RenameFileAsync_WhenSourceIsMissing_PreservesExistingDestination(string missingSource)
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string destination = Path.Combine(directory.FullName, "destination.json");
            await File.WriteAllTextAsync(destination, "known-good", TestCancellationToken);

            // Act
            bool renamed = await storage.RenameFileAsync(missingSource, "destination.json", TestCancellationToken);

            // Assert
            Assert.False(renamed);
            Assert.True(File.Exists(destination));
            Assert.Equal("known-good", await File.ReadAllTextAsync(destination, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RenameFileAsync_WhenDestinationExists_ReplacesDestination()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string source = Path.Combine(directory.FullName, "source.json");
            string destination = Path.Combine(directory.FullName, "destination.json");
            await File.WriteAllTextAsync(source, "new-complete", TestCancellationToken);
            await File.WriteAllTextAsync(destination, "known-good", TestCancellationToken);

            // Act
            bool renamed = await storage.RenameFileAsync("source.json", "destination.json", TestCancellationToken);

            // Assert
            Assert.True(renamed);
            Assert.False(File.Exists(source));
            Assert.Equal("new-complete", await File.ReadAllTextAsync(destination, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public override Task CanConcurrentlyManageFilesAsync()
    {
        return base.CanConcurrentlyManageFilesAsync();
    }

    [Fact]
    public override void CanUseDataDirectory()
    {
        base.CanUseDataDirectory();
    }

    [Fact]
    public override Task CanDeleteEntireFolderAsync()
    {
        return base.CanDeleteEntireFolderAsync();
    }

    [Fact]
    public override Task CanDeleteEntireFolderWithWildcardAsync()
    {
        return base.CanDeleteEntireFolderWithWildcardAsync();
    }

    [Fact(Skip = "Directory.EnumerateFiles does not support nested folder wildcards")]
    public override Task CanDeleteFolderWithMultiFolderWildcardsAsync()
    {
        return base.CanDeleteFolderWithMultiFolderWildcardsAsync();
    }

    [Fact]
    public override Task CanDeleteSpecificFilesAsync()
    {
        return base.CanDeleteSpecificFilesAsync();
    }

    [Fact]
    public override Task CanDeleteNestedFolderAsync()
    {
        return base.CanDeleteNestedFolderAsync();
    }

    [Fact]
    public override Task CanDeleteSpecificFilesInNestedFolderAsync()
    {
        return base.CanDeleteSpecificFilesInNestedFolderAsync();
    }

    [Fact]
    public override Task CanRoundTripSeekableStreamAsync()
    {
        return base.CanRoundTripSeekableStreamAsync();
    }

    [Fact]
    public override Task WillRespectStreamOffsetAsync()
    {
        return base.WillRespectStreamOffsetAsync();
    }

    [Fact]
    public override Task WillWriteStreamContentAsync()
    {
        return base.WillWriteStreamContentAsync();
    }

    [Fact]
    public override Task CanSaveOverExistingStoredContent()
    {
        return base.CanSaveOverExistingStoredContent();
    }

    [Fact]
    public async Task WillNotReturnDirectoryInGetPagedFileListAsync()
    {
        var storage = GetStorage();
        if (storage is null)
            return;

        await ResetAsync(storage);

        using (storage)
        {
            var result = await storage.GetPagedFileListAsync(cancellationToken: TestCancellationToken);
            Assert.False(result.HasMore);
            Assert.Empty(result.Files);
            Assert.False(await result.NextPageAsync());
            Assert.False(result.HasMore);
            Assert.Empty(result.Files);

            const string directory = "EmptyDirectory/";
            string? folder = storage is FolderFileStorage folderStorage ? folderStorage.Folder : null;
            Assert.NotNull(folder);
            Directory.CreateDirectory(Path.Combine(folder, directory));

            result = await storage.GetPagedFileListAsync(cancellationToken: TestCancellationToken);
            Assert.False(result.HasMore);
            Assert.Empty(result.Files);
            Assert.False(await result.NextPageAsync());
            Assert.False(result.HasMore);
            Assert.Empty(result.Files);

            // Ensure the directory will not be returned via get file info
            var info = await storage.GetFileInfoAsync(directory);
            Assert.Null(info);

            // Ensure delete files can remove all files including fake folders
            await storage.DeleteFilesAsync("*", TestCancellationToken);

            // Assert folder was removed by Delete Files
            Assert.False(Directory.Exists(Path.Combine(folder, directory)));

            info = await storage.GetFileInfoAsync(directory);
            Assert.Null(info);
        }
    }
}
