using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Cardsift.Scanning;

/// <summary>
/// A buffer for an archive inside an archive, created only while it's being read: locked in RAM so it's never written
/// to the page file, excluded from crash dumps, and cleared when disposed. Like the read buffer (design.md, section 5).
/// </summary>
/// <remarks>
/// The buffer is a page-aligned window in a pinned array, so it has its pages to itself and unlocking it can't unlock
/// part of another locked buffer (see <see cref="FileScanner"/>).
/// </remarks>
internal sealed class LockedBuffer : IDisposable
{
    private readonly byte[] _storage;
    private readonly bool _excluded;
    private bool _locked;

    private LockedBuffer(int size)
    {
        int page = Environment.SystemPageSize;
        int rounded = (int)Math.Min(Array.MaxLength - page, ((long)size + page - 1) / page * page);
        _storage = GC.AllocateArray<byte>(rounded + page, pinned: true); // zeroed, so nothing from before is in it
        long address = Marshal.UnsafeAddrOfPinnedArrayElement(_storage, 0);
        Segment = new ArraySegment<byte>(_storage, (int)((page - (address % page)) % page), rounded);
        _excluded = CrashDumps.Exclude(Segment);
    }

    /// <summary>The usable buffer, at least the size asked for.</summary>
    public ArraySegment<byte> Segment { get; }

    /// <summary>Exposed for tests that check the whole array is cleared after use.</summary>
    internal ReadOnlySpan<byte> Storage => _storage;

    internal bool IsDisposed { get; private set; }

    /// <summary>
    /// A locked buffer of at least <paramref name="size"/> bytes, or <see langword="null"/> when Windows won't lock it.
    /// Card data is then not read into it, rather than into memory that could be written to the page file.
    /// </summary>
    public static LockedBuffer? TryCreate(int size)
    {
        var buffer = new LockedBuffer(size);
        try
        {
            buffer._locked = MemoryLock.TryLock(buffer.Segment);
            return buffer._locked ? buffer : null;
        }
        finally
        {
            // Not locked, or locking threw: clear it now, since no caller will get it to dispose.
            if (!buffer._locked)
            {
                buffer.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        CryptographicOperations.ZeroMemory(_storage);
        if (_excluded)
        {
            _ = CrashDumps.StopExcluding(Segment);
        }

        if (_locked)
        {
            _ = MemoryLock.Unlock(Segment);
        }
    }
}
