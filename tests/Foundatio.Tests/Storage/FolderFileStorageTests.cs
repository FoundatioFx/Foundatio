using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SaveFileAsync_WhenCopyDoesNotFinish_PreservesDestination(bool alreadyExists, bool cancel)
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string destination = Path.Combine(directory.FullName, "record.json");
            if (alreadyExists)
                await File.WriteAllTextAsync(destination, "old complete contents", TestCancellationToken);

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            using var source = new InterruptedCopyStream(cancel ? cancellation : null);

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, cancellation.Token);

            // Assert
            Assert.False(saved);
            Assert.Equal(cancellation.Token, source.CopyToken);
            if (alreadyExists)
                Assert.Equal("old complete contents", await File.ReadAllTextAsync(destination, TestCancellationToken));
            else
                Assert.False(File.Exists(destination));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_ReplacesFileWithOnlyRemainingStreamBytes()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old complete contents", TestCancellationToken);
            using var source = new MemoryStream(Encoding.UTF8.GetBytes("skipnew"));
            source.Position = 4;

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.Equal("new", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_DoesNotListStagingFilesDuringCopy()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".foundatio-user.tmp"), "user", TestCancellationToken);
            const UnixFileMode restricted = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(destination, restricted);
            using var source = new PausedCopyStream();
            var listed = new List<string>();

            // Act
            var save = storage.SaveFileAsync("record.json", source, TestCancellationToken);
            try
            {
                await source.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
                Assert.Equal("old", await File.ReadAllTextAsync(destination, TestCancellationToken));
                var stage = Assert.Single(Directory.EnumerateFiles(directory.FullName, ".foundatio-*.tmp").Where(path => Path.GetFileName(path).Length == 47));
                if (OperatingSystem.IsWindows())
                {
                    Assert.ThrowsAny<IOException>(() => File.OpenRead(stage).Dispose());
                }
                else
                {
                    Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(stage) & ~restricted);
                }

                var page = await storage.GetPagedFileListAsync(pageSize: 1, cancellationToken: TestCancellationToken);
                listed.AddRange(page.Files.Select(file => file.Path));
                while (await page.NextPageAsync())
                    listed.AddRange(page.Files.Select(file => file.Path));

                Assert.Equal(1, await storage.DeleteFilesAsync(".foundatio-*.tmp", TestCancellationToken));
                Assert.True(File.Exists(stage));
            }
            finally
            {
                source.Finish.TrySetResult();
                Assert.True(await save);
            }

            // Assert
            Assert.Equal(new[] { ".foundatio-user.tmp", "record.json" }, listed.OrderBy(path => path, StringComparer.Ordinal));
            Assert.Equal("complete", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, ".foundatio-*.tmp").Where(path => Path.GetFileName(path).Length == 47));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(restricted, File.GetUnixFileMode(destination));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WhenCopyReturnsAfterCancellation_DoesNotReplaceDestination()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = new FolderFileStorage(o => o.Folder(directory.FullName));
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            using var source = new CancellingCopyStream(cancellation);

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, cancellation.Token);

            // Assert
            Assert.True(cancellation.IsCancellationRequested);
            Assert.False(saved);
            Assert.Equal("old", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class PausedCopyStream : MemoryStream
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("comp"u8.ToArray(), cancellationToken);
            Paused.TrySetResult();
            await Finish.Task.WaitAsync(cancellationToken);
            await destination.WriteAsync("lete"u8.ToArray(), cancellationToken);
        }
    }

    private sealed class CancellingCopyStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("complete"u8.ToArray(), cancellationToken);
            cancellation.Cancel();
        }
    }

    private sealed class InterruptedCopyStream(CancellationTokenSource? cancellation) : MemoryStream
    {
        public CancellationToken CopyToken { get; private set; }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            CopyToken = cancellationToken;
            await destination.WriteAsync("prefix"u8.ToArray(), cancellationToken);
            if (cancellation is not null)
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            throw new IOException("Injected copy failure");
        }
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
