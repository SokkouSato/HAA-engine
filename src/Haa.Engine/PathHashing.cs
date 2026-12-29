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

    public static void WriteAllTextAtomic(string targetPath, string content)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(fullTarget)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{targetPath}'.");
        Directory.CreateDirectory(directory);

        var fileName = Path.GetFileName(fullTarget);
        var tmpPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        var bakPath = Path.Combine(directory, $"{fileName}.bak");

        try
        {
            var bytes = Utf8NoBom.GetBytes(content);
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

            const int maxReplaceAttempts = 5;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(fullTarget))
                    {
                        File.Replace(tmpPath, fullTarget, bakPath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmpPath, fullTarget, overwrite: true);
                    }
                    break;
                }
                catch (Exception ex) when (
                    attempt < maxReplaceAttempts &&
                    (ex is IOException or UnauthorizedAccessException))
                {
                    Thread.Sleep(15 * attempt);
                }
            }
        }
        catch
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
            throw;
        }
    }
}

public sealed class WorkspaceFileLock : IDisposable
{
    private readonly FileStream _stream;

    private WorkspaceFileLock(FileStream stream) => _stream = stream;

    public static WorkspaceFileLock Acquire(string lockPath, TimeSpan? timeout = null)
    {
        var fullPath = Path.GetFullPath(lockPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var deadline = Environment.TickCount64 + Math.Max(1, (long)limit.TotalMilliseconds);

        while (true)
        {
            try
            {
                var fs = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new WorkspaceFileLock(fs);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(Random.Shared.Next(5, 26));
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}

public static class AtomicFileReader
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
