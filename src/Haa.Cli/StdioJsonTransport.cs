using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Cli;

/// <summary>
/// Shared AOT-safe JSON serialization options, bounded concurrent line-delimited
/// stdio read/write framing, and JSON parameter helpers for MCP and RPC-stdio hosts.
/// </summary>
internal static class StdioJsonTransport
{
    public static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = EngineJsonContext.Default
    };

    public static async Task RunLineLoopAsync(
        TextReader input,
        Func<string, Task> processLine,
        CancellationToken cancellationToken)
    {
        var pending = new ConcurrentDictionary<Task, byte>();

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var task = Task.Run(() => processLine(line));
            pending[task] = 0;
            _ = task.ContinueWith(t => pending.TryRemove(t, out _), TaskScheduler.Default);
        }

        if (!pending.IsEmpty)
        {
            try
            {
                await Task.WhenAll(pending.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort drain on EOF/shutdown.
            }
        }
    }

    public static async Task WriteJsonLineAsync(
        TextWriter output,
        SemaphoreSlim writeLock,
        JsonObject payload,
        CancellationToken ct)
    {
        var line = payload.ToJsonString(WireJsonOptions);
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static string? GetString(JsonObject obj, string key)
        => obj[key]?.GetValueKind() == JsonValueKind.String ? obj[key]!.GetValue<string>() : null;

    public static bool GetBool(JsonObject obj, string key)
        => obj[key]?.GetValueKind() is JsonValueKind.True;

    public static long GetInt64(JsonObject obj, string key, long defaultValue = 0)
        => obj[key] is JsonValue v && v.TryGetValue<long>(out var parsed) ? parsed : defaultValue;

    public static int GetInt32(JsonObject obj, string key, int defaultValue = 0)
        => obj[key] is JsonValue v && v.TryGetValue<int>(out var parsed) ? parsed : defaultValue;
}
