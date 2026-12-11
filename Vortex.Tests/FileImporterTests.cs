using System.Security.Cryptography;
using Vortex.Core.Import;
using Vortex.Core.Library;
using Xunit;

namespace Vortex.Tests;

public class FileImporterTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-imp-" + Guid.NewGuid().ToString("N"));
    private readonly LibraryPaths _lib;
    private readonly string _srcDir;

    public FileImporterTests()
    {
        _srcDir = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(_srcDir);
        _lib = new LibraryPaths(Path.Combine(_tmp, "Vortex"));
        _lib.EnsureCreated();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { /* не мешаем тесту */ }
    }

    private string MakeFile(string name, byte[] content)
    {
        var path = Path.Combine(_srcDir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] RandomBytes(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void Corrupt(string path, long offset)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(offset, SeekOrigin.Begin);
        var b = fs.ReadByte();
        fs.Seek(offset, SeekOrigin.Begin);
        fs.WriteByte((byte)(b ^ 0xFF));
    }

    private sealed class SyncProgress : IProgress<long>
    {
        private readonly Action<long> _action;
        public SyncProgress(Action<long> action) => _action = action;
        public void Report(long value) => _action(value);
    }

    [Fact]
    public async Task Hash_MatchesKnownValue()
    {
        var path = MakeFile("abc.txt", "abc"u8.ToArray());
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            await FileHasher.ComputeSha256Async(path));
    }

    [Fact]
    public async Task Copy_SmallFile_CopiesAndReturnsHashAndRelativePath()
    {
        var content = RandomBytes(3_500_000);
        var src = MakeFile("report.txt", content);

        var result = await new FileImporter().CopyVerifiedAsync(src, _lib);

        Assert.Equal("report.txt", result.RelativePath);
        Assert.Equal(Path.Combine(_lib.LibraryDir, "report.txt"), result.FullPath);
        Assert.Equal(content.Length, result.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), result.Sha256);
        Assert.Equal(content, File.ReadAllBytes(result.FullPath));
        Assert.True(File.Exists(src)); // оригинал на месте
    }

    [Fact]
    public async Task Copy_EmptyFile_Works()
    {
        var src = MakeFile("empty.txt", Array.Empty<byte>());
        var result = await new FileImporter().CopyVerifiedAsync(src, _lib);
        Assert.Equal(0, result.SizeBytes);
        Assert.True(File.Exists(result.FullPath));
    }

    [Fact]
    public async Task Copy_NameCollision_AddsSuffix()
    {
        var src = MakeFile("report.txt", RandomBytes(100));
        var importer = new FileImporter();

        var first = await importer.CopyVerifiedAsync(src, _lib);
        var second = await importer.CopyVerifiedAsync(src, _lib);

        Assert.Equal("report.txt", first.RelativePath);
        Assert.Equal("report (2).txt", second.RelativePath);
    }

    [Fact]
    public async Task Copy_CorruptedCopy_IsDetected_AndNothingIsLeftBehind()
    {
        var src = MakeFile("data.bin", RandomBytes(5_000_000));
        var importer = new FileImporter { AfterWriteHook = p => Corrupt(p, 3_000_000) };

        var ex = await Assert.ThrowsAsync<CopyVerificationException>(
            () => importer.CopyVerifiedAsync(src, _lib));

        Assert.NotEqual(ex.SourceHash, ex.CopyHash);
        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));                       // в библиотеку ничего не попало
        Assert.Empty(Directory.GetFiles(Path.Combine(_lib.ServiceDir, "tmp")));  // временный файл удалён
        Assert.True(File.Exists(src));                                           // оригинал цел
    }

    [Fact]
    public async Task Copy_Cancelled_LeavesNoTraces()
    {
        var src = MakeFile("big.bin", RandomBytes(6_000_000));
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(_ => cts.Cancel()); // отмена после первого куска

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new FileImporter().CopyVerifiedAsync(src, _lib, progress, cts.Token));

        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.Combine(_lib.ServiceDir, "tmp")));
    }

    [Fact]
    public async Task Copy_FileAlreadyInsideLibrary_IsRejected()
    {
        var inside = Path.Combine(_lib.LibraryDir, "x.txt");
        File.WriteAllText(inside, "x");

        await Assert.ThrowsAsync<ArgumentException>(
            () => new FileImporter().CopyVerifiedAsync(inside, _lib));
    }

    [Fact]
    public async Task Copy_MissingSource_Throws()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => new FileImporter().CopyVerifiedAsync(Path.Combine(_srcDir, "нет.txt"), _lib));
    }

    /// <summary>
    /// Критерий «Готово» из спецификации: файл больше 2 ГБ копируется, хеш верный,
    /// а порча в области за границей 2 ГБ обнаруживается.
    /// Нужно около 5 ГБ свободного места во временной папке, занимает до минуты.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Copy_2GbFile_Succeeds_And_Corruption_Beyond_2Gb_IsDetected()
    {
        const long size = 2L * 1024 * 1024 * 1024 + 12_345;
        var src = Path.Combine(_srcDir, "huge.bin");
        var expectedHash = WriteBigFile(src, size);

        var ok = await new FileImporter().CopyVerifiedAsync(src, _lib);
        Assert.Equal(size, ok.SizeBytes);
        Assert.Equal(expectedHash, ok.Sha256);
        Assert.Equal(size, new FileInfo(ok.FullPath).Length);

        File.Delete(ok.FullPath); // освобождаем место перед второй копией

        var corrupting = new FileImporter { AfterWriteHook = p => Corrupt(p, size - 1000) };
        await Assert.ThrowsAsync<CopyVerificationException>(
            () => corrupting.CopyVerifiedAsync(src, _lib));

        Assert.Empty(Directory.GetFiles(_lib.LibraryDir, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.Combine(_lib.ServiceDir, "tmp")));
    }

    /// <summary>Пишет файл заданного размера и возвращает его SHA-256, посчитанный независимо от кода Vortex.</summary>
    private static string WriteBigFile(string path, long size)
    {
        var block = new byte[1024 * 1024];
        new Random(42).NextBytes(block);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024);

        var left = size;
        while (left > 0)
        {
            var n = (int)Math.Min(block.Length, left);
            BitConverter.TryWriteBytes(block.AsSpan(0, 8), left); // чтобы блоки не были одинаковыми
            fs.Write(block, 0, n);
            sha.AppendData(block, 0, n);
            left -= n;
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}