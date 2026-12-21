namespace Glacier.Agent.Sandbox;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[SupportedOSPlatform("macos")]
internal static unsafe partial class MacOsNativeMethods
{
    internal const int SIGKILL = 9;
    internal const int SIGTERM = 15;

    internal const int WNOHANG = 1;

    internal const int O_RDONLY = 0;
    internal const int O_WRONLY = 1;
    internal const int O_NONBLOCK = 0x4;
    internal const int O_CLOEXEC = 0x1000000;

    internal const int F_GETFD = 1;
    internal const int F_SETFD = 2;
    internal const int FD_CLOEXEC = 1;
    internal const int F_GETFL = 3;
    internal const int F_SETFL = 4;

    internal const int X_OK = 1;

    internal const short POLLIN = 0x1;
    internal const short POLLERR = 0x8;
    internal const short POLLHUP = 0x10;

    internal const int EPERM = 1;
    internal const int ENOENT = 2;
    internal const int EINTR = 4;
    internal const int EACCES = 13;
    internal const int EINVAL = 22;
    internal const int EPIPE = 32;
    internal const int EAGAIN = 35;

    internal const short EVFILT_READ = -1;
    internal const short EVFILT_PROC = -5;
    internal const ushort EV_ADD = 0x1;
    internal const ushort EV_DELETE = 0x2;
    internal const ushort EV_ONESHOT = 0x10;
    internal const ushort EV_EOF = 0x8000;
    internal const uint NOTE_EXIT = 0x80000000u;

    internal const int PATH_MAX = 1024;

    internal const int GLACIER_MACOS_STAGE_OK = 0;
    internal const int GLACIER_MACOS_STAGE_FORK = 1;
    internal const int GLACIER_MACOS_STAGE_DUP = 2;
    internal const int GLACIER_MACOS_STAGE_CHDIR = 3;
    internal const int GLACIER_MACOS_STAGE_RLIMIT = 4;
    internal const int GLACIER_MACOS_STAGE_SANDBOX_INIT = 5;
    internal const int GLACIER_MACOS_STAGE_EXECVE = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct GlacierMacOsSpawnArgs
    {
        public byte* ExePath;
        public byte** Argv;
        public byte** Envp;
        public byte* WorkDir;
        public byte* SeatbeltProfile;
        public int SyncReadFd;
        public int SyncWriteFd;
        public int ErrReadFd;
        public int ErrWriteFd;
        public int InReadFd;
        public int InWriteFd;
        public int OutReadFd;
        public int OutWriteFd;
        public int ErrOutReadFd;
        public int ErrOutWriteFd;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GlacierMacOsSpawnResult
    {
        public int ChildPid;
        public int ErrNo;
        public int SeatbeltApplied;
        public int Stage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEvent
    {
        public nuint Ident;
        public short Filter;
        public ushort Flags;
        public uint Fflags;
        public nint Data;
        public nint Udata;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Timespec
    {
        public nint TvSec;
        public nint TvNsec;
    }

    [LibraryImport("libSystem.B.dylib", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int fd);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "read", SetLastError = true)]
    internal static partial nint Read(int fd, void* buf, nuint count);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "write", SetLastError = true)]
    internal static partial nint Write(int fd, void* buf, nuint count);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "poll", SetLastError = true)]
    internal static partial int Poll(PollFd* fds, uint nfds, int timeout);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "waitpid", SetLastError = true)]
    internal static partial int WaitPid(int pid, int* status, int options);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "kill", SetLastError = true)]
    internal static partial int Kill(int pid, int sig);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "access", SetLastError = true)]
    internal static partial int Access(byte* pathname, int mode);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "kqueue", SetLastError = true)]
    internal static partial int KQueue();

    [LibraryImport("libSystem.B.dylib", EntryPoint = "kevent", SetLastError = true)]
    internal static partial int KEventCall(
        int kq,
        KEvent* changelist,
        int nchanges,
        KEvent* eventlist,
        int nevents,
        Timespec* timeout);

    [LibraryImport("libSystem.B.dylib", EntryPoint = "realpath", SetLastError = true)]
    internal static partial byte* RealPath(byte* path, byte* resolvedPath);
}
