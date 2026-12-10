using System.Security.Cryptography;

namespace Vortex.Core.Import;

public static class FileHasher
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>SHA-256 файла потоково (файл любого размера не загружается в память целиком). Результат: hex в нижнем регистре.</summary>
    public static async Task<string> ComputeSha256Async(
        string path, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            total += read;
            progress?.Report(total);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}