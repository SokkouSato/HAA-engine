using System.Buffers;

namespace Haa.Engine.Maa;

/// <summary>
/// Zero-dependency, NativeAOT-safe struct lease wrapping <see cref="ArrayPool{T}.Shared"/>
/// with explicit logical length, deterministic idempotent return on <see cref="Dispose"/>,
/// and a configurable maximum pooled byte cap so pathological huge buffers are never pinned
/// in the shared pool indefinitely.
/// </summary>
public struct PooledBufferLease : IDisposable
{
    /// <summary>
    /// Default 16 MiB pooling ceiling (covers 720p/1080p BGR/BGRA and 1440p BGR frames while
    /// avoiding long-term pool retention of abnormally large buffers).
    /// </summary>
    public const int DefaultMaxPooledBytes = 16 * 1024 * 1024;

    private byte[]? _buffer;
    private int _length;
    private bool _pooled;
    private bool _clearOnReturn;

    private PooledBufferLease(byte[] buffer, int length, bool pooled, bool clearOnReturn)
    {
        _buffer = buffer;
        _length = length;
        _pooled = pooled;
        _clearOnReturn = clearOnReturn;
    }

    public static PooledBufferLease Rent(
        int length,
        bool clearOnReturn = false,
        int maxPooledBytes = DefaultMaxPooledBytes)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Buffer length must be non-negative.");
        if (length == 0)
            return new PooledBufferLease([], 0, pooled: false, clearOnReturn: false);

        if (maxPooledBytes > 0 && length <= maxPooledBytes)
        {
            var rented = ArrayPool<byte>.Shared.Rent(length);
            return new PooledBufferLease(rented, length, pooled: true, clearOnReturn: clearOnReturn);
        }

        return new PooledBufferLease(new byte[length], length, pooled: false, clearOnReturn: false);
    }

    /// <summary>
    /// Wraps an existing caller-owned array slice without renting or returning it on <see cref="Dispose"/>.
    /// </summary>
    public static PooledBufferLease Wrap(byte[] existing, int length)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (length < 0 || length > existing.Length)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Wrapped length must be within [0, existing.Length].");

        return new PooledBufferLease(existing, length, pooled: false, clearOnReturn: false);
    }

    public readonly int Length => _length;
    public readonly bool IsPooled => _pooled;
    public readonly bool IsEmpty => _length == 0;

    public readonly Span<byte> Span => _buffer is null ? Span<byte>.Empty : _buffer.AsSpan(0, _length);
    public readonly ReadOnlySpan<byte> ReadOnlySpan => _buffer is null ? ReadOnlySpan<byte>.Empty : _buffer.AsSpan(0, _length);
    public readonly Memory<byte> Memory => _buffer is null ? Memory<byte>.Empty : _buffer.AsMemory(0, _length);
    public readonly ReadOnlyMemory<byte> ReadOnlyMemory => _buffer is null ? ReadOnlyMemory<byte>.Empty : _buffer.AsMemory(0, _length);

    /// <summary>
    /// Returns the underlying backing array (which may be larger than <see cref="Length"/> when pooled).
    /// Callers must never retain this reference beyond the lifetime of this lease.
    /// </summary>
    public readonly byte[]? DangerousGetArray() => _buffer;

    public void Dispose()
    {
        var buf = _buffer;
        var wasPooled = _pooled;
        var clear = _clearOnReturn;
        _buffer = null;
        _length = 0;
        _pooled = false;
        _clearOnReturn = false;

        if (wasPooled && buf is not null)
            ArrayPool<byte>.Shared.Return(buf, clearArray: clear);
    }
}
