namespace Glacier.Agent.Sandbox;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal readonly record struct MacOsSandboxPathEntry(string Path, bool IsDirectory);

internal static class MacOsSandboxPolicy
{
    private static readonly string[] s_exactForbiddenWorkDirs =
    [
        "/",
        "/bin",
        "/dev",
        "/etc",
        "/Library",
        "/private",
        "/private/etc",
        "/private/tmp",
        "/private/var",
        "/sbin",
        "/System",
        "/tmp",
        "/Users",
        "/usr",
        "/var",
        "/Volumes"
    ];

    private static readonly string[] s_forbiddenWorkDirPrefixes =
    [
        "/bin",
        "/dev",
        "/etc",
        "/private/etc",
        "/sbin",
        "/System",
        "/usr"
    ];

    internal static bool IsPathPrefix(string prefix, string path)
    {
        if (string.IsNullOrEmpty(prefix) || string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        return path.Length == prefix.Length || path[prefix.Length] == '/';
    }

    internal static bool IsForbiddenWorkDir(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath) || canonicalPath[0] != '/')
        {
            return true;
        }

        string trimmed = canonicalPath.Length > 1 ? canonicalPath.TrimEnd('/') : canonicalPath;
        for (int i = 0; i < s_exactForbiddenWorkDirs.Length; i++)
        {
            if (string.Equals(trimmed, s_exactForbiddenWorkDirs[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        for (int i = 0; i < s_forbiddenWorkDirPrefixes.Length; i++)
        {
            if (IsPathPrefix(s_forbiddenWorkDirPrefixes[i], trimmed))
            {
                return true;
            }
        }

        return false;
    }

    internal static string EscapeSbplString(string value)
    {
        if (value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("Sandbox path must not contain NUL or newline characters.", nameof(value));
        }

        var sb = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' || c == '"')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    internal static string? BuildSeatbeltProfile(
        bool enableNamespaceIsolation,
        bool allowNetwork,
        int? maxProcesses,
        string? canonicalWorkDir,
        IReadOnlyList<MacOsSandboxPathEntry>? canonicalReadablePaths,
        IReadOnlyList<MacOsSandboxPathEntry>? canonicalWritablePaths,
        IReadOnlyList<MacOsSandboxPathEntry>? canonicalRuntimeReadPaths)
    {
        bool blockFork = maxProcesses == 1;
        if (!enableNamespaceIsolation && allowNetwork && !blockFork)
        {
            return null;
        }

        var sb = new StringBuilder(512);
        sb.Append("(version 1)(allow default)");

        if (!allowNetwork)
        {
            sb.Append("(deny network*)");
        }

        if (blockFork)
        {
            sb.Append("(deny process-fork)");
        }

        if (enableNamespaceIsolation)
        {
            // Restrict file writes strictly to standard pseudo-devices, working dir, and explicit WritablePaths.
            sb.Append("(deny file-write*)");
            sb.Append("(allow file-write* (literal \"/dev/null\") (literal \"/dev/zero\") (literal \"/dev/dtracehelper\")");
            if (!string.IsNullOrEmpty(canonicalWorkDir) && !IsForbiddenWorkDir(canonicalWorkDir))
            {
                sb.Append(" (subpath \"").Append(EscapeSbplString(canonicalWorkDir)).Append("\")");
            }
            AppendPathPredicates(sb, canonicalWritablePaths);
            sb.Append(')');

            // Explicitly keep ReadablePaths read-only even if nested beneath WorkingDirectory or WritablePaths.
            if (canonicalReadablePaths != null && canonicalReadablePaths.Count > 0)
            {
                sb.Append("(deny file-write*");
                AppendPathPredicates(sb, canonicalReadablePaths);
                sb.Append(')');
            }

            // Deny reading arbitrary user/temp file contents outside allowlisted runtime/work/ro/rw paths.
            sb.Append("(deny file-read-data (subpath \"/private/tmp\") (subpath \"/private/var/folders\") (subpath \"/Users\"))");

            bool hasReadAllows =
                (!string.IsNullOrEmpty(canonicalWorkDir) && !IsForbiddenWorkDir(canonicalWorkDir)) ||
                (canonicalReadablePaths != null && canonicalReadablePaths.Count > 0) ||
                (canonicalWritablePaths != null && canonicalWritablePaths.Count > 0) ||
                (canonicalRuntimeReadPaths != null && canonicalRuntimeReadPaths.Count > 0);

            if (hasReadAllows)
            {
                sb.Append("(allow file-read-data");
                if (!string.IsNullOrEmpty(canonicalWorkDir) && !IsForbiddenWorkDir(canonicalWorkDir))
                {
                    sb.Append(" (subpath \"").Append(EscapeSbplString(canonicalWorkDir)).Append("\")");
                }
                AppendPathPredicates(sb, canonicalReadablePaths);
                AppendPathPredicates(sb, canonicalWritablePaths);
                AppendPathPredicates(sb, canonicalRuntimeReadPaths);
                sb.Append(')');
            }
        }

        return sb.ToString();
    }

    private static void AppendPathPredicates(StringBuilder sb, IReadOnlyList<MacOsSandboxPathEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
        {
            return;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            MacOsSandboxPathEntry entry = entries[i];
            if (string.IsNullOrEmpty(entry.Path))
            {
                continue;
            }
            sb.Append(entry.IsDirectory ? " (subpath \"" : " (literal \"")
              .Append(EscapeSbplString(entry.Path))
              .Append("\")");
        }
    }

    internal static string FormatIsolationMechanism(
        bool enableNamespaceIsolation,
        bool allowNetwork,
        bool hasMemoryLimit,
        int? maxProcesses)
    {
        bool seatbeltActive = enableNamespaceIsolation || !allowNetwork || maxProcesses == 1;
        string mechanism;
        if (seatbeltActive)
        {
            var caps = new List<string>(3);
            if (enableNamespaceIsolation) caps.Add("fs");
            if (!allowNetwork) caps.Add("net");
            if (maxProcesses == 1) caps.Add("no-fork");
            mechanism = $"macOS:seatbelt({string.Join(',', caps)})+setpgid+rlimit(core)";
        }
        else
        {
            mechanism = "macOS:fork(no-seatbelt)+setpgid+rlimit(core)";
        }

        if (hasMemoryLimit || maxProcesses is > 1)
        {
            mechanism += "+pgrp-limits";
        }

        return mechanism;
    }

    internal static void EnsurePgrpUsageExportAvailable(
        bool hasMemoryLimit,
        int? maxProcesses,
        bool hasGetPgrpUsageExport)
    {
        if ((hasMemoryLimit || maxProcesses is > 1) && !hasGetPgrpUsageExport)
        {
            throw new PlatformNotSupportedException(
                "macOS native sandbox library (libglacier_sandbox.dylib) is missing required export 'glacier_macos_get_pgrp_usage' required to enforce MemoryLimitBytes or MaxProcesses > 1.");
        }
    }
}

[SupportedOSPlatform("macos")]
internal static unsafe class MacOsSandboxBackend
{
    private const int MaxCapturedOutputBytes = 4 * 1024 * 1024;
    private const int MaxLimitPollIntervalMs = 2;

    private static readonly delegate* unmanaged[Cdecl]<
        MacOsNativeMethods.GlacierMacOsSpawnArgs*,
        MacOsNativeMethods.GlacierMacOsSpawnResult*,
        int> s_nativeSpawn;

    private static readonly delegate* unmanaged[Cdecl]<
        int,
        ulong*,
        int*,
        int> s_nativeGetPgrpUsage;

    private static readonly delegate* unmanaged[Cdecl]<
        int*,
        int,
        int> s_nativePipeCloexec;

    private static readonly delegate* unmanaged[Cdecl]<
        int,
        int> s_nativeSetNonblock;

    private static readonly delegate* unmanaged[Cdecl]<
        byte*,
        int> s_nativeOpenReadOnlyCloexec;

    private static readonly string[] s_safeEnvironmentAllowlist =
    [
        "PATH",
        "LANG",
        "LC_ALL",
        "LC_CTYPE",
        "TERM",
        "TMPDIR",
        "TZ",
        "HOME",
        "DOTNET_ROOT",
        "DYLD_LIBRARY_PATH"
    ];

    static MacOsSandboxBackend()
    {
        LoadNativeExports(
            out s_nativeSpawn,
            out s_nativeGetPgrpUsage,
            out s_nativePipeCloexec,
            out s_nativeSetNonblock,
            out s_nativeOpenReadOnlyCloexec);
    }

    private static void LoadNativeExports(
        out delegate* unmanaged[Cdecl]<MacOsNativeMethods.GlacierMacOsSpawnArgs*, MacOsNativeMethods.GlacierMacOsSpawnResult*, int> spawnFn,
        out delegate* unmanaged[Cdecl]<int, ulong*, int*, int> usageFn,
        out delegate* unmanaged[Cdecl]<int*, int, int> pipeFn,
        out delegate* unmanaged[Cdecl]<int, int> nonblockFn,
        out delegate* unmanaged[Cdecl]<byte*, int> openRoFn)
    {
        spawnFn = null;
        usageFn = null;
        pipeFn = null;
        nonblockFn = null;
        openRoFn = null;

        nint handle = 0;
        if (!NativeLibrary.TryLoad(
                "glacier_sandbox",
                typeof(MacOsSandboxBackend).Assembly,
                DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories,
                out handle))
        {
            string? rid = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "osx-arm64",
                Architecture.X64 => "osx-x64",
                _ => null
            };

            string[] probeDirs =
            [
                AppContext.BaseDirectory,
                Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty
            ];

            for (int i = 0; i < probeDirs.Length && handle == 0; i++)
            {
                string dir = probeDirs[i];
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }

                if (rid != null)
                {
                    string ridPath = Path.Combine(dir, "runtimes", rid, "native", "libglacier_sandbox.dylib");
                    if (File.Exists(ridPath) && NativeLibrary.TryLoad(ridPath, out nint ridHandle))
                    {
                        handle = ridHandle;
                        break;
                    }
                }

                string flatPath = Path.Combine(dir, "libglacier_sandbox.dylib");
                if (File.Exists(flatPath) && NativeLibrary.TryLoad(flatPath, out nint flatHandle))
                {
                    handle = flatHandle;
                    break;
                }
            }
        }

        if (handle != 0)
        {
            if (NativeLibrary.TryGetExport(handle, "glacier_macos_sandbox_spawn", out nint spawnPtr))
            {
                spawnFn = (delegate* unmanaged[Cdecl]<MacOsNativeMethods.GlacierMacOsSpawnArgs*, MacOsNativeMethods.GlacierMacOsSpawnResult*, int>)spawnPtr;
            }
            if (NativeLibrary.TryGetExport(handle, "glacier_macos_get_pgrp_usage", out nint usagePtr))
            {
                usageFn = (delegate* unmanaged[Cdecl]<int, ulong*, int*, int>)usagePtr;
            }
            if (NativeLibrary.TryGetExport(handle, "glacier_macos_pipe_cloexec", out nint pipePtr))
            {
                pipeFn = (delegate* unmanaged[Cdecl]<int*, int, int>)pipePtr;
            }
            if (NativeLibrary.TryGetExport(handle, "glacier_macos_set_nonblock", out nint nbPtr))
            {
                nonblockFn = (delegate* unmanaged[Cdecl]<int, int>)nbPtr;
            }
            if (NativeLibrary.TryGetExport(handle, "glacier_macos_open_readonly_cloexec", out nint openPtr))
            {
                openRoFn = (delegate* unmanaged[Cdecl]<byte*, int>)openPtr;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ValueTask<SandboxExecutionResult> ExecuteAsync(SandboxOptions options, CancellationToken ct)
    {
        return new ValueTask<SandboxExecutionResult>(ExecuteCoreAsync(options, ct));
    }

    private static async Task<SandboxExecutionResult> ExecuteCoreAsync(SandboxOptions options, CancellationToken ct)
    {
        Task? pendingStdinTask = null;
        try
        {
            return await Task.Run(() => ExecuteCore(options, ct, out pendingStdinTask), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (pendingStdinTask != null)
            {
                await pendingStdinTask.ConfigureAwait(false);
            }
        }
    }

    private static SandboxExecutionResult ExecuteCore(SandboxOptions options, CancellationToken ct, out Task? pendingStdinTask)
    {
        pendingStdinTask = null;

        if (s_nativeSpawn == null || s_nativePipeCloexec == null || s_nativeSetNonblock == null || s_nativeOpenReadOnlyCloexec == null)
        {
            throw new PlatformNotSupportedException(
                "macOS native sandbox library (libglacier_sandbox.dylib) could not be loaded or is missing required exports.");
        }

        MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(
            options.MemoryLimitBytes.HasValue,
            options.MaxProcesses,
            s_nativeGetPgrpUsage != null);

        ValidateInputs(options);

        var totalSw = Stopwatch.StartNew();
        var startupSw = Stopwatch.StartNew();

        string resolvedExe = ResolveExecutablePath(options.ExecutablePath, options.EnvironmentVariables);
        string? effectiveWorkDir = null;
        string? canonicalWorkDir = null;
        if (!string.IsNullOrEmpty(options.WorkingDirectory))
        {
            canonicalWorkDir = CanonicalizePath(options.WorkingDirectory);
            if (options.EnableNamespaceIsolation && MacOsSandboxPolicy.IsForbiddenWorkDir(canonicalWorkDir))
            {
                throw new ArgumentException(
                    $"WorkingDirectory '{options.WorkingDirectory}' (canonical '{canonicalWorkDir}') is a forbidden system/root path under sandbox isolation.",
                    nameof(options));
            }
            effectiveWorkDir = canonicalWorkDir;
        }
        else if (options.EnableNamespaceIsolation)
        {
            // Prevent child getcwd() from touching unallowlisted /Users directories when no WorkingDirectory is provided.
            effectiveWorkDir = "/";
        }

        List<MacOsSandboxPathEntry>? roEntries = CanonicalizeEntries(options.ReadablePaths);
        List<MacOsSandboxPathEntry>? rwEntries = CanonicalizeEntries(options.WritablePaths);
        List<MacOsSandboxPathEntry>? runtimeReadEntries = options.EnableNamespaceIsolation
            ? BuildRuntimeReadEntries(resolvedExe, options.EnvironmentVariables)
            : null;

        string? seatbeltProfile = MacOsSandboxPolicy.BuildSeatbeltProfile(
            options.EnableNamespaceIsolation,
            options.AllowNetwork,
            options.MaxProcesses,
            canonicalWorkDir,
            roEntries,
            rwEntries,
            runtimeReadEntries);

        string isolationMechanism = MacOsSandboxPolicy.FormatIsolationMechanism(
            options.EnableNamespaceIsolation,
            options.AllowNetwork,
            options.MemoryLimitBytes.HasValue,
            options.MaxProcesses);

        using var pool = new UnmanagedPool();
        byte* exePtr = pool.AllocUtf8(resolvedExe);
        byte** argvPtr = BuildArgv(pool, resolvedExe, options.Arguments);
        byte** envpPtr = BuildEnvp(pool, options.EnvironmentVariables);
        byte* workDirPtr = string.IsNullOrEmpty(effectiveWorkDir) ? null : pool.AllocUtf8(effectiveWorkDir);
        byte* profilePtr = string.IsNullOrEmpty(seatbeltProfile) ? null : pool.AllocUtf8(seatbeltProfile);
        byte* devNullPathPtr = pool.AllocUtf8("/dev/null");

        int syncReadFd = -1, syncWriteFd = -1;
        int errReadFd = -1, errWriteFd = -1;
        int outReadFd = -1, outWriteFd = -1;
        int errOutReadFd = -1, errOutWriteFd = -1;
        int inReadFd = -1, inWriteFd = -1;
        int cancelReadFd = -1, cancelWriteFd = -1;
        int devNullFd = -1;
        int kq = -1;
        int childPid = -1;
        bool childReaped = false;
        Task? stdinTask = null;
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenRegistration ctReg = default;

        try
        {
            CreateCloexecPipePair(out syncReadFd, out syncWriteFd, nonBlock: false);
            CreateCloexecPipePair(out errReadFd, out errWriteFd, nonBlock: false);
            CreateCloexecPipePair(out outReadFd, out outWriteFd, nonBlock: false);
            CreateCloexecPipePair(out errOutReadFd, out errOutWriteFd, nonBlock: false);
            CreateCloexecPipePair(out cancelReadFd, out cancelWriteFd, nonBlock: true);

            if (options.StandardInput != null)
            {
                CreateCloexecPipePair(out inReadFd, out inWriteFd, nonBlock: false);
            }
            else
            {
                devNullFd = s_nativeOpenReadOnlyCloexec(devNullPathPtr);
                if (devNullFd < 0)
                {
                    throw new Win32Exception(-devNullFd, "open(/dev/null) failed.");
                }
            }

            timeoutCts = options.Timeout > TimeSpan.Zero
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (timeoutCts != null)
            {
                timeoutCts.CancelAfter(options.Timeout);
            }

            CancellationToken effectiveCt = timeoutCts?.Token ?? ct;
            int capturedCancelWriteFd = cancelWriteFd;
            ctReg = effectiveCt.Register(() =>
            {
                byte b = 1;
                _ = MacOsNativeMethods.Write(capturedCancelWriteFd, &b, 1);
            });

            if (effectiveCt.IsCancellationRequested)
            {
                byte b = 1;
                _ = MacOsNativeMethods.Write(capturedCancelWriteFd, &b, 1);
            }

            int childInFd = options.StandardInput != null ? inReadFd : devNullFd;
            var spawnArgs = new MacOsNativeMethods.GlacierMacOsSpawnArgs
            {
                ExePath = exePtr,
                Argv = argvPtr,
                Envp = envpPtr,
                WorkDir = workDirPtr,
                SeatbeltProfile = profilePtr,
                SyncReadFd = syncReadFd,
                SyncWriteFd = syncWriteFd,
                ErrReadFd = errReadFd,
                ErrWriteFd = errWriteFd,
                InReadFd = childInFd,
                InWriteFd = inWriteFd,
                OutReadFd = outReadFd,
                OutWriteFd = outWriteFd,
                ErrOutReadFd = errOutReadFd,
                ErrOutWriteFd = errOutWriteFd
            };

            MacOsNativeMethods.GlacierMacOsSpawnResult spawnResult;
            int spawnRc = s_nativeSpawn(&spawnArgs, &spawnResult);
            childPid = spawnResult.ChildPid;

            if (spawnRc < 0)
            {
                throw new Win32Exception(
                    spawnResult.ErrNo,
                    $"glacier_macos_sandbox_spawn failed (stage {spawnResult.Stage}) with errno {spawnResult.ErrNo}.");
            }

            // Close child-owned pipe ends in parent immediately.
            CloseAndReset(ref syncReadFd);
            CloseAndReset(ref errWriteFd);
            CloseAndReset(ref outWriteFd);
            CloseAndReset(ref errOutWriteFd);
            CloseAndReset(ref inReadFd);
            CloseAndReset(ref devNullFd);

            byte goByte = 1;
            WriteExact(syncWriteFd, &goByte, 1);
            CloseAndReset(ref syncWriteFd);

            SetNonBlocking(errReadFd);
            bool startupReadCompleted = TryReadStartupErrorBounded(
                errReadFd,
                cancelReadFd,
                totalSw,
                options.Timeout,
                effectiveCt,
                out int errBytes,
                out int childErrno,
                out int childStage);
            CloseAndReset(ref errReadFd);

            if (!startupReadCompleted)
            {
                KillProcessGroup(childPid);
                ReapChild(childPid, out _);
                childReaped = true;

                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                return new SandboxExecutionResult
                {
                    ExitCode = -1,
                    StandardOutput = string.Empty,
                    StandardError = string.Empty,
                    StartupLatency = startupSw.Elapsed,
                    TotalDuration = totalSw.Elapsed,
                    TimedOut = true,
                    IsolationMechanism = isolationMechanism
                };
            }

            if (errBytes > 0)
            {
                ReapChild(childPid, out _);
                childReaped = true;
                string stageName = childStage switch
                {
                    MacOsNativeMethods.GLACIER_MACOS_STAGE_DUP => "dup",
                    MacOsNativeMethods.GLACIER_MACOS_STAGE_CHDIR => "chdir",
                    MacOsNativeMethods.GLACIER_MACOS_STAGE_RLIMIT => "rlimit",
                    MacOsNativeMethods.GLACIER_MACOS_STAGE_SANDBOX_INIT => "sandbox_init",
                    MacOsNativeMethods.GLACIER_MACOS_STAGE_EXECVE => "execve",
                    _ => "unknown"
                };
                throw new Win32Exception(childErrno, $"Child process {stageName} failed for '{options.ExecutablePath}' (errno {childErrno}).");
            }

            TimeSpan startupLatency = startupSw.Elapsed;

            SetNonBlocking(outReadFd);
            SetNonBlocking(errOutReadFd);

            if (options.StandardInput != null && inWriteFd >= 0)
            {
                int capturedInWriteFd = inWriteFd;
                inWriteFd = -1;
                byte[] inputBytes = Encoding.UTF8.GetBytes(options.StandardInput);
                stdinTask = Task.Run(() => WriteStdinAndClose(capturedInWriteFd, inputBytes));
            }

            kq = MacOsNativeMethods.KQueue();
            bool useKQueue = kq >= 0;
            if (useKQueue)
            {
                MacOsNativeMethods.KEvent* regs = stackalloc MacOsNativeMethods.KEvent[4];
                regs[0] = MakeReadEvent(outReadFd);
                regs[1] = MakeReadEvent(errOutReadFd);
                regs[2] = MakeReadEvent(cancelReadFd);
                regs[3] = new MacOsNativeMethods.KEvent
                {
                    Ident = (nuint)childPid,
                    Filter = MacOsNativeMethods.EVFILT_PROC,
                    Flags = (ushort)(MacOsNativeMethods.EV_ADD | MacOsNativeMethods.EV_ONESHOT),
                    Fflags = MacOsNativeMethods.NOTE_EXIT
                };
                int regRes = MacOsNativeMethods.KEventCall(kq, regs, 4, null, 0, null);
                if (regRes < 0)
                {
                    CloseAndReset(ref kq);
                    useKQueue = false;
                }
            }

            bool monitorLimits = s_nativeGetPgrpUsage != null &&
                                 (options.MemoryLimitBytes.HasValue || options.MaxProcesses is > 1);
            string? limitViolation = null;

            using var stdoutStream = new MemoryStream();
            using var stderrStream = new MemoryStream();
            bool outOpen = true;
            bool errOpen = true;
            bool outTruncated = false;
            bool errTruncated = false;
            bool exited = false;
            bool timedOut = false;
            int waitStatus = 0;

            byte[] readScratch = new byte[8192];
            MacOsNativeMethods.KEvent* events = stackalloc MacOsNativeMethods.KEvent[4];
            MacOsNativeMethods.PollFd* pollFds = stackalloc MacOsNativeMethods.PollFd[3];

            fixed (byte* pScratch = readScratch)
            {
                while (outOpen || errOpen || !exited)
                {
                    if (effectiveCt.IsCancellationRequested)
                    {
                        KillProcessGroup(childPid);
                        timedOut = !ct.IsCancellationRequested;
                        break;
                    }

                    if (monitorLimits && !exited)
                    {
                        if (CheckResourceLimits(childPid, options, out limitViolation))
                        {
                            KillProcessGroup(childPid);
                            break;
                        }
                    }

                    bool hasTimeout = options.Timeout > TimeSpan.Zero;
                    int timeoutMs = ComputeRemainingTimeoutMs(totalSw, options.Timeout);
                    if (monitorLimits)
                    {
                        timeoutMs = timeoutMs < 0 ? MaxLimitPollIntervalMs : Math.Min(timeoutMs, MaxLimitPollIntervalMs);
                    }

                    if (useKQueue)
                    {
                        MacOsNativeMethods.Timespec ts;
                        MacOsNativeMethods.Timespec* tsPtr = null;
                        if (timeoutMs >= 0)
                        {
                            ts.TvSec = timeoutMs / 1000;
                            ts.TvNsec = (timeoutMs % 1000) * 1_000_000;
                            tsPtr = &ts;
                        }

                        int nev = MacOsNativeMethods.KEventCall(kq, null, 0, events, 4, tsPtr);
                        if (nev < 0)
                        {
                            int kqErr = Marshal.GetLastPInvokeError();
                            if (kqErr == MacOsNativeMethods.EINTR)
                            {
                                continue;
                            }
                            throw new Win32Exception(kqErr, "kevent() failed.");
                        }

                        if (nev == 0)
                        {
                            if (hasTimeout && totalSw.Elapsed >= options.Timeout)
                            {
                                KillProcessGroup(childPid);
                                timedOut = !ct.IsCancellationRequested;
                                break;
                            }
                            continue;
                        }

                        bool cancelSignaled = false;
                        for (int i = 0; i < nev; i++)
                        {
                            if (events[i].Filter == MacOsNativeMethods.EVFILT_READ)
                            {
                                int fd = (int)events[i].Ident;
                                if (fd == cancelReadFd)
                                {
                                    cancelSignaled = true;
                                }
                                else if (fd == outReadFd && outOpen)
                                {
                                    outOpen = DrainNonBlocking(outReadFd, stdoutStream, pScratch, readScratch.Length, ref outTruncated);
                                }
                                else if (fd == errOutReadFd && errOpen)
                                {
                                    errOpen = DrainNonBlocking(errOutReadFd, stderrStream, pScratch, readScratch.Length, ref errTruncated);
                                }
                            }
                            else if (events[i].Filter == MacOsNativeMethods.EVFILT_PROC && (int)events[i].Ident == childPid)
                            {
                                int wp = MacOsNativeMethods.WaitPid(childPid, &waitStatus, MacOsNativeMethods.WNOHANG);
                                if (wp > 0)
                                {
                                    exited = true;
                                    childReaped = true;
                                }
                            }
                        }

                        if (cancelSignaled || effectiveCt.IsCancellationRequested)
                        {
                            KillProcessGroup(childPid);
                            timedOut = !ct.IsCancellationRequested;
                            break;
                        }
                    }
                    else
                    {
                        if (!exited)
                        {
                            int wpPre = MacOsNativeMethods.WaitPid(childPid, &waitStatus, MacOsNativeMethods.WNOHANG);
                            if (wpPre > 0)
                            {
                                exited = true;
                                childReaped = true;
                                continue;
                            }
                            const int fallbackPollMs = 5;
                            timeoutMs = timeoutMs < 0 ? fallbackPollMs : Math.Min(timeoutMs, fallbackPollMs);
                        }

                        int nfds = 0;
                        int outIdx = -1, errIdx = -1, cancelIdx = -1;
                        if (outOpen)
                        {
                            outIdx = nfds;
                            pollFds[nfds++] = new MacOsNativeMethods.PollFd { Fd = outReadFd, Events = MacOsNativeMethods.POLLIN };
                        }
                        if (errOpen)
                        {
                            errIdx = nfds;
                            pollFds[nfds++] = new MacOsNativeMethods.PollFd { Fd = errOutReadFd, Events = MacOsNativeMethods.POLLIN };
                        }
                        cancelIdx = nfds;
                        pollFds[nfds++] = new MacOsNativeMethods.PollFd { Fd = cancelReadFd, Events = MacOsNativeMethods.POLLIN };

                        int pollRes = MacOsNativeMethods.Poll(pollFds, (uint)nfds, timeoutMs);
                        if (pollRes < 0)
                        {
                            int pollErr = Marshal.GetLastPInvokeError();
                            if (pollErr == MacOsNativeMethods.EINTR)
                            {
                                continue;
                            }
                            throw new Win32Exception(pollErr, "poll() failed.");
                        }

                        bool cancelSignaled = (pollFds[cancelIdx].Revents & MacOsNativeMethods.POLLIN) != 0 || effectiveCt.IsCancellationRequested;
                        if (cancelSignaled || (pollRes == 0 && hasTimeout && totalSw.Elapsed >= options.Timeout))
                        {
                            KillProcessGroup(childPid);
                            timedOut = !ct.IsCancellationRequested;
                            break;
                        }

                        if (outIdx >= 0 && pollFds[outIdx].Revents != 0)
                        {
                            outOpen = DrainNonBlocking(outReadFd, stdoutStream, pScratch, readScratch.Length, ref outTruncated);
                        }
                        if (errIdx >= 0 && pollFds[errIdx].Revents != 0)
                        {
                            errOpen = DrainNonBlocking(errOutReadFd, stderrStream, pScratch, readScratch.Length, ref errTruncated);
                        }
                        if (!exited)
                        {
                            int wp = MacOsNativeMethods.WaitPid(childPid, &waitStatus, MacOsNativeMethods.WNOHANG);
                            if (wp > 0)
                            {
                                exited = true;
                                childReaped = true;
                            }
                        }
                    }
                }

                if (!childReaped)
                {
                    ReapChild(childPid, out waitStatus);
                    childReaped = true;
                }

                if (outOpen)
                {
                    _ = DrainNonBlocking(outReadFd, stdoutStream, pScratch, readScratch.Length, ref outTruncated);
                }
                if (errOpen)
                {
                    _ = DrainNonBlocking(errOutReadFd, stderrStream, pScratch, readScratch.Length, ref errTruncated);
                }
            }

            pendingStdinTask = stdinTask;

            if (!timedOut && limitViolation == null && ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            int exitCode = timedOut ? -1 : DecodeWaitStatus(waitStatus);

            string stdOut = Encoding.UTF8.GetString(stdoutStream.GetBuffer(), 0, (int)stdoutStream.Length);
            if (outTruncated)
            {
                stdOut += "\n[OUTPUT TRUNCATED]";
            }

            string stdErr = Encoding.UTF8.GetString(stderrStream.GetBuffer(), 0, (int)stderrStream.Length);
            if (errTruncated)
            {
                stdErr += "\n[OUTPUT TRUNCATED]";
            }
            if (limitViolation != null)
            {
                stdErr = string.IsNullOrEmpty(stdErr) ? limitViolation : $"{stdErr}\n{limitViolation}";
                if (exitCode == 0)
                {
                    exitCode = 137;
                }
            }

            return new SandboxExecutionResult
            {
                ExitCode = exitCode,
                StandardOutput = stdOut,
                StandardError = stdErr,
                StartupLatency = startupLatency,
                TotalDuration = totalSw.Elapsed,
                TimedOut = timedOut,
                IsolationMechanism = isolationMechanism
            };
        }
        finally
        {
            ctReg.Dispose();
            timeoutCts?.Dispose();

            if (childPid > 0 && !childReaped)
            {
                KillProcessGroup(childPid);
                ReapChild(childPid, out _);
            }

            CloseAndReset(ref kq);
            CloseAndReset(ref syncReadFd);
            CloseAndReset(ref syncWriteFd);
            CloseAndReset(ref errReadFd);
            CloseAndReset(ref errWriteFd);
            CloseAndReset(ref outReadFd);
            CloseAndReset(ref outWriteFd);
            CloseAndReset(ref errOutReadFd);
            CloseAndReset(ref errOutWriteFd);
            CloseAndReset(ref inReadFd);
            CloseAndReset(ref inWriteFd);
            CloseAndReset(ref cancelReadFd);
            CloseAndReset(ref cancelWriteFd);
            CloseAndReset(ref devNullFd);
        }
    }

    private static bool CheckResourceLimits(int pgid, SandboxOptions options, out string? violation)
    {
        violation = null;
        if (s_nativeGetPgrpUsage == null)
        {
            return false;
        }

        ulong footprintBytes = 0;
        int procCount = 0;
        if (s_nativeGetPgrpUsage(pgid, &footprintBytes, &procCount) != 0)
        {
            return false;
        }

        if (options.MemoryLimitBytes is > 0 && footprintBytes > (ulong)options.MemoryLimitBytes.Value)
        {
            violation = $"[GLACIER_SANDBOX] Memory limit exceeded: {footprintBytes} bytes > {options.MemoryLimitBytes.Value} bytes.";
            return true;
        }

        if (options.MaxProcesses is > 1 && procCount > options.MaxProcesses.Value)
        {
            violation = $"[GLACIER_SANDBOX] Process limit exceeded: {procCount} processes > {options.MaxProcesses.Value}.";
            return true;
        }

        return false;
    }

    private static MacOsNativeMethods.KEvent MakeReadEvent(int fd)
    {
        return new MacOsNativeMethods.KEvent
        {
            Ident = (nuint)fd,
            Filter = MacOsNativeMethods.EVFILT_READ,
            Flags = MacOsNativeMethods.EV_ADD
        };
    }

    private static void ValidateInputs(SandboxOptions options)
    {
        if (options.ExecutablePath.Contains('\0'))
        {
            throw new ArgumentException("Executable path must not contain NUL characters.", nameof(options));
        }

        for (int i = 0; i < options.Arguments.Count; i++)
        {
            string arg = options.Arguments[i] ?? string.Empty;
            if (arg.Contains('\0'))
            {
                throw new ArgumentException($"Argument at index {i} must not contain NUL characters.", nameof(options));
            }
        }

        if (options.EnvironmentVariables != null)
        {
            foreach (KeyValuePair<string, string> kvp in options.EnvironmentVariables)
            {
                if (string.IsNullOrEmpty(kvp.Key) || kvp.Key.Contains('\0') || kvp.Key.Contains('='))
                {
                    throw new ArgumentException($"Invalid environment variable name '{kvp.Key}'.", nameof(options));
                }
                if (kvp.Value != null && kvp.Value.Contains('\0'))
                {
                    throw new ArgumentException($"Environment variable '{kvp.Key}' value must not contain NUL characters.", nameof(options));
                }
            }
        }
    }

    private static string CanonicalizePath(string path)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(path + '\0');
        byte* resolved = stackalloc byte[MacOsNativeMethods.PATH_MAX];
        fixed (byte* pPath = utf8)
        {
            if (MacOsNativeMethods.RealPath(pPath, resolved) != null)
            {
                return Marshal.PtrToStringUTF8((nint)resolved) ?? path;
            }
        }

        string full = Path.GetFullPath(path);
        var missingSegments = new Stack<string>();
        string? current = full;
        while (!string.IsNullOrEmpty(current) && current != "/")
        {
            byte[] probe = Encoding.UTF8.GetBytes(current + '\0');
            fixed (byte* pProbe = probe)
            {
                if (MacOsNativeMethods.RealPath(pProbe, resolved) != null)
                {
                    string baseResolved = Marshal.PtrToStringUTF8((nint)resolved) ?? current;
                    while (missingSegments.Count > 0)
                    {
                        baseResolved = Path.Combine(baseResolved, missingSegments.Pop());
                    }
                    return baseResolved;
                }
            }

            string name = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(name))
            {
                missingSegments.Push(name);
            }
            current = Path.GetDirectoryName(current);
        }

        return full;
    }

    private static List<MacOsSandboxPathEntry>? CanonicalizeEntries(IReadOnlyList<string>? paths)
    {
        if (paths == null || paths.Count == 0)
        {
            return null;
        }

        var list = new List<MacOsSandboxPathEntry>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            string raw = paths[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            string canonical = CanonicalizePath(raw);
            bool isDir = Directory.Exists(canonical);
            list.Add(new MacOsSandboxPathEntry(canonical, isDir));
        }
        return list.Count > 0 ? list : null;
    }

    private static List<MacOsSandboxPathEntry>? BuildRuntimeReadEntries(
        string resolvedExe,
        IReadOnlyDictionary<string, string>? envOverrides)
    {
        var list = new List<MacOsSandboxPathEntry>(3);

        string? exeDir = Path.GetDirectoryName(resolvedExe);
        if (!string.IsNullOrEmpty(exeDir))
        {
            string canonExeDir = CanonicalizePath(exeDir);
            if (IsUserOrTempScopedPath(canonExeDir))
            {
                list.Add(new MacOsSandboxPathEntry(canonExeDir, IsDirectory: true));
            }
        }

        string? dotnetRoot = null;
        if (envOverrides != null && envOverrides.TryGetValue("DOTNET_ROOT", out string? overrideRoot) && !string.IsNullOrEmpty(overrideRoot))
        {
            dotnetRoot = overrideRoot;
        }
        else
        {
            dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        }

        if (!string.IsNullOrEmpty(dotnetRoot) && Directory.Exists(dotnetRoot))
        {
            string canonDotnet = CanonicalizePath(dotnetRoot);
            if (IsUserOrTempScopedPath(canonDotnet))
            {
                list.Add(new MacOsSandboxPathEntry(canonDotnet, IsDirectory: true));
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static bool IsUserOrTempScopedPath(string canonicalPath)
    {
        return MacOsSandboxPolicy.IsPathPrefix("/private/tmp", canonicalPath) ||
               MacOsSandboxPolicy.IsPathPrefix("/private/var/folders", canonicalPath) ||
               MacOsSandboxPolicy.IsPathPrefix("/Users", canonicalPath);
    }

    private static bool TryReadStartupErrorBounded(
        int errReadFd,
        int cancelReadFd,
        Stopwatch totalSw,
        TimeSpan timeout,
        CancellationToken effectiveCt,
        out int errBytes,
        out int childErrno,
        out int childStage)
    {
        int* payload = stackalloc int[2];
        payload[0] = 0;
        payload[1] = 0;
        int total = 0;
        MacOsNativeMethods.PollFd* pollFds = stackalloc MacOsNativeMethods.PollFd[2];

        while (total < 8)
        {
            if (effectiveCt.IsCancellationRequested)
            {
                errBytes = total;
                childErrno = payload[0];
                childStage = payload[1];
                return false;
            }

            pollFds[0] = new MacOsNativeMethods.PollFd { Fd = errReadFd, Events = MacOsNativeMethods.POLLIN };
            pollFds[1] = new MacOsNativeMethods.PollFd { Fd = cancelReadFd, Events = MacOsNativeMethods.POLLIN };

            int timeoutMs = ComputeRemainingTimeoutMs(totalSw, timeout);
            int pollRes = MacOsNativeMethods.Poll(pollFds, 2, timeoutMs);
            if (pollRes < 0)
            {
                int pollErr = Marshal.GetLastPInvokeError();
                if (pollErr == MacOsNativeMethods.EINTR)
                {
                    continue;
                }
                throw new Win32Exception(pollErr, "poll() failed while waiting for child startup.");
            }

            if (pollRes == 0 ||
                (pollFds[1].Revents & (MacOsNativeMethods.POLLIN | MacOsNativeMethods.POLLHUP | MacOsNativeMethods.POLLERR)) != 0 ||
                effectiveCt.IsCancellationRequested)
            {
                errBytes = total;
                childErrno = payload[0];
                childStage = payload[1];
                return false;
            }

            if ((pollFds[0].Revents & (MacOsNativeMethods.POLLIN | MacOsNativeMethods.POLLHUP | MacOsNativeMethods.POLLERR)) != 0)
            {
                bool eof = false;
                while (total < 8)
                {
                    nint r = MacOsNativeMethods.Read(errReadFd, ((byte*)payload) + total, (nuint)(8 - total));
                    if (r == 0)
                    {
                        eof = true;
                        break;
                    }
                    if (r > 0)
                    {
                        total += (int)r;
                        continue;
                    }

                    int readErr = Marshal.GetLastPInvokeError();
                    if (readErr == MacOsNativeMethods.EINTR)
                    {
                        continue;
                    }
                    if (readErr == MacOsNativeMethods.EAGAIN)
                    {
                        break;
                    }
                    eof = true;
                    break;
                }

                if (eof)
                {
                    break;
                }
            }
        }

        errBytes = total;
        childErrno = payload[0];
        childStage = payload[1];
        return true;
    }

    private static int ComputeRemainingTimeoutMs(Stopwatch totalSw, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return -1;
        }

        double remainingMs = (timeout - totalSw.Elapsed).TotalMilliseconds;
        return remainingMs <= 0 ? 0 : Math.Min(int.MaxValue, (int)Math.Ceiling(remainingMs));
    }

    private static string ResolveExecutablePath(string exePath, IReadOnlyDictionary<string, string>? envOverrides)
    {
        if (exePath.Contains('/'))
        {
            return Path.GetFullPath(exePath);
        }

        string? pathVar = null;
        if (envOverrides != null && envOverrides.TryGetValue("PATH", out string? overridePath))
        {
            pathVar = overridePath;
        }
        else
        {
            pathVar = Environment.GetEnvironmentVariable("PATH");
        }

        if (!string.IsNullOrEmpty(pathVar))
        {
            foreach (string dir in pathVar.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir, exePath);
                if (IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }
        }

        return exePath;
    }

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(path + '\0');
        fixed (byte* p = utf8)
        {
            return MacOsNativeMethods.Access(p, MacOsNativeMethods.X_OK) == 0;
        }
    }

    private static byte** BuildArgv(UnmanagedPool pool, string resolvedExe, IReadOnlyList<string> args)
    {
        int count = 1 + args.Count;
        byte** argv = (byte**)pool.AllocBytes((count + 1) * sizeof(byte*));
        argv[0] = pool.AllocUtf8(resolvedExe);
        for (int i = 0; i < args.Count; i++)
        {
            argv[1 + i] = pool.AllocUtf8(args[i] ?? string.Empty);
        }
        argv[count] = null;
        return argv;
    }

    private static byte** BuildEnvp(UnmanagedPool pool, IReadOnlyDictionary<string, string>? overrides)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in s_safeEnvironmentAllowlist)
        {
            string? val = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(val))
            {
                merged[key] = val;
            }
        }

        if (overrides != null)
        {
            foreach (KeyValuePair<string, string> kvp in overrides)
            {
                merged[kvp.Key] = kvp.Value ?? string.Empty;
            }
        }

        byte** envp = (byte**)pool.AllocBytes((merged.Count + 1) * sizeof(byte*));
        int idx = 0;
        foreach (KeyValuePair<string, string> kvp in merged)
        {
            envp[idx++] = pool.AllocUtf8($"{kvp.Key}={kvp.Value}");
        }
        envp[idx] = null;
        return envp;
    }

    private static void CreateCloexecPipePair(out int readFd, out int writeFd, bool nonBlock)
    {
        int* fds = stackalloc int[2];
        int err = s_nativePipeCloexec(fds, nonBlock ? 1 : 0);
        if (err != 0)
        {
            throw new Win32Exception(err, $"glacier_macos_pipe_cloexec() failed with errno {err}.");
        }

        readFd = fds[0];
        writeFd = fds[1];
    }

    private static void SetNonBlocking(int fd)
    {
        int err = s_nativeSetNonblock(fd);
        if (err != 0)
        {
            throw new Win32Exception(err, $"glacier_macos_set_nonblock() failed with errno {err}.");
        }
    }

    private static void WriteExact(int fd, byte* buf, int len)
    {
        int written = 0;
        while (written < len)
        {
            nint w = MacOsNativeMethods.Write(fd, buf + written, (nuint)(len - written));
            if (w < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == MacOsNativeMethods.EINTR)
                {
                    continue;
                }
                if (err == MacOsNativeMethods.EPIPE)
                {
                    return;
                }
                throw new Win32Exception(err, "write() failed.");
            }
            if (w == 0)
            {
                break;
            }
            written += (int)w;
        }
    }

    private static void WriteStdinAndClose(int writeFd, byte[] bytes)
    {
        try
        {
            fixed (byte* p = bytes)
            {
                int offset = 0;
                while (offset < bytes.Length)
                {
                    nint w = MacOsNativeMethods.Write(writeFd, p + offset, (nuint)(bytes.Length - offset));
                    if (w < 0)
                    {
                        int err = Marshal.GetLastPInvokeError();
                        if (err == MacOsNativeMethods.EINTR)
                        {
                            continue;
                        }
                        break;
                    }
                    if (w == 0)
                    {
                        break;
                    }
                    offset += (int)w;
                }
            }
        }
        finally
        {
            _ = MacOsNativeMethods.Close(writeFd);
        }
    }

    private static bool DrainNonBlocking(int fd, MemoryStream dest, byte* scratch, int scratchLen, ref bool truncated)
    {
        while (true)
        {
            nint r = MacOsNativeMethods.Read(fd, scratch, (nuint)scratchLen);
            if (r == 0)
            {
                return false;
            }
            if (r < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == MacOsNativeMethods.EINTR)
                {
                    continue;
                }
                if (err == MacOsNativeMethods.EAGAIN)
                {
                    return true;
                }
                return false;
            }

            if (!truncated)
            {
                int remaining = MaxCapturedOutputBytes - (int)dest.Length;
                if (remaining <= 0)
                {
                    truncated = true;
                }
                else if (r <= remaining)
                {
                    dest.Write(new ReadOnlySpan<byte>(scratch, (int)r));
                }
                else
                {
                    dest.Write(new ReadOnlySpan<byte>(scratch, remaining));
                    truncated = true;
                }
            }
        }
    }

    private static void KillProcessGroup(int childPid)
    {
        _ = MacOsNativeMethods.Kill(-childPid, MacOsNativeMethods.SIGKILL);
        _ = MacOsNativeMethods.Kill(childPid, MacOsNativeMethods.SIGKILL);
    }

    private static void ReapChild(int childPid, out int status)
    {
        int localStatus = 0;
        while (true)
        {
            int wp = MacOsNativeMethods.WaitPid(childPid, &localStatus, 0);
            if (wp >= 0)
            {
                status = localStatus;
                return;
            }

            int err = Marshal.GetLastPInvokeError();
            if (err == MacOsNativeMethods.EINTR)
            {
                continue;
            }

            status = localStatus;
            return;
        }
    }

    private static int DecodeWaitStatus(int waitStatus)
    {
        int sig = waitStatus & 0x7f;
        if (sig == 0)
        {
            return (waitStatus >> 8) & 0xff;
        }
        return 128 + sig;
    }

    private static void CloseAndReset(ref int fd)
    {
        if (fd >= 0)
        {
            _ = MacOsNativeMethods.Close(fd);
            fd = -1;
        }
    }

    private sealed class UnmanagedPool : IDisposable
    {
        private readonly List<nint> _allocs = [];

        public void* AllocBytes(int byteCount)
        {
            void* ptr = NativeMemory.AllocZeroed((nuint)byteCount);
            _allocs.Add((nint)ptr);
            return ptr;
        }

        public byte* AllocUtf8(string value)
        {
            int maxBytes = Encoding.UTF8.GetByteCount(value) + 1;
            byte* ptr = (byte*)AllocBytes(maxBytes);
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), new Span<byte>(ptr, maxBytes - 1));
            ptr[written] = 0;
            return ptr;
        }

        public void Dispose()
        {
            for (int i = 0; i < _allocs.Count; i++)
            {
                NativeMemory.Free((void*)_allocs[i]);
            }
            _allocs.Clear();
        }
    }
}
