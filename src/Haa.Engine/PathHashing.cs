using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Haa.Engine;

public static class PathHashing
{
    public static string NormalizeInstallDirectory(string? installDirectory)
    {
        var raw = string.IsNullOrWhiteSpace(installDirectory)
            ? AppContext.BaseDirectory
            : installDirectory.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var full = Path.GetFullPath(raw);
        return full
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
    }

    public static string ComputeInstallPathHash(string? installDirectory)
    {
        var normalized = NormalizeInstallDirectory(installDirectory);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    public static string BuildEnginePipeName(string? installDirectory)
        => $"HAA_ENGINE_{ComputeInstallPathHash(installDirectory)}";

    public static string BuildScheduleTaskName(string? workspaceRoot)
        => $"HAA_Schedule_{ComputeInstallPathHash(workspaceRoot)}";

    public static string BuildScheduleTaskName(string? workspaceRoot, int slotNumber)
    {
        if (slotNumber < 1)
            throw new ArgumentOutOfRangeException(nameof(slotNumber), slotNumber, "Schedule slot number must be >= 1.");

        return $"HAA_Schedule_{ComputeInstallPathHash(workspaceRoot)}_{slotNumber.ToString(CultureInfo.InvariantCulture)}";
    }
}

public static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllTextAtomic(
        string targetPath,
        string content,
        bool createBackup = true,
        int maxAttempts = 6,
        TimeSpan? initialRetryDelay = null,
        TimeSpan? maxRetryDelay = null)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var fullTarget = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullTarget)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{targetPath}'.");
        Directory.CreateDirectory(directory);

        var fileName = Path.GetFileName(fullTarget);
        var bakPath = createBackup ? Path.Combine(directory, $"{fileName}.bak") : null;
        var bytes = Utf8NoBom.GetBytes(content);
        var delayMs = (initialRetryDelay ?? TimeSpan.FromMilliseconds(15)).TotalMilliseconds;
        var maxDelayMs = (maxRetryDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds;
        if (maxDelayMs < delayMs)
            maxDelayMs = delayMs;

        for (var attempt = 1; ; attempt++)
        {
            var tmpPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(
                    tmpPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(fullTarget))
                {
                    try
                    {
                        File.Replace(tmpPath, fullTarget, bakPath, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Move(tmpPath, fullTarget, overwrite: true);
                    }
                    catch (FileNotFoundException) when (File.Exists(tmpPath) && !File.Exists(fullTarget))
                    {
                        File.Move(tmpPath, fullTarget, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tmpPath, fullTarget, overwrite: true);
                }
                return;
            }
            catch (Exception ex) when (
                attempt < maxAttempts &&
                ((ex is IOException && ex is not DirectoryNotFoundException && ex is not FileNotFoundException) ||
                 ex is UnauthorizedAccessException))
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    public static void DeleteWithRetry(
        string path,
        int maxAttempts = 6,
        TimeSpan? initialRetryDelay = null,
        TimeSpan? maxRetryDelay = null,
        Action<string>? onError = null)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var delayMs = (initialRetryDelay ?? TimeSpan.FromMilliseconds(10)).TotalMilliseconds;
        var maxDelayMs = (maxRetryDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds;
        if (maxDelayMs < delayMs)
            maxDelayMs = delayMs;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex.Message);
                return;
            }
        }
    }
}

public sealed class WorkspaceFileLock : IDisposable
{
    private readonly FileStream _stream;

    private WorkspaceFileLock(FileStream stream) => _stream = stream;

    public static WorkspaceFileLock Acquire(
        string lockPath,
        TimeSpan? timeout = null,
        TimeSpan? initialRetryDelay = null,
        TimeSpan? maxRetryDelay = null,
        Action<string>? onTimeoutLog = null)
    {
        var fullPath = Path.GetFullPath(lockPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var limit = timeout ?? TimeSpan.FromSeconds(5);
        if (limit < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Lock timeout must be non-negative.");

        var sw = Stopwatch.StartNew();
        var useJitter = initialRetryDelay is null;
        var delayMs = (initialRetryDelay ?? TimeSpan.FromMilliseconds(10)).TotalMilliseconds;
        var maxDelayMs = (maxRetryDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds;
        if (maxDelayMs < delayMs)
            maxDelayMs = delayMs;

        Exception? lastError = null;
        while (true)
        {
            try
            {
                // Keep lock file on disk across releases to avoid POSIX unlink-inode lock races.
                var fs = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new WorkspaceFileLock(fs);
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }

            var remaining = limit - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                var msg = $"Timed out after {limit.TotalMilliseconds:F0}ms acquiring cross-process lock '{fullPath}'.";
                onTimeoutLog?.Invoke(msg);
                throw new IOException(msg, lastError);
            }

            var sleepMs = useJitter
                ? Math.Min(Random.Shared.Next(5, 26), Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)))
                : Math.Min(delayMs, remaining.TotalMilliseconds);
            if (sleepMs > 0)
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(sleepMs)));

            if (!useJitter)
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
        }
    }

    public void Dispose() => _stream.Dispose();
}

public static class AtomicFileReader
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string? ReadTextWithRetry(
        string filePath,
        int maxAttempts = 6,
        TimeSpan? initialRetryDelay = null,
        TimeSpan? maxRetryDelay = null,
        bool throwIfEmpty = false)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (!File.Exists(filePath))
            return null;

        var delayMs = (initialRetryDelay ?? TimeSpan.FromMilliseconds(10)).TotalMilliseconds;
        var maxDelayMs = (maxRetryDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds;
        if (maxDelayMs < delayMs)
            maxDelayMs = delayMs;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                string raw;
                using (var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    raw = sr.ReadToEnd();
                }

                if (throwIfEmpty && string.IsNullOrWhiteSpace(raw))
                {
                    throw new InvalidDataException($"Existing file '{filePath}' is empty; refusing to overwrite.");
                }

                return raw;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (
                attempt < maxAttempts &&
                ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
        }
    }

    public static T ReadWithRetry<T>(
        string filePath,
        Func<string, T> parseAndValidate,
        int maxAttempts = 6,
        TimeSpan? initialRetryDelay = null,
        TimeSpan? maxRetryDelay = null,
        bool throwIfEmpty = true)
    {
        ArgumentNullException.ThrowIfNull(parseAndValidate);
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var delayMs = (initialRetryDelay ?? TimeSpan.FromMilliseconds(10)).TotalMilliseconds;
        var maxDelayMs = (maxRetryDelay ?? TimeSpan.FromMilliseconds(100)).TotalMilliseconds;
        if (maxDelayMs < delayMs)
            maxDelayMs = delayMs;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                string raw;
                using (var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    raw = sr.ReadToEnd();
                }

                if (throwIfEmpty && string.IsNullOrWhiteSpace(raw))
                {
                    throw new InvalidDataException($"Existing file '{filePath}' is empty; refusing to overwrite.");
                }

                return parseAndValidate(raw);
            }
            catch (Exception ex) when (
                attempt < maxAttempts &&
                ex is not FileNotFoundException &&
                ex is not DirectoryNotFoundException &&
                ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
        }
    }

    public static T? ReadJsonWithBackupFallback<T>(string primaryPath, JsonTypeInfo<T> typeInfo)
    {
        var fullPrimary = Path.GetFullPath(primaryPath);
        var text = File.ReadAllText(fullPrimary, Utf8NoBom);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (TryReadBackup(fullPrimary + ".bak", typeInfo, out var backup))
                return backup;
            throw new InvalidDataException($"JSON file '{fullPrimary}' is empty.");
        }

        try
        {
            return JsonSerializer.Deserialize(text, typeInfo);
        }
        catch (JsonException)
        {
            if (TryReadBackup(fullPrimary + ".bak", typeInfo, out var backup))
                return backup;
            throw;
        }
    }

    private static bool TryReadBackup<T>(string backupPath, JsonTypeInfo<T> typeInfo, out T? value)
    {
        value = default;
        if (!File.Exists(backupPath))
            return false;

        try
        {
            var bakText = File.ReadAllText(backupPath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(bakText))
                return false;
            var parsed = JsonSerializer.Deserialize(bakText, typeInfo);
            if (parsed is null)
                return false;
            value = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
