using System.Collections.Concurrent;

namespace TeamSlopworks.Application.Storage;

public sealed class InMemoryFileStorage : IFileStorage
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public Task<string> SaveAsync(Guid jobId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var filePath = $"{jobId:D}.pdf";
        _files[filePath] = content.ToArray();
        return Task.FromResult(filePath);
    }

    public ValueTask<Stream> OpenReadAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!_files.TryGetValue(filePath, out var bytes))
        {
            throw new FileNotFoundException($"File '{filePath}' was not found in memory storage.", filePath);
        }

        Stream stream = new MemoryStream(bytes, writable: false);
        return ValueTask.FromResult(stream);
    }

    public Task DeleteIfExistsAsync(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _files.TryRemove(filePath, out _);
        }

        return Task.CompletedTask;
    }
}
