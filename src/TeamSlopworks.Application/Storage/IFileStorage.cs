namespace TeamSlopworks.Application.Storage;

public interface IFileStorage
{
    Task<string> SaveAsync(Guid jobId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
    ValueTask<Stream> OpenReadAsync(string filePath, CancellationToken cancellationToken);
    Task DeleteIfExistsAsync(string filePath, CancellationToken cancellationToken);
}
