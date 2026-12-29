using System.Buffers;
using System.Runtime.InteropServices;

namespace EdgeSense.Core.Memory;

/// <summary>
/// Deterministic unmanaged pixel buffer backed by <see cref="NativeMemory.Alloc(nuint)"/>.
/// Uses an internal <see cref="SafeHandle"/> for leak safety without placing a finalizer on
/// <see cref="MemoryManager{T}"/> (avoiding CA2015), and frees native memory immediately when both
/// the owner and all active leases/pins have been released.
/// </summary>
public sealed unsafe class NativePixelBuffer : MemoryManager<byte>
{
    private readonly NativeAllocationHandle _handle;
    private int _refCount;
    private int _ownerDisposed;

    private NativePixelBuffer(NativeAllocationHandle handle, int byteLength)
    {
        _handle = handle;
        ByteLength = byteLength;
        _refCount = 1;
    }

    public IntPtr Pointer => _handle.CurrentPointer;

    public int ByteLength { get; }

    public bool IsDisposed => Volatile.Read(ref _ownerDisposed) != 0;

    public static NativePixelBuffer Allocate(int byteLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(byteLength, 0);
        void* raw = NativeMemory.Alloc((nuint)byteLength);
        return new NativePixelBuffer(new NativeAllocationHandle((nint)raw), byteLength);
    }

    public void Dispose() => ((IDisposable)this).Dispose();

    /// <summary>
    /// Acquires a reference-counted lease that keeps the underlying native allocation valid
    /// until the returned handle is disposed. Returns <see langword="null"/> if the owner has already disposed.
    /// </summary>
    public IDisposable? TryAcquireLease()
    {
        if (!TryAddRef(requireOwnerAlive: true))
        {
            return null;
        }

        return new Lease(this);
    }

    public override Span<byte> GetSpan()
    {
        nint ptr = _handle.CurrentPointer;
        if (ptr == 0)
        {
            throw new ObjectDisposedException(nameof(NativePixelBuffer));
        }

        return new Span<byte>((void*)ptr, ByteLength);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        if ((uint)elementIndex > (uint)ByteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(elementIndex));
        }

        if (!TryAddRef(requireOwnerAlive: false))
        {
            throw new ObjectDisposedException(nameof(NativePixelBuffer));
        }

        nint ptr = _handle.CurrentPointer;
        if (ptr == 0)
        {
            ReleaseRef();
            throw new ObjectDisposedException(nameof(NativePixelBuffer));
        }

        return new MemoryHandle((byte*)ptr + elementIndex, default, this);
    }

    public override void Unpin()
    {
        ReleaseRef();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        if (Interlocked.Exchange(ref _ownerDisposed, 1) == 0)
        {
            ReleaseRef();
        }
    }

    private bool TryAddRef(bool requireOwnerAlive)
    {
        while (true)
        {
            if (requireOwnerAlive && Volatile.Read(ref _ownerDisposed) != 0)
            {
                return false;
            }

            int current = Volatile.Read(ref _refCount);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                if (requireOwnerAlive && Volatile.Read(ref _ownerDisposed) != 0)
                {
                    ReleaseRef();
                    return false;
                }

                return true;
            }
        }
    }

    private void ReleaseRef()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            _handle.Dispose();
        }
    }

    private sealed class Lease(NativePixelBuffer owner) : IDisposable
    {
        private NativePixelBuffer? _owner = owner;

        public void Dispose()
        {
            var target = Interlocked.Exchange(ref _owner, null);
            target?.ReleaseRef();
        }
    }

    private sealed class NativeAllocationHandle : SafeHandle
    {
        private nint _ptr;

        public NativeAllocationHandle(nint pointer)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            _ptr = pointer;
            SetHandle(pointer);
        }

        public IntPtr CurrentPointer => Volatile.Read(ref _ptr);

        public override bool IsInvalid => Volatile.Read(ref _ptr) == 0;

        protected override bool ReleaseHandle()
        {
            nint ptr = Interlocked.Exchange(ref _ptr, 0);
            if (ptr != 0)
            {
                NativeMemory.Free((void*)ptr);
            }

            return true;
        }
    }
}
