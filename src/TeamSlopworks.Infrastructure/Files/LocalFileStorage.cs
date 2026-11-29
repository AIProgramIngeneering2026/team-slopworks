using Microsoft.Extensions.Options;
using TeamSlopworks.Application.Storage;

namespace TeamSlopworks.Infrastructure.Files;

public sealed class LocalFileStorage(IOptions<StorageOptions> options) : IFileStorage
{
    private readonly StorageOptions _options = options?.Value ?? throw new ArgumentNullException(nameof(options));

    public async Task<string> SaveAsync(Guid jobId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var relativePath = $"{jobId:D}.pdf";
        var fullPath = ResolveSafePath(relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(directory!, $".{jobId:D}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            throw;
        }

        return relativePath;
    }

    public ValueTask<Stream> OpenReadAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = ResolveSafePath(filePath);
        Stream stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        return ValueTask.FromResult(stream);
    }

    public Task DeleteIfExistsAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.CompletedTask;
        }

        var fullPath = ResolveSafePath(filePath);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }

        return Task.CompletedTask;
    }

    private string ResolveSafePath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (Path.IsPathRooted(filePath))
        {
            throw new InvalidOperationException("File path must be relative to the storage directory.");
        }

        var baseDirectory = string.IsNullOrWhiteSpace(_options.FilesDirectory)
            ? "data/files"
            : _options.FilesDirectory;
        var baseFullPath = Path.GetFullPath(baseDirectory);
        if (!baseFullPath.EndsWith(Path.DirectorySeparatorChar))
        {
            baseFullPath += Path.DirectorySeparatorChar;
        }

        var fullPath = Path.GetFullPath(Path.Combine(baseFullPath, filePath));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(baseFullPath, comparison))
        {
            throw new InvalidOperationException("Resolved file path escapes the configured storage directory.");
        }

        return fullPath;
    }
}
