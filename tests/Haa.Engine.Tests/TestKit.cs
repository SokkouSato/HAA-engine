using System.Diagnostics;

namespace Haa.Engine.Tests;

public sealed class AssertException(string message) : Exception(message);

public sealed class TestSkippedException(string reason) : Exception(reason);

public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new AssertException(message ?? "Expected true, got false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
            throw new AssertException(message ?? "Expected false, got true.");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertException(message ?? $"Expected '{expected}', actual '{actual}'.");
    }

    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            throw new AssertException(message ?? $"Expected value different from '{notExpected}'.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
            throw new AssertException(message ?? "Expected non-null value.");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
            throw new AssertException(message ?? $"Expected null, got '{value}'.");
    }

    public static void Skip(string reason)
        => throw new TestSkippedException(reason);

    public static void Contains(string expectedSubstring, string? actual, string? message = null)
    {
        if (actual is null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
            throw new AssertException(message ?? $"Expected '{actual}' to contain '{expectedSubstring}'.");
    }
}

public sealed class TempWorkspace : IDisposable
{
    public string Root { get; }

    public TempWorkspace(string prefix = "haa_engine_test")
    {
        Root = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}

public sealed class TestRunner
{
    private readonly List<(string Name, Func<Task> Body)> _tests = [];

    public void Add(string name, Action body)
        => _tests.Add((name, () => { body(); return Task.CompletedTask; }));

    public void AddAsync(string name, Func<Task> body)
        => _tests.Add((name, body));

    public async Task<int> RunAsync()
    {
        var sw = Stopwatch.StartNew();
        var passed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var (name, body) in _tests)
        {
            try
            {
                await body();
                passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            catch (TestSkippedException ex)
            {
                skipped++;
                Console.WriteLine($"  [SKIP] {name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        sw.Stop();
        Console.WriteLine($"Haa.Engine.Tests: {passed}/{passed + failed} passed, {skipped} skipped ({sw.ElapsedMilliseconds} ms)");
        return failed == 0 ? 0 : 1;
    }
}
