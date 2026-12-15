// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// Adapted from System.Private.CoreLib Monitor for NetCrane OS threading and NetWasm single reactor.

using System.Runtime.CompilerServices;

namespace System.Threading;

public static class Monitor
{
#if NETCRANE
    private static long s_tableLock;
    private static LockState? s_locks;

    private static long EnsureTableLock()
    {
        long h = Volatile.Read(ref s_tableLock);
        if (h != 0) return h;
        long created = System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorCreate();
        long prev = Interlocked.CompareExchange(ref s_tableLock, created, 0);
        if (prev != 0)
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorDestroy(created);
            return prev;
        }
        return created;
    }

    private static LockState GetOrCreateEntry(object obj)
    {
        for (var state = s_locks; state is not null; state = state.Next)
        {
            if (ReferenceEquals(state.Target, obj))
                return state;
        }
        long handle = System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorCreate();
        var created = new LockState(obj, handle, s_locks);
        s_locks = created;
        return created;
    }

    private static LockState? FindEntry(object obj)
    {
        for (var state = s_locks; state is not null; state = state.Next)
        {
            if (ReferenceEquals(state.Target, obj))
                return state;
        }
        return null;
    }

    private static long UnlinkIfUnused(LockState target)
    {
        if (target.ActiveCount > 0) return 0;
        LockState? previous = null;
        for (var state = s_locks; state is not null; state = state.Next)
        {
            if (ReferenceEquals(state, target))
            {
                if (previous is null) s_locks = state.Next;
                else previous.Next = state.Next;
                long h = state.Handle;
                state.Handle = 0;
                state.Target = null;
                state.Next = null;
                return h;
            }
            previous = state;
        }
        return 0;
    }

    public static void Enter(object obj)
    {
        var lockTaken = false;
        Enter(obj, ref lockTaken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Enter(object obj, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        ArgumentNullException.ThrowIfNull(obj);
        lockTaken = Acquire(obj, Timeout.Infinite);
    }

    public static bool TryEnter(object obj)
    {
        var lockTaken = false;
        TryEnter(obj, 0, ref lockTaken);
        return lockTaken;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TryEnter(object obj, ref bool lockTaken) =>
        TryEnter(obj, 0, ref lockTaken);

    public static bool TryEnter(object obj, int millisecondsTimeout)
    {
        var lockTaken = false;
        TryEnter(obj, millisecondsTimeout, ref lockTaken);
        return lockTaken;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TryEnter(object obj, int millisecondsTimeout, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        ArgumentNullException.ThrowIfNull(obj);
        if (millisecondsTimeout < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout));

        lockTaken = Acquire(obj, millisecondsTimeout);
    }

    public static bool TryEnter(object obj, TimeSpan timeout)
    {
        var lockTaken = false;
        TryEnter(obj, timeout, ref lockTaken);
        return lockTaken;
    }

    public static void TryEnter(object obj, TimeSpan timeout, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        TryEnter(obj, MillisecondsTimeoutFromTimeSpan(timeout), ref lockTaken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Exit(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Release(obj);
    }

    internal static void ExitHeld(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Release(obj);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool IsEntered(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        long lockH = Volatile.Read(ref s_tableLock);
        if (lockH == 0) return false;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            var entry = FindEntry(obj);
            return entry is not null && System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorIsEntered(entry.Handle) != 0;
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
    }

    public static bool Wait(object obj) => Wait(obj, Timeout.Infinite);

    public static bool Wait(object obj, int millisecondsTimeout)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (millisecondsTimeout < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout));
        long lockH = EnsureTableLock();
        LockState? entry;
        long monHandle;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            entry = FindEntry(obj);
            if (entry is null || System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorIsEntered(entry.Handle) == 0)
                throw new SynchronizationLockException();
            entry.ActiveCount++;
            monHandle = entry.Handle;
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }

        int rc = System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorWait(monHandle, millisecondsTimeout);

        long destroyH = 0;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            entry.ActiveCount--;
            destroyH = UnlinkIfUnused(entry);
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
        if (destroyH != 0)
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorDestroy(destroyH);
        if (rc < 0)
            throw new SynchronizationLockException();
        return rc != 0;
    }

    public static bool Wait(object obj, TimeSpan timeout) =>
        Wait(obj, MillisecondsTimeoutFromTimeSpan(timeout));
    public static bool Wait(object obj, int millisecondsTimeout, bool exitContext) =>
        Wait(obj, millisecondsTimeout);
    public static bool Wait(object obj, TimeSpan timeout, bool exitContext) =>
        Wait(obj, MillisecondsTimeoutFromTimeSpan(timeout));

    public static void Pulse(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        long lockH = EnsureTableLock();
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            var entry = FindEntry(obj);
            if (entry is null || System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorPulse(entry.Handle) == 0)
                throw new SynchronizationLockException();
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
    }

    public static void PulseAll(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        long lockH = EnsureTableLock();
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            var entry = FindEntry(obj);
            if (entry is null || System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorPulseAll(entry.Handle) == 0)
                throw new SynchronizationLockException();
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool OwnershipObserved() => true;

    private static bool Acquire(object obj, int timeoutMs)
    {
        long lockH = EnsureTableLock();
        LockState entry;
        long monHandle;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            entry = GetOrCreateEntry(obj);
            entry.ActiveCount++;
            monHandle = entry.Handle;
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }

        if (System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(monHandle, timeoutMs) != 0)
            return true;

        long destroyH = 0;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            entry.ActiveCount--;
            destroyH = UnlinkIfUnused(entry);
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
        if (destroyH != 0)
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorDestroy(destroyH);
        return false;
    }

    private static void Release(object obj)
    {
        long lockH = Volatile.Read(ref s_tableLock);
        if (lockH == 0)
            throw new SynchronizationLockException();
        long destroyH = 0;
        System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorEnter(lockH, -1);
        try
        {
            var entry = FindEntry(obj);
            if (entry is null || System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(entry.Handle) == 0)
                throw new SynchronizationLockException();
            entry.ActiveCount--;
            destroyH = UnlinkIfUnused(entry);
        }
        finally
        {
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorExit(lockH);
        }
        if (destroyH != 0)
            System.Runtime.InteropServices.WebAssembly.NetCraneNative.MonitorDestroy(destroyH);
    }

    private static int MillisecondsTimeoutFromTimeSpan(TimeSpan timeout)
    {
        var milliseconds = (long)timeout.TotalMilliseconds;
        if (milliseconds < Timeout.Infinite || milliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return (int)milliseconds;
    }

    private static void ValidateLockTaken(bool lockTaken)
    {
        if (lockTaken)
            throw new ArgumentException("The lockTaken argument must be false.", nameof(lockTaken));
    }

    private sealed class LockState(object target, long handle, LockState? next)
    {
        internal object? Target { get; set; } = target;
        internal long Handle { get; set; } = handle;
        internal LockState? Next { get; set; } = next;
        internal int ActiveCount { get; set; }
    }
#else
    private static LockState? s_locks;

    public static void Enter(object obj)
    {
        var lockTaken = false;
        Enter(obj, ref lockTaken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Enter(object obj, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        ArgumentNullException.ThrowIfNull(obj);
        Acquire(obj);
        lockTaken = true;
    }

    public static bool TryEnter(object obj)
    {
        var lockTaken = false;
        TryEnter(obj, 0, ref lockTaken);
        return lockTaken;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TryEnter(object obj, ref bool lockTaken) =>
        TryEnter(obj, 0, ref lockTaken);

    public static bool TryEnter(object obj, int millisecondsTimeout)
    {
        var lockTaken = false;
        TryEnter(obj, millisecondsTimeout, ref lockTaken);
        return lockTaken;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TryEnter(object obj, int millisecondsTimeout, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        ArgumentNullException.ThrowIfNull(obj);
        if (millisecondsTimeout < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout));

        Acquire(obj);
        lockTaken = true;
    }

    public static bool TryEnter(object obj, TimeSpan timeout)
    {
        var lockTaken = false;
        TryEnter(obj, timeout, ref lockTaken);
        return lockTaken;
    }

    public static void TryEnter(object obj, TimeSpan timeout, ref bool lockTaken)
    {
        ValidateLockTaken(lockTaken);
        TryEnter(obj, MillisecondsTimeoutFromTimeSpan(timeout), ref lockTaken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Exit(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Release(obj);
    }

    internal static void ExitHeld(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Release(obj);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool IsEntered(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        for (var state = s_locks; state is not null; state = state.Next)
            if (ReferenceEquals(state.Target, obj))
                return true;
        return false;
    }

    public static bool Wait(object obj) => Wait(obj, Timeout.Infinite);

    public static bool Wait(object obj, int millisecondsTimeout)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (millisecondsTimeout < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsTimeout));
        if (!IsEntered(obj))
            throw new SynchronizationLockException();
        if (millisecondsTimeout != 0)
            throw BlockingNotSupported();
        return false;
    }

    public static bool Wait(object obj, TimeSpan timeout) =>
        Wait(obj, MillisecondsTimeoutFromTimeSpan(timeout));
    public static bool Wait(object obj, int millisecondsTimeout, bool exitContext) =>
        Wait(obj, millisecondsTimeout);
    public static bool Wait(object obj, TimeSpan timeout, bool exitContext) =>
        Wait(obj, MillisecondsTimeoutFromTimeSpan(timeout));

    public static void Pulse(object obj) => RequireEntered(obj);
    public static void PulseAll(object obj) => RequireEntered(obj);

    private static void RequireEntered(object obj)
    {
        if (!IsEntered(obj))
            throw new SynchronizationLockException();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool OwnershipObserved() => true;

    private static void Acquire(object obj)
    {
        if (!OwnershipObserved())
            return;
        for (var state = s_locks; state is not null; state = state.Next)
        {
            if (!ReferenceEquals(state.Target, obj))
                continue;
            state.RecursionCount++;
            return;
        }

        s_locks = new LockState(obj, s_locks);
    }

    private static void Release(object obj)
    {
        if (!OwnershipObserved())
            return;
        LockState? previous = null;
        for (var state = s_locks; state is not null; state = state.Next)
        {
            if (!ReferenceEquals(state.Target, obj))
            {
                previous = state;
                continue;
            }

            if (--state.RecursionCount == 0)
            {
                if (previous is null)
                    s_locks = state.Next;
                else
                    previous.Next = state.Next;
                state.Target = null;
                state.Next = null;
            }
            return;
        }

        throw new SynchronizationLockException();
    }

    private static int MillisecondsTimeoutFromTimeSpan(TimeSpan timeout)
    {
        var milliseconds = (long)timeout.TotalMilliseconds;
        if (milliseconds < Timeout.Infinite || milliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return (int)milliseconds;
    }

    private static void ValidateLockTaken(bool lockTaken)
    {
        if (lockTaken)
            throw new ArgumentException("The lockTaken argument must be false.", nameof(lockTaken));
    }

    private static PlatformNotSupportedException BlockingNotSupported() => new(
        "A monitor wait that blocks requires managed threads.");

    private sealed class LockState(object target, LockState? next)
    {
        internal object? Target { get; set; } = target;
        internal LockState? Next { get; set; } = next;
        internal int RecursionCount { get; set; } = 1;
    }
#endif
}
