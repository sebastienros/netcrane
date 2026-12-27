// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.IO;
using System.Text;

namespace System.Runtime.InteropServices.WebAssembly
{
    internal static unsafe class NetCraneNative
    {
        private const string Lib = "netcrane_native";

        [DllImport(Lib, EntryPoint = "netcrane_stdout_write")]
        internal static extern void StdoutWrite(byte* bytes, int length);

        [DllImport(Lib, EntryPoint = "netcrane_stderr_write")]
        internal static extern void StderrWrite(byte* bytes, int length);

        [DllImport(Lib, EntryPoint = "netcrane_stdin_read")]
        internal static extern int StdinRead(byte* buffer, int length);

        [DllImport(Lib, EntryPoint = "netcrane_isatty")]
        internal static extern int IsAtty(int fd);

        [DllImport(Lib, EntryPoint = "netcrane_utc_now_ticks")]
        internal static extern long UtcNowTicks();

        [DllImport(Lib, EntryPoint = "netcrane_monotonic_ns")]
        internal static extern long MonotonicNs();

        [DllImport(Lib, EntryPoint = "netcrane_random_fill")]
        internal static extern void RandomFill(byte* buffer, int length);

        [DllImport(Lib, EntryPoint = "netcrane_argc")]
        internal static extern int Argc();

        [DllImport(Lib, EntryPoint = "netcrane_argv_at")]
        internal static extern int ArgvAt(int index, byte* buffer, int capacity);

        [DllImport(Lib, EntryPoint = "netcrane_env_count")]
        internal static extern int EnvCount();

        [DllImport(Lib, EntryPoint = "netcrane_env_at")]
        internal static extern int EnvAt(int index, byte* buffer, int capacity);

        [DllImport(Lib, EntryPoint = "netcrane_getcwd")]
        internal static extern int GetCwd(byte* buffer, int capacity);

        [DllImport(Lib, EntryPoint = "netcrane_exit")]
        internal static extern void Exit(int exitCode);

        [DllImport(Lib, EntryPoint = "netcrane_fs_open")]
        internal static extern int FsOpen(byte* path, int pathLen, int flags, int mode);

        [DllImport(Lib, EntryPoint = "netcrane_fs_close")]
        internal static extern int FsClose(int fd);

        [DllImport(Lib, EntryPoint = "netcrane_fs_read")]
        internal static extern long FsRead(int fd, byte* buf, int len);

        [DllImport(Lib, EntryPoint = "netcrane_fs_write")]
        internal static extern long FsWrite(int fd, byte* buf, int len);

        [DllImport(Lib, EntryPoint = "netcrane_fs_seek")]
        internal static extern long FsSeek(int fd, long offset, int whence);

        [DllImport(Lib, EntryPoint = "netcrane_fs_flush")]
        internal static extern int FsFlush(int fd);

        [DllImport(Lib, EntryPoint = "netcrane_fs_ftruncate")]
        internal static extern int FsTruncate(int fd, long length);

        [DllImport(Lib, EntryPoint = "netcrane_fs_stat")]
        internal static extern int FsStat(byte* path, int pathLen, long* outSize, int* outKind, long* outMtimeTicks);

        [DllImport(Lib, EntryPoint = "netcrane_fs_unlink")]
        internal static extern int FsUnlink(byte* path, int pathLen);

        [DllImport(Lib, EntryPoint = "netcrane_fs_mkdir")]
        internal static extern int FsMkdir(byte* path, int pathLen);

        [DllImport(Lib, EntryPoint = "netcrane_fs_rmdir")]
        internal static extern int FsRmdir(byte* path, int pathLen);

        [DllImport(Lib, EntryPoint = "netcrane_fs_rename")]
        internal static extern int FsRename(byte* oldPath, int oldLen, byte* newPath, int newLen);

        [DllImport(Lib, EntryPoint = "netcrane_fs_listdir")]
        internal static extern int FsListDir(byte* path, int pathLen, byte* outBuf, int cap);

        [DllImport(Lib, EntryPoint = "netcrane_fs_readlink")]
        internal static extern int FsReadLink(byte* path, int pathLen, byte* outBuf, int cap);

        [DllImport(Lib, EntryPoint = "netcrane_fs_symlink")]
        internal static extern int FsSymLink(byte* path, int pathLen, byte* target, int targetLen);

        [DllImport(Lib, EntryPoint = "netcrane_fs_settimes")]
        internal static extern int FsSetTimes(byte* path, int pathLen, int setAtime, long atimeTicks, int setMtime, long mtimeTicks);

        [DllImport(Lib, EntryPoint = "netcrane_thread_current_id")]
        internal static extern int ThreadCurrentId();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        internal static extern long ThreadStartManaged(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_thread_join")]
        internal static extern int ThreadJoin(long osHandle, int timeoutMs);

        [DllImport(Lib, EntryPoint = "netcrane_thread_close_handle")]
        internal static extern void ThreadCloseHandle(long osHandle);

        [DllImport(Lib, EntryPoint = "netcrane_thread_yield")]
        internal static extern int ThreadYield();

        [DllImport(Lib, EntryPoint = "netcrane_monitor_create")]
        internal static extern long MonitorCreate();

        [DllImport(Lib, EntryPoint = "netcrane_monitor_destroy")]
        internal static extern void MonitorDestroy(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_enter")]
        internal static extern int MonitorEnter(long handle, int timeoutMs);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_exit")]
        internal static extern int MonitorExit(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_is_entered")]
        internal static extern int MonitorIsEntered(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_wait")]
        internal static extern int MonitorWait(long handle, int timeoutMs);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_pulse")]
        internal static extern int MonitorPulse(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_monitor_pulse_all")]
        internal static extern int MonitorPulseAll(long handle);

        [DllImport(Lib, EntryPoint = "netcrane_get_errno")]
        internal static extern int GetErrno();

        [DllImport(Lib, EntryPoint = "netcrane_set_errno")]
        internal static extern void SetErrno(int value);

        [DllImport(Lib, EntryPoint = "netcrane_get_last_pinvoke_error")]
        internal static extern int GetLastPInvokeError();

        [DllImport(Lib, EntryPoint = "netcrane_set_last_pinvoke_error")]
        internal static extern void SetLastPInvokeError(int value);

        [DllImport(Lib, EntryPoint = "netcrane_memmove")]
        internal static extern void Memmove(void* dst, void* src, nuint len);

        [DllImport(Lib, EntryPoint = "netcrane_memzero")]
        internal static extern void Memzero(void* dst, nuint len);

        [DllImport(Lib, EntryPoint = "netcrane_memset")]
        internal static extern void Memset(void* dst, int value, nuint len);

        [DllImport(Lib, EntryPoint = "netcrane_getpid")]
        internal static extern int GetPid();
    }

    public sealed class NativePosixPlatform : NetWasmPlatform
    {
        public override IStandardStreams StandardStreams => new NativeStandardStreams();
        public override IClock Clock => new NativeClock();
        public override IRandomSource Random => new NativeRandomSource();
        public override IProcessEnvironment ProcessEnvironment => new NativeProcessEnvironment();
        public override IProcessExit ProcessExit => new NativeProcessExit();
        public override IFileSystem FileSystem => new NativeFileSystem();
    }

    internal sealed unsafe class NativeStandardStreams : IStandardStreams
    {
        public void WriteOutput(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return;
            fixed (byte* ptr = bytes)
            {
                NetCraneNative.StdoutWrite(ptr, bytes.Length);
            }
        }

        public void WriteError(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return;
            fixed (byte* ptr = bytes)
            {
                NetCraneNative.StderrWrite(ptr, bytes.Length);
            }
        }

        public int ReadInput(Span<byte> destination)
        {
            if (destination.IsEmpty) return 0;
            fixed (byte* ptr = destination)
            {
                return NetCraneNative.StdinRead(ptr, destination.Length);
            }
        }

        public bool IsTerminal(StandardStream stream)
        {
            int fd = stream switch
            {
                StandardStream.Input => 0,
                StandardStream.Output => 1,
                StandardStream.Error => 2,
                _ => -1,
            };
            return fd >= 0 && NetCraneNative.IsAtty(fd) != 0;
        }
    }

    internal sealed class NativeClock : IClock
    {
        public DateTime GetUtcNow() => new DateTime(NetCraneNative.UtcNowTicks(), DateTimeKind.Utc);

        public long GetTimestamp() => NetCraneNative.MonotonicNs();
    }

    internal sealed unsafe class NativeRandomSource : IRandomSource
    {
        public void Fill(Span<byte> destination)
        {
            if (destination.IsEmpty) return;
            fixed (byte* ptr = destination)
            {
                NetCraneNative.RandomFill(ptr, destination.Length);
            }
        }
    }

    internal sealed unsafe class NativeProcessEnvironment : IProcessEnvironment
    {
        public string[] GetArguments()
        {
            int count = NetCraneNative.Argc();
            if (count <= 0) return Array.Empty<string>();
            var args = new string[count];
            for (int i = 0; i < count; i++)
            {
                int len = NetCraneNative.ArgvAt(i, null, 0);
                if (len <= 0)
                {
                    args[i] = string.Empty;
                    continue;
                }
                var buf = new byte[len];
                fixed (byte* ptr = buf)
                {
                    NetCraneNative.ArgvAt(i, ptr, len);
                }
                args[i] = Encoding.UTF8.GetString(buf);
            }
            return args;
        }

        public KeyValuePair<string, string>[] GetVariables()
        {
            int count = NetCraneNative.EnvCount();
            if (count <= 0) return Array.Empty<KeyValuePair<string, string>>();
            var list = new List<KeyValuePair<string, string>>(count);
            for (int i = 0; i < count; i++)
            {
                int len = NetCraneNative.EnvAt(i, null, 0);
                if (len <= 0) continue;
                var buf = new byte[len];
                fixed (byte* ptr = buf)
                {
                    NetCraneNative.EnvAt(i, ptr, len);
                }
                string entry = Encoding.UTF8.GetString(buf);
                int eq = entry.IndexOf('=');
                if (eq > 0)
                {
                    list.Add(new KeyValuePair<string, string>(entry.Substring(0, eq), entry.Substring(eq + 1)));
                }
            }
            return list.ToArray();
        }

        public string? GetInitialDirectory()
        {
            int len = NetCraneNative.GetCwd(null, 0);
            if (len <= 0) return null;
            var buf = new byte[len];
            fixed (byte* ptr = buf)
            {
                NetCraneNative.GetCwd(ptr, len);
            }
            return Encoding.UTF8.GetString(buf);
        }
    }

    internal sealed class NativeProcessExit : IProcessExit
    {
        public void Exit(int exitCode) => NetCraneNative.Exit(exitCode);
    }

    internal sealed unsafe class NativeFileSystem : PlatformFileSystem
    {
        private static FileSystemError MapErrno(int negErrno)
        {
            int err = -negErrno;
            return err switch
            {
                2 => FileSystemError.NotFound,       // ENOENT
                13 => FileSystemError.AccessDenied,  // EACCES
                17 => FileSystemError.AlreadyExists, // EEXIST
                20 => FileSystemError.NotDirectory,  // ENOTDIR
                21 => FileSystemError.IsDirectory,   // EISDIR
                39 => FileSystemError.NotEmpty,      // ENOTEMPTY
                22 => FileSystemError.InvalidArgument,// EINVAL
                36 => FileSystemError.NameTooLong,   // ENAMETOOLONG
                40 => FileSystemError.Loop,          // ELOOP
                30 => FileSystemError.ReadOnly,      // EROFS
                28 => FileSystemError.NoSpace,       // ENOSPC
                27 => FileSystemError.FileTooLarge,  // EFBIG
                16 => FileSystemError.Busy,          // EBUSY
                18 => FileSystemError.CrossDevice,   // EXDEV
                9 => FileSystemError.BadHandle,      // EBADF
                _ => FileSystemError.IOError,
            };
        }

        public override FileSystemError Open(string path, FileMode mode, FileAccess access, FileOptions options, out long file)
        {
            file = -1;
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int flags = 0;
            if ((access & FileAccess.Read) != 0) flags |= 1;
            if ((access & FileAccess.Write) != 0) flags |= 2;
            switch (mode)
            {
                case FileMode.CreateNew: flags |= 4 | 32; break;
                case FileMode.Create: flags |= 4 | 8; break;
                case FileMode.Open: break;
                case FileMode.OpenOrCreate: flags |= 4; break;
                case FileMode.Truncate: flags |= 8; break;
                case FileMode.Append: flags |= 4 | 16; break;
            }
            int fd;
            fixed (byte* p = utf8)
            {
                fd = NetCraneNative.FsOpen(p, utf8.Length, flags, 0x1B6); // 0666 octal (rw-rw-rw-)
            }
            if (fd < 0) return MapErrno(fd);
            file = fd;
            return FileSystemError.None;
        }

        public override void Close(long file)
        {
            NetCraneNative.FsClose((int)file);
        }

        public override FileSystemError Read(long file, long offset, Span<byte> destination, out int bytesRead)
        {
            bytesRead = 0;
            long pos = NetCraneNative.FsSeek((int)file, offset, 0);
            if (pos < 0) return MapErrno((int)pos);
            if (destination.IsEmpty) return FileSystemError.None;
            long n;
            fixed (byte* p = destination)
            {
                n = NetCraneNative.FsRead((int)file, p, destination.Length);
            }
            if (n < 0) return MapErrno((int)n);
            bytesRead = (int)n;
            return FileSystemError.None;
        }

        public override FileSystemError Write(long file, long offset, ReadOnlySpan<byte> source)
        {
            long pos = NetCraneNative.FsSeek((int)file, offset, 0);
            if (pos < 0) return MapErrno((int)pos);
            if (source.IsEmpty) return FileSystemError.None;
            int written = 0;
            fixed (byte* p = source)
            {
                while (written < source.Length)
                {
                    long n = NetCraneNative.FsWrite((int)file, p + written, source.Length - written);
                    if (n < 0) return MapErrno((int)n);
                    written += (int)n;
                }
            }
            return FileSystemError.None;
        }

        public override FileSystemError GetLength(long file, out long length)
        {
            length = 0;
            long end = NetCraneNative.FsSeek((int)file, 0, 2);
            if (end < 0) return MapErrno((int)end);
            length = end;
            return FileSystemError.None;
        }

        public override FileSystemError SetLength(long file, long length)
        {
            int rc = NetCraneNative.FsTruncate((int)file, length);
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError Flush(long file)
        {
            int rc = NetCraneNative.FsFlush((int)file);
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError GetStatus(string path, bool followLinks, out FileSystemEntryStatus status)
        {
            status = default;
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            long size = 0;
            int kind = 0;
            long mtime = 0;
            int rc;
            fixed (byte* p = utf8)
            {
                rc = NetCraneNative.FsStat(p, utf8.Length, &size, &kind, &mtime);
            }
            if (rc < 0) return MapErrno(rc);
            var entryKind = kind switch
            {
                1 => FileSystemEntryKind.File,
                2 => FileSystemEntryKind.Directory,
                3 => FileSystemEntryKind.SymbolicLink,
                _ => FileSystemEntryKind.Other,
            };
            DateTime dt = new DateTime(mtime, DateTimeKind.Utc);
            status = new FileSystemEntryStatus(entryKind, size, dt, dt, dt);
            return FileSystemError.None;
        }

        public override FileSystemError CreateDirectory(string path)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int rc;
            fixed (byte* p = utf8) rc = NetCraneNative.FsMkdir(p, utf8.Length);
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError RemoveDirectory(string path)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int rc;
            fixed (byte* p = utf8) rc = NetCraneNative.FsRmdir(p, utf8.Length);
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError DeleteFile(string path)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int rc;
            fixed (byte* p = utf8) rc = NetCraneNative.FsUnlink(p, utf8.Length);
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError Move(string sourcePath, string destinationPath)
        {
            byte[] src = Encoding.UTF8.GetBytes(sourcePath);
            byte[] dst = Encoding.UTF8.GetBytes(destinationPath);
            int rc;
            fixed (byte* sp = src)
            fixed (byte* dp = dst)
            {
                rc = NetCraneNative.FsRename(sp, src.Length, dp, dst.Length);
            }
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError ReadEntries(string path, out DirectoryEntry[] entries)
        {
            entries = Array.Empty<DirectoryEntry>();
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int needed;
            fixed (byte* p = utf8) needed = NetCraneNative.FsListDir(p, utf8.Length, null, 0);
            if (needed < 0) return MapErrno(needed);
            if (needed == 0) return FileSystemError.None;
            var buf = new byte[needed];
            fixed (byte* p = utf8)
            fixed (byte* b = buf)
            {
                needed = NetCraneNative.FsListDir(p, utf8.Length, b, buf.Length);
            }
            if (needed < 0) return MapErrno(needed);
            var list = new List<DirectoryEntry>();
            int start = 0;
            for (int i = 0; i < needed; i++)
            {
                if (buf[i] == 0)
                {
                    if (i > start)
                    {
                        string name = Encoding.UTF8.GetString(buf, start, i - start);
                        string full = path.EndsWith('/') ? path + name : path + "/" + name;
                        var kind = GetStatus(full, true, out var st) == FileSystemError.None
                            ? st.Kind
                            : FileSystemEntryKind.Other;
                        list.Add(new DirectoryEntry(name, kind));
                    }
                    start = i + 1;
                }
            }
            entries = list.ToArray();
            return FileSystemError.None;
        }

        public override FileSystemError ReadLink(string path, out string target)
        {
            target = string.Empty;
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            byte[] buf = new byte[4096];
            int rc;
            fixed (byte* p = utf8)
            fixed (byte* b = buf)
            {
                rc = NetCraneNative.FsReadLink(p, utf8.Length, b, buf.Length);
            }
            if (rc < 0) return MapErrno(rc);
            target = Encoding.UTF8.GetString(buf, 0, rc);
            return FileSystemError.None;
        }

        public override FileSystemError CreateSymbolicLink(string path, string target)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            byte[] tutf8 = Encoding.UTF8.GetBytes(target);
            int rc;
            fixed (byte* p = utf8)
            fixed (byte* t = tutf8)
            {
                rc = NetCraneNative.FsSymLink(p, utf8.Length, t, tutf8.Length);
            }
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }

        public override FileSystemError SetTimes(string path, DateTime? lastAccessTimeUtc, DateTime? lastWriteTimeUtc)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(path);
            int rc;
            fixed (byte* p = utf8)
            {
                rc = NetCraneNative.FsSetTimes(
                    p,
                    utf8.Length,
                    lastAccessTimeUtc.HasValue ? 1 : 0,
                    lastAccessTimeUtc.HasValue ? lastAccessTimeUtc.Value.ToUniversalTime().Ticks : 0,
                    lastWriteTimeUtc.HasValue ? 1 : 0,
                    lastWriteTimeUtc.HasValue ? lastWriteTimeUtc.Value.ToUniversalTime().Ticks : 0);
            }
            return rc < 0 ? MapErrno(rc) : FileSystemError.None;
        }
    }
}
