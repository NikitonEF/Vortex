using System.Security.Cryptography;
using Vortex.Core.Library;

namespace Vortex.Core.Import;

public sealed record ImportedFile(string FullPath, string RelativePath, string Sha256, long SizeBytes);

public sealed record CopyInfo(string Sha256, long SizeBytes);

/// <summary>Копия не совпала с оригиналом по SHA-256 (битая запись, сбой диска).</summary>
public sealed class CopyVerificationException : IOException
{
    public CopyVerificationException(string sourcePath, string sourceHash, string copyHash)
        : base($"Копия файла «{Path.GetFileName(sourcePath)}» не совпала с оригиналом (SHA-256).")
    {
        SourceHash = sourceHash;
        CopyHash = copyHash;
    }

    public string SourceHash { get; }
    public string CopyHash { get; }
}

public sealed class FileImporter
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// Только для тестов: вызывается после записи копии и до проверки.
    /// Позволяет испортить копию и убедиться, что порча обнаруживается.
    /// </summary>
    public Action<string>? AfterWriteHook { get; init; }

    /// <summary>
    /// Копирует файл в Library, проверяет копию по SHA-256 и только потом кладёт её на место.
    /// Оригинал не изменяется и не удаляется. progress: сколько байт уже скопировано
    /// (проверка после копирования прогресс не сообщает).
    /// subfolder: необязательная подпапка внутри Library (например «Изображения\2026-12»).
    /// Создаётся только после успешной проверки копии.
    /// </summary>
    public async Task<ImportedFile> CopyVerifiedAsync(
        string sourcePath, LibraryPaths library,
        IProgress<long>? progress = null, CancellationToken ct = default,
        string? subfolder = null)
    {
        var source = Path.GetFullPath(sourcePath);
        var targetDir = ResolveTargetDir(library, subfolder);

        if (IsInside(source, library.Root))
            throw new ArgumentException("Файл уже находится внутри библиотеки Vortex.", nameof(sourcePath));

        Directory.CreateDirectory(library.LibraryDir);
        var tmpDir = Path.Combine(library.ServiceDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        var tmpPath = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + ".part");

        var info = await CopyToTempAsync(source, tmpPath, progress, ct); // при сбое сам удаляет tmpPath

        try
        {
            Directory.CreateDirectory(targetDir);
            var finalPath = UniquePath(targetDir, Path.GetFileName(source));
            File.Move(tmpPath, finalPath);

            return new ImportedFile(
                finalPath,
                Path.GetRelativePath(library.LibraryDir, finalPath),
                info.Sha256,
                info.SizeBytes);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    /// <summary>
    /// Копирует файл в указанное место с той же проверкой SHA-256 (для восстановления оригинала).
    /// Временный файл лежит рядом с целью (на том же диске). Если цель уже существует, бросает IOException.
    /// </summary>
    public async Task<CopyInfo> CopyVerifiedToAsync(
        string sourcePath, string destinationPath,
        IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var source = Path.GetFullPath(sourcePath);
        var destination = Path.GetFullPath(destinationPath);
        var destDir = Path.GetDirectoryName(destination)
                      ?? throw new ArgumentException("Некорректный путь назначения.", nameof(destinationPath));

        Directory.CreateDirectory(destDir);
        var tmpPath = Path.Combine(destDir, "." + Guid.NewGuid().ToString("N") + ".vortex-part");

        var info = await CopyToTempAsync(source, tmpPath, progress, ct);

        try
        {
            File.Move(tmpPath, destination);
            return info;
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    /// <summary>Копирует source в tmpPath, считая хеш на лету, затем перечитывает копию и сверяет хеши.</summary>
    private async Task<CopyInfo> CopyToTempAsync(
        string source, string tmpPath, IProgress<long>? progress, CancellationToken ct)
    {
        var before = new FileInfo(source);
        if (!before.Exists)
            throw new FileNotFoundException("Исходный файл не найден.", source);
        var sizeBefore = before.Length;
        var writtenBefore = before.LastWriteTimeUtc;

        try
        {
            string sourceHash;
            long copied = 0;

            await using (var input = new FileStream(
                source, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(
                tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    copied += read;
                    progress?.Report(copied);
                }

                output.Flush(flushToDisk: true);
                sourceHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            AfterWriteHook?.Invoke(tmpPath);

            // Оригинал не должен был измениться, пока мы его копировали
            var after = new FileInfo(source);
            if (copied != sizeBefore || after.Length != sizeBefore || after.LastWriteTimeUtc != writtenBefore)
                throw new IOException("Исходный файл изменился во время копирования. Повторите импорт.");

            var copyHash = await FileHasher.ComputeSha256Async(tmpPath, null, ct);
            if (!string.Equals(copyHash, sourceHash, StringComparison.Ordinal))
                throw new CopyVerificationException(source, sourceHash, copyHash);

            // Сохраняем дату изменения оригинала: по ней считается год в теге и сортируются файлы
            File.SetLastWriteTimeUtc(tmpPath, writtenBefore);

            return new CopyInfo(sourceHash, sizeBefore);
        }
        catch
        {
            TryDelete(tmpPath);
            throw;
        }
    }

    /// <summary>Папка назначения внутри Library. Подпапка не может быть абсолютной и не может выходить за пределы Library.</summary>
    private static string ResolveTargetDir(LibraryPaths library, string? subfolder)
    {
        if (string.IsNullOrWhiteSpace(subfolder)) return library.LibraryDir;

        if (Path.IsPathRooted(subfolder))
            throw new ArgumentException("Подпапка должна быть относительной.", nameof(subfolder));

        var libraryDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library.LibraryDir));
        var target = Path.GetFullPath(Path.Combine(libraryDir, subfolder));
        if (!target.StartsWith(libraryDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Подпапка выходит за пределы библиотеки.", nameof(subfolder));

        return target;
    }

    private static bool IsInside(string path, string root)
    {
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>report.txt, затем report (2).txt, report (3).txt …</summary>
    private static string UniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}