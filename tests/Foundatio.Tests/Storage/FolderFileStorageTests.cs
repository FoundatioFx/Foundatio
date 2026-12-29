using System;
using System.IO;
using System.Runtime.Versioning;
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

    [Fact]
    public async Task DeleteFilesAsync_WithSaveStagingFile_SkipsStagingFile()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string stagingPath = Path.Combine(directory.FullName, $".foundatio-{Guid.NewGuid():N}.tmp");
            string userPath = Path.Combine(directory.FullName, ".foundatio-user.tmp");
            await File.WriteAllTextAsync(stagingPath, "partial", TestCancellationToken);
            await File.WriteAllTextAsync(userPath, "user", TestCancellationToken);

            // Act
            int deleted = await storage.DeleteFilesAsync("*.tmp", TestCancellationToken);

            // Assert
            Assert.Equal(1, deleted);
            Assert.True(File.Exists(stagingPath));
            Assert.False(File.Exists(userPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GetPagedFileListAsync_WithSaveStagingFile_SkipsStagingFile()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, $".foundatio-{Guid.NewGuid():N}.tmp"), "partial", TestCancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, ".foundatio-user.tmp"), "user", TestCancellationToken);

            // Act
            var files = await storage.GetFileListAsync(cancellationToken: TestCancellationToken);

            // Assert
            var file = Assert.Single(files);
            Assert.Equal(".foundatio-user.tmp", file.Path);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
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
            using var storage = CreateStorage(directory);
            string destination = Path.Combine(directory.FullName, "record.json");
            if (alreadyExists)
                await File.WriteAllTextAsync(destination, "old complete contents", TestCancellationToken);

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            using var source = new InterruptedCopyStream(cancel ? cancellation : null);

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, cancellation.Token);

            // Assert
            Assert.False(saved);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFileAsync_WhenDestinationChangesDuringCopy_SavesStreamContent(bool alreadyExists)
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string destination = Path.Combine(directory.FullName, "record.json");
            if (alreadyExists)
                await File.WriteAllTextAsync(destination, "old", TestCancellationToken);

            using var source = new PausedCopyStream();

            // Act
            var save = storage.SaveFileAsync("record.json", source, TestCancellationToken);
            await source.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
            if (alreadyExists)
                File.Delete(destination);
            else
                await File.WriteAllTextAsync(destination, "other writer", TestCancellationToken);

            source.Finish.SetResult();
            bool saved = await save;

            // Assert
            Assert.True(saved);
            Assert.Equal("complete", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WhileCopyInProgress_KeepsExistingContentAndHidesStagingFile()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            using var source = new PausedCopyStream();

            // Act
            var save = storage.SaveFileAsync("record.json", source, TestCancellationToken);
            await source.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
            string contentDuringCopy = await File.ReadAllTextAsync(destination, TestCancellationToken);
            var filesDuringCopy = await storage.GetFileListAsync(cancellationToken: TestCancellationToken);
            source.Finish.SetResult();
            bool saved = await save;

            // Assert
            Assert.Equal("old", contentDuringCopy);
            var file = Assert.Single(filesDuringCopy);
            Assert.Equal("record.json", file.Path);
            Assert.True(saved);
            Assert.Equal("complete", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WithDanglingSymbolicLink_CreatesLinkTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links on Windows requires elevation or developer mode");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string target = Path.Combine(directory.FullName, "target", "record.json");
            string link = Path.Combine(directory.FullName, "link.json");
            string relativeTarget = Path.Combine("target", "record.json");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.CreateSymbolicLink(link, relativeTarget);
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("link.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.Equal(relativeTarget, new FileInfo(link).LinkTarget);
            Assert.Null(new FileInfo(target).LinkTarget);
            Assert.Equal("new", await File.ReadAllTextAsync(target, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)]
    [UnsupportedOSPlatform("windows")]
    public async Task SaveFileAsync_WithExistingFile_PreservesUnixFileMode(UnixFileMode mode)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes are not supported on Windows");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            File.SetUnixFileMode(destination, mode);
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.Equal("new", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Equal(mode, File.GetUnixFileMode(destination));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WithOpenReaderOnExistingFile_ReaderSeesOriginalContent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows does not replace a file that is open without delete sharing");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string destination = Path.Combine(directory.FullName, "record.json");
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            using var reader = new StreamReader(File.OpenRead(destination));
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.Equal("old", await reader.ReadToEndAsync(TestCancellationToken));
            Assert.Equal("new", await File.ReadAllTextAsync(destination, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WithReadOnlyFile_ReturnsFalseAndPreservesContent()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "A privileged Unix process can write to read-only files");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        string destination = Path.Combine(directory.FullName, "record.json");
        try
        {
            using var storage = CreateStorage(directory);
            await File.WriteAllTextAsync(destination, "old", TestCancellationToken);
            File.SetAttributes(destination, FileAttributes.ReadOnly);
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("record.json", source, TestCancellationToken);

            // Assert
            Assert.False(saved);
            Assert.Equal("old", await File.ReadAllTextAsync(destination, TestCancellationToken));
            Assert.Empty(Directory.EnumerateFiles(directory.FullName, "*.tmp"));
        }
        finally
        {
            File.SetAttributes(destination, FileAttributes.Normal);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WithSymbolicLink_WritesToLinkTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links on Windows requires elevation or developer mode");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var storage = CreateStorage(directory);
            string target = Path.Combine(directory.FullName, "target", "record.json");
            string link = Path.Combine(directory.FullName, "link.json");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, "old", TestCancellationToken);
            File.CreateSymbolicLink(link, Path.Combine("target", "record.json"));
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("link.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.Equal("new", await File.ReadAllTextAsync(target, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFileAsync_WithSymbolicLinkInsideLinkedFolder_WritesToLinkTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links on Windows requires elevation or developer mode");

        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string target = Path.Combine(directory.FullName, "volume", "shared", "record.json");
            string unrelated = Path.Combine(directory.FullName, "app", "shared", "record.json");
            string volumeFolder = Path.Combine(directory.FullName, "volume", "storage");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
            Directory.CreateDirectory(volumeFolder);
            await File.WriteAllTextAsync(target, "old", TestCancellationToken);
            await File.WriteAllTextAsync(unrelated, "unrelated", TestCancellationToken);
            File.CreateSymbolicLink(Path.Combine(volumeFolder, "link.json"), Path.Combine("..", "shared", "record.json"));
            var linkedFolder = Directory.CreateSymbolicLink(Path.Combine(directory.FullName, "app", "storage"), volumeFolder);
            using var storage = CreateStorage((DirectoryInfo)linkedFolder);
            using var source = new MemoryStream("new"u8.ToArray());

            // Act
            bool saved = await storage.SaveFileAsync("link.json", source, TestCancellationToken);

            // Assert
            Assert.True(saved);
            Assert.Equal("new", await File.ReadAllTextAsync(target, TestCancellationToken));
            Assert.Equal("unrelated", await File.ReadAllTextAsync(unrelated, TestCancellationToken));
        }
        finally
        {
            directory.Delete(recursive: true);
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

    private FolderFileStorage CreateStorage(DirectoryInfo directory)
    {
        return new FolderFileStorage(o => o.Folder(directory.FullName).LoggerFactory(Log));
    }

    private sealed class InterruptedCopyStream(CancellationTokenSource? cancellation) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("prefix"u8.ToArray(), cancellationToken);
            if (cancellation is null)
                throw new IOException("Injected copy failure");

            await cancellation.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class PausedCopyStream : MemoryStream
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("comp"u8.ToArray(), cancellationToken);
            Paused.SetResult();
            await Finish.Task.WaitAsync(cancellationToken);
            await destination.WriteAsync("lete"u8.ToArray(), cancellationToken);
        }
    }
}
