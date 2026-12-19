using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.AsyncEx;
using Foundatio.Extensions;
using Foundatio.Resilience;
using Foundatio.Serializer;
using Foundatio.Utility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundatio.Storage;

public class FolderFileStorage : IFileStorage, IHaveLogger, IHaveLoggerFactory, IHaveTimeProvider, IHaveResiliencePolicyProvider
{
    private readonly AsyncLock _lock = new();
    private readonly ISerializer _serializer;
    protected readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _timeProvider;
    private readonly IResiliencePolicyProvider _resiliencePolicyProvider;

    public FolderFileStorage(FolderFileStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Folder);

        _serializer = options.Serializer ?? DefaultSerializer.Instance;
        _loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger(GetType());
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _resiliencePolicyProvider = options.ResiliencePolicyProvider;

        string folder = PathHelper.ExpandPath(options.Folder);
        if (!Path.IsPathRooted(folder))
            folder = Path.GetFullPath(folder);

        char lastCharacter = folder[folder.Length - 1];
        if (!lastCharacter.Equals(Path.DirectorySeparatorChar) && !lastCharacter.Equals(Path.AltDirectorySeparatorChar))
            folder += Path.DirectorySeparatorChar;

        Folder = folder;

        _logger.LogInformation("Creating {Directory} directory", folder);
        Directory.CreateDirectory(folder);
    }

    public FolderFileStorage(Builder<FolderFileStorageOptionsBuilder, FolderFileStorageOptions> config)
        : this(config(new FolderFileStorageOptionsBuilder()).Build()) { }

    public string Folder { get; set; }
    ISerializer IHaveSerializer.Serializer => _serializer;
    ILogger IHaveLogger.Logger => _logger;
    ILoggerFactory IHaveLoggerFactory.LoggerFactory => _loggerFactory;
    TimeProvider IHaveTimeProvider.TimeProvider => _timeProvider;
    IResiliencePolicyProvider IHaveResiliencePolicyProvider.ResiliencePolicyProvider => _resiliencePolicyProvider;

    public Task<Stream?> GetFileStreamAsync(string path, StreamMode streamMode, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        string normalizedPath = path.NormalizePath();
        string fullPath = Path.Combine(Folder, normalizedPath);

        if (streamMode == StreamMode.Read)
        {
            if (!File.Exists(fullPath))
                return Task.FromResult<Stream?>(null);

            return Task.FromResult<Stream?>(File.OpenRead(fullPath));
        }

        EnsureDirectory(fullPath);
        return Task.FromResult<Stream?>(new FileStream(fullPath, FileMode.Create, FileAccess.Write));
    }

    public Task<FileSpec?> GetFileInfoAsync(string path)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        string normalizedPath = path.NormalizePath();
        _logger.LogTrace("Getting file stream for {Path}", normalizedPath);

        var info = new FileInfo(Path.Combine(Folder, normalizedPath));
        if (!info.Exists)
        {
            _logger.LogError("Unable to get file info for {Path}: File Not Found", normalizedPath);
            return Task.FromResult<FileSpec?>(null);
        }

        return Task.FromResult<FileSpec?>(new FileSpec
        {
            Path = normalizedPath.Replace(Folder, String.Empty),
            Created = info.CreationTimeUtc,
            Modified = info.LastWriteTimeUtc,
            Size = info.Length,
            Data = { { "IsReadOnly", info.IsReadOnly } }
        });
    }

    public Task<bool> ExistsAsync(string path)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        string normalizedPath = path.NormalizePath();
        _logger.LogTrace("Checking if {Path} exists", normalizedPath);
        return Task.FromResult(File.Exists(Path.Combine(Folder, normalizedPath)));
    }

    public async Task<bool> SaveFileAsync(string path, Stream stream, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));
        ArgumentNullException.ThrowIfNull(stream);

        string? temporaryPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath = Path.Combine(Folder, path.NormalizePath());
            EnsureDirectory(fullPath);

            bool destinationExists = File.Exists(fullPath);
            string candidate = Path.Combine(Path.GetDirectoryName(fullPath)!, $".foundatio-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (destinationExists)
            {
                options.Access = FileAccess.ReadWrite;
                options.Share = FileShare.None;
                options.Options = FileOptions.DeleteOnClose;
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fileStream = new FileStream(candidate, options))
            {
                temporaryPath = candidate;
                await stream.CopyToAsync(fileStream, cancellationToken).AnyContext();

                if (destinationExists)
                {
                    // Keep the original file and its permissions. Only source-side failures are
                    // isolated for overwrites; the final in-place write is not atomic.
                    await fileStream.FlushAsync(cancellationToken).AnyContext();
                    fileStream.Position = 0;
                    cancellationToken.ThrowIfCancellationRequested();
                    using var destination = new FileStream(fullPath, FileMode.Truncate, FileAccess.Write);
                    await fileStream.CopyToAsync(destination).AnyContext();
                }
            }

            if (!destinationExists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Never replace a file that appeared while staging a new file.
                File.Move(temporaryPath, fullPath);
            }

            temporaryPath = null;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving {Path}: {Message}", path, ex.Message);
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort: cleanup must not change the save result.
                }
            }
        }
    }

    private void EnsureDirectory(string normalizedPath)
    {
        string? directory = Path.GetDirectoryName(normalizedPath);
        if (directory is null)
            return;

        _logger.LogTrace("Ensuring director: {Directory}", directory);
        Directory.CreateDirectory(directory);
    }

    public async Task<bool> RenameFileAsync(string path, string newPath, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));
        if (String.IsNullOrEmpty(newPath))
            throw new ArgumentNullException(nameof(newPath));

        string normalizedPath = path.NormalizePath();
        string normalizedNewPath = newPath.NormalizePath();
        _logger.LogInformation("Renaming {Path} to {NewPath}", normalizedPath, normalizedNewPath);

        try
        {
            using (await _lock.LockAsync(cancellationToken).AnyContext())
            {
                string? directory = Path.GetDirectoryName(normalizedNewPath);
                if (directory != null)
                {
                    _logger.LogInformation("Creating {Directory} directory", directory);
                    Directory.CreateDirectory(Path.Combine(Folder, directory));
                }

                string oldFullPath = Path.Combine(Folder, normalizedPath);
                string newFullPath = Path.Combine(Folder, normalizedNewPath);
                try
                {
                    File.Move(oldFullPath, newFullPath);
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Error renaming {Path} to {NewPath}: Deleting {NewFullPath}", normalizedPath, normalizedNewPath, newFullPath);
                    File.Delete(newFullPath);

                    _logger.LogTrace("Renaming {Path} to {NewPath}", normalizedPath, normalizedNewPath);
                    File.Move(oldFullPath, newFullPath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error renaming {Path} to {NewPath}", normalizedPath, normalizedNewPath);
            return false;
        }

        return true;
    }

    public async Task<bool> CopyFileAsync(string path, string targetPath, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));
        if (String.IsNullOrEmpty(targetPath))
            throw new ArgumentNullException(nameof(targetPath));

        string normalizedPath = path.NormalizePath();
        string normalizedTargetPath = targetPath.NormalizePath();
        _logger.LogInformation("Copying {Path} to {TargetPath}", normalizedPath, normalizedTargetPath);

        try
        {
            using (await _lock.LockAsync(cancellationToken).AnyContext())
            {
                string? directory = Path.GetDirectoryName(normalizedTargetPath);
                if (directory != null)
                {
                    _logger.LogInformation("Creating {Directory} directory", directory);
                    Directory.CreateDirectory(Path.Combine(Folder, directory));
                }

                File.Copy(Path.Combine(Folder, normalizedPath), Path.Combine(Folder, normalizedTargetPath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error copying {Path} to {TargetPath}: {Message}", normalizedPath, normalizedTargetPath, ex.Message);
            return false;
        }

        return true;
    }

    public Task<bool> DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        string normalizedPath = path.NormalizePath();
        _logger.LogTrace("Deleting {Path}", normalizedPath);

        try
        {
            File.Delete(Path.Combine(Folder, normalizedPath));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogError(ex, "Unable to delete {Path}: {Message}", normalizedPath, ex.Message);
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public Task<int> DeleteFilesAsync(string? searchPattern = null, CancellationToken cancellation = default)
    {
        int count = 0;

        if (String.IsNullOrEmpty(searchPattern) || searchPattern == "*")
        {
            if (Directory.Exists(Folder))
            {
                _logger.LogInformation("Deleting {Directory} directory", Folder);
                count += Directory.EnumerateFiles(Folder, "*.*", SearchOption.AllDirectories).Count();
                Directory.Delete(Folder, true);
                _logger.LogTrace("Finished deleting {Directory} directory with {FileCount} files", Folder, count);
            }

            return Task.FromResult(count);
        }

        searchPattern = searchPattern.NormalizePath();
        string path = Path.Combine(Folder, searchPattern);
        if (path[path.Length - 1] == Path.DirectorySeparatorChar || path.EndsWith($"{Path.DirectorySeparatorChar}*"))
        {
            string? directory = Path.GetDirectoryName(path);
            if (Directory.Exists(directory))
            {
                _logger.LogInformation("Deleting {Directory} directory", directory);
                count += Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories).Count();
                Directory.Delete(directory, true);
                _logger.LogTrace("Finished deleting {Directory} directory with {FileCount} files", directory, count);
                return Task.FromResult(count);
            }

            return Task.FromResult(0);
        }

        if (Directory.Exists(path))
        {
            _logger.LogInformation("Deleting {Directory} directory", path);
            count += Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories).Count();
            Directory.Delete(path, true);
            _logger.LogTrace("Finished deleting {Directory} directory with {FileCount} files", path, count);
            return Task.FromResult(count);
        }

        _logger.LogInformation("Deleting files matching {SearchPattern}", searchPattern);
        foreach (string file in Directory.EnumerateFiles(Folder, searchPattern, SearchOption.AllDirectories))
        {
            if (IsSaveStagingPath(file))
                continue;

            _logger.LogTrace("Deleting {Path}", file);
            File.Delete(file);
            count++;
        }

        _logger.LogTrace("Finished deleting {FileCount} files matching {SearchPattern}", count, searchPattern);
        return Task.FromResult(count);
    }

    public async Task<PagedFileListResult> GetPagedFileListAsync(int pageSize = 100, string? searchPattern = null, CancellationToken cancellationToken = default)
    {
        if (pageSize <= 0)
            return PagedFileListResult.Empty;

        if (String.IsNullOrEmpty(searchPattern))
            searchPattern = "*";

        searchPattern = searchPattern.NormalizePath();

        if (!Directory.Exists(Path.GetDirectoryName(Path.Combine(Folder, searchPattern))))
        {
            _logger.LogTrace("Returning empty file list matching {SearchPattern}: Directory Not Found", searchPattern);
            return PagedFileListResult.Empty;
        }

        var result = new PagedFileListResult(s => Task.FromResult(GetFiles(searchPattern, 1, pageSize)));
        await result.NextPageAsync().AnyContext();
        return result;
    }

    private NextPageResult GetFiles(string searchPattern, int page, int pageSize)
    {
        var list = new List<FileSpec>();
        int pagingLimit = pageSize;
        int skip = (page - 1) * pagingLimit;
        if (pagingLimit < Int32.MaxValue)
            pagingLimit++;

        _logger.LogTrace(s => s.Property("Limit", pagingLimit).Property("Skip", skip), "Getting file list matching {SearchPattern}...", searchPattern);
        var files = Directory.EnumerateFiles(Folder, searchPattern, SearchOption.AllDirectories);
        foreach (string path in files.Where(static path => !IsSaveStagingPath(path)).Skip(skip).Take(pagingLimit))
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                continue;

            list.Add(new FileSpec
            {
                Path = info.FullName.Replace(Folder, String.Empty),
                Created = info.CreationTimeUtc,
                Modified = info.LastWriteTimeUtc,
                Size = info.Length,
                Data = { { "IsReadOnly", info.IsReadOnly } }
            });
        }

        bool hasMore = false;
        if (list.Count == pagingLimit)
        {
            hasMore = true;
            list.RemoveAt(pagingLimit - 1);
        }

        return new NextPageResult
        {
            Success = true,
            HasMore = hasMore,
            Files = list,
            NextPageFunc = hasMore ? _ => Task.FromResult(GetFiles(searchPattern, page + 1, pageSize)) : null
        };
    }

    private static bool IsSaveStagingPath(string path)
    {
        const string prefix = ".foundatio-";
        const string suffix = ".tmp";
        var name = Path.GetFileName(path.AsSpan());
        return name.Length == prefix.Length + 32 + suffix.Length
            && name.StartsWith(prefix, StringComparison.Ordinal)
            && name.EndsWith(suffix, StringComparison.Ordinal)
            && Guid.TryParseExact(name.Slice(prefix.Length, 32), "N", out _);
    }

    public void Dispose()
    {
    }
}
