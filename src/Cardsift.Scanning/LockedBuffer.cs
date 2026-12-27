using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Cardsift.Scanning;

/// <summary>
/// A buffer for file contents: locked in RAM so it's never written to the page file, excluded from crash dumps, and
/// cleared when disposed (design.md, section 5). Used for each scanner's read buffer, and for archives inside archives
/// and PDFs while they're being read.
/// </summary>
/// <remarks>
/// The buffer is a page-aligned window in a pinned array one page larger, so it has its pages to itself. Two pinned
/// arrays can share the page where one ends and the next begins; locking both and unlocking one would then unlock the
/// page they share, and the second unlock would fail and leave its pages locked.
/// </remarks>
internal sealed class LockedBuffer : IDisposable
{
    private readonly byte[] _storage;

    private LockedBuffer(int size)
    {
        int page = Environment.SystemPageSize;
        int rounded = (int)Math.Min(Array.MaxLength - page, ((long)size + page - 1) / page * page);
        _storage = GC.AllocateArray<byte>(rounded + page, pinned: true); // zeroed, so nothing from before is in it
        long address = Marshal.UnsafeAddrOfPinnedArrayElement(_storage, 0);
        Segment = new ArraySegment<byte>(_storage, (int)((page - (address % page)) % page), rounded);
        IsExcludedFromDumps = CrashDumps.Exclude(Segment);
    }

    /// <summary>The usable buffer, at least the size asked for.</summary>
    public ArraySegment<byte> Segment { get; }

    /// <summary>Whether Windows accepted locking it in RAM. Always true for one from <see cref="TryCreate(int)"/>.</summary>
    public bool IsLocked { get; private set; }

    /// <summary>Whether Windows accepted keeping it out of crash dumps.</summary>
    public bool IsExcludedFromDumps { get; }

    /// <summary>Exposed for tests that check the whole array is cleared after use.</summary>
    internal ReadOnlySpan<byte> Storage => _storage;

    internal bool IsDisposed { get; private set; }

    /// <summary>
    /// A locked buffer of at least <paramref name="size"/> bytes, or <see langword="null"/> when Windows won't lock it.
    /// Card data is then not read into it, rather than into memory that could be written to the page file.
    /// </summary>
    public static LockedBuffer? TryCreate(int size) => TryCreate(size, MemoryLock.TryLock);

    /// <summary>Test hook: lets tests act as a Windows that refuses the lock.</summary>
    internal static LockedBuffer? TryCreate(int size, Func<ArraySegment<byte>, bool> tryLock)
    {
        LockedBuffer buffer = Create(size, tryLock);
        if (buffer.IsLocked)
        {
            return buffer;
        }

        buffer.Dispose();
        return null;
    }

    /// <summary>
    /// Like <see cref="TryCreate(int)"/>, but returns the buffer even when Windows won't lock it: the caller must check
    /// <see cref="IsLocked"/> and report it.
    /// </summary>
    public static LockedBuffer Create(int size) => Create(size, MemoryLock.TryLock);

    /// <summary>Test hook, as for <see cref="TryCreate(int, Func{ArraySegment{byte}, bool})"/>.</summary>
    internal static LockedBuffer Create(int size, Func<ArraySegment<byte>, bool> tryLock)
    {
        var buffer = new LockedBuffer(size);
        try
        {
            buffer.IsLocked = tryLock(buffer.Segment);
            return buffer;
        }
        catch
        {
            buffer.Dispose(); // no caller will get it to dispose
            throw;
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
        if (IsExcludedFromDumps)
        {
            _ = CrashDumps.StopExcluding(Segment);
        }

        if (IsLocked)
        {
            _ = MemoryLock.Unlock(Segment);
        }
    }
}
