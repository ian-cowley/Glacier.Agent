namespace Glacier.Agent.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Sandbox;
using Xunit;

[Collection("ProcessAndTimingSensitive")]
public sealed class MacOsSandboxTests
{
    private readonly OsProcessSandbox _sandbox = new();

    [Fact]
    public void MacOsSandboxPolicy_DisabledIsolationAndNetworkAllowed_ReturnsNull()
    {
        string? profile = MacOsSandboxPolicy.BuildSeatbeltProfile(
            enableNamespaceIsolation: false,
            allowNetwork: true,
            maxProcesses: null,
            canonicalWorkDir: null,
            canonicalReadablePaths: null,
            canonicalWritablePaths: null,
            canonicalRuntimeReadPaths: null);

        Assert.Null(profile);
        Assert.Equal(
            "macOS:fork(no-seatbelt)+setpgid+rlimit(core)",
            MacOsSandboxPolicy.FormatIsolationMechanism(false, true, false, null));
    }

    [Fact]
    public void MacOsSandboxPolicy_AllowNetworkFalse_DeniesNetwork()
    {
        string? profile = MacOsSandboxPolicy.BuildSeatbeltProfile(
            enableNamespaceIsolation: false,
            allowNetwork: false,
            maxProcesses: null,
            canonicalWorkDir: null,
            canonicalReadablePaths: null,
            canonicalWritablePaths: null,
            canonicalRuntimeReadPaths: null);

        Assert.NotNull(profile);
        Assert.Contains("(deny network*)", profile, StringComparison.Ordinal);
        Assert.DoesNotContain("(deny file-write*)", profile, StringComparison.Ordinal);
        Assert.Equal(
            "macOS:seatbelt(net)+setpgid+rlimit(core)",
            MacOsSandboxPolicy.FormatIsolationMechanism(false, false, false, null));
    }

    [Fact]
    public void MacOsSandboxPolicy_MaxProcessesOne_DeniesFork()
    {
        string? profile = MacOsSandboxPolicy.BuildSeatbeltProfile(
            enableNamespaceIsolation: true,
            allowNetwork: false,
            maxProcesses: 1,
            canonicalWorkDir: "/private/tmp/glacier_work",
            canonicalReadablePaths: null,
            canonicalWritablePaths: null,
            canonicalRuntimeReadPaths: null);

        Assert.NotNull(profile);
        Assert.Contains("(deny process-fork)", profile, StringComparison.Ordinal);
        Assert.Equal(
            "macOS:seatbelt(fs,net,no-fork)+setpgid+rlimit(core)",
            MacOsSandboxPolicy.FormatIsolationMechanism(true, false, false, 1));
    }

    [Fact]
    public void MacOsSandboxPolicy_NamespaceIsolation_RestrictsWritesAndReads_AndKeepsReadablePathsReadOnly()
    {
        string? profile = MacOsSandboxPolicy.BuildSeatbeltProfile(
            enableNamespaceIsolation: true,
            allowNetwork: false,
            maxProcesses: 4,
            canonicalWorkDir: "/private/tmp/glacier_work",
            canonicalReadablePaths: new[] { new MacOsSandboxPathEntry("/private/tmp/glacier_work/ro", true) },
            canonicalWritablePaths: new[] { new MacOsSandboxPathEntry("/private/tmp/glacier_rw/out.txt", false) },
            canonicalRuntimeReadPaths: new[] { new MacOsSandboxPathEntry("/Users/test/.dotnet", true) });

        Assert.NotNull(profile);
        Assert.Contains("(deny network*)", profile, StringComparison.Ordinal);
        Assert.Contains("(deny file-write*)", profile, StringComparison.Ordinal);
        Assert.Contains("(subpath \"/private/tmp/glacier_work\")", profile, StringComparison.Ordinal);
        Assert.Contains("(literal \"/private/tmp/glacier_rw/out.txt\")", profile, StringComparison.Ordinal);

        int allowWriteIdx = profile.IndexOf("(allow file-write*", StringComparison.Ordinal);
        int roDenyWriteIdx = profile.IndexOf("(deny file-write* (subpath \"/private/tmp/glacier_work/ro\"))", StringComparison.Ordinal);
        Assert.True(allowWriteIdx >= 0 && roDenyWriteIdx > allowWriteIdx, "ReadablePaths must be denied write after workdir write allow.");

        Assert.Contains("(deny file-read-data (subpath \"/private/tmp\") (subpath \"/private/var/folders\") (subpath \"/Users\"))", profile, StringComparison.Ordinal);
        Assert.Contains("(subpath \"/Users/test/.dotnet\")", profile, StringComparison.Ordinal);
        Assert.Equal(
            "macOS:seatbelt(fs,net)+setpgid+rlimit(core)+pgrp-limits",
            MacOsSandboxPolicy.FormatIsolationMechanism(true, false, false, 4));
    }

    [Fact]
    public void MacOsSandboxPolicy_EscapesSpecialCharacters_AndRejectsControlChars()
    {
        Assert.Equal(@"a\\b\""c", MacOsSandboxPolicy.EscapeSbplString(@"a\b""c"));
        Assert.Throws<ArgumentException>(() => MacOsSandboxPolicy.EscapeSbplString("/tmp/bad\0path"));
        Assert.Throws<ArgumentException>(() => MacOsSandboxPolicy.EscapeSbplString("/tmp/bad\npath"));
        Assert.Throws<ArgumentException>(() => MacOsSandboxPolicy.EscapeSbplString("/tmp/bad\rpath"));
    }

    [Fact]
    public void MacOsSandboxPolicy_EnsurePgrpUsageExportAvailable_FailsClosedWhenLimitsRequestedWithoutExport()
    {
        Assert.Throws<PlatformNotSupportedException>(() =>
            MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(hasMemoryLimit: true, maxProcesses: null, hasGetPgrpUsageExport: false));
        Assert.Throws<PlatformNotSupportedException>(() =>
            MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(hasMemoryLimit: false, maxProcesses: 4, hasGetPgrpUsageExport: false));

        // MaxProcesses == 1 uses seatbelt (deny process-fork) rather than pgrp polling; no limits also succeed without export.
        MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(hasMemoryLimit: false, maxProcesses: 1, hasGetPgrpUsageExport: false);
        MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(hasMemoryLimit: false, maxProcesses: null, hasGetPgrpUsageExport: false);

        // When export is available, limits are permitted.
        MacOsSandboxPolicy.EnsurePgrpUsageExportAvailable(hasMemoryLimit: true, maxProcesses: 4, hasGetPgrpUsageExport: true);
    }

    [Fact]
    public void MacOsSandboxPolicy_IsForbiddenWorkDir_RejectsSystemAndRootPaths_AllowsTempSubdir()
    {
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/System"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/System/Library"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/usr"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/usr/bin"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/etc"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/private/etc"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/tmp"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/private/tmp"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("/Users"));
        Assert.True(MacOsSandboxPolicy.IsForbiddenWorkDir("relative/path"));

        Assert.False(MacOsSandboxPolicy.IsForbiddenWorkDir("/private/tmp/glacier_sbx_12345"));
        Assert.False(MacOsSandboxPolicy.IsForbiddenWorkDir("/private/var/folders/xx/yy/T/glacier_sbx_12345"));
        Assert.False(MacOsSandboxPolicy.IsForbiddenWorkDir("/Users/dev/project"));
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_ReportsSeatbeltIsolationMechanism()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        SandboxExecutionResult isolated = await _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo macos_ok")
        {
            EnableNamespaceIsolation = true,
            AllowNetwork = false
        });
        Assert.True(isolated.Succeeded, isolated.StandardError);
        Assert.Contains("macos_ok", isolated.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("macOS:seatbelt(fs,net)+setpgid+rlimit(core)", isolated.IsolationMechanism);

        SandboxExecutionResult unisolated = await _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo unisolated_ok")
        {
            EnableNamespaceIsolation = false,
            AllowNetwork = true
        });
        Assert.True(unisolated.Succeeded, unisolated.StandardError);
        Assert.Contains("unisolated_ok", unisolated.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("macOS:fork(no-seatbelt)+setpgid+rlimit(core)", unisolated.IsolationMechanism);
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_AllowNetworkFalse_BlocksLoopbackTcp()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        SandboxExecutionResult blocked = await _sandbox.ExecuteAsync(new SandboxOptions(
            "/usr/bin/python3",
            "-c",
            $"import socket; s=socket.socket(); s.connect(('127.0.0.1', {port})); s.close()")
        {
            AllowNetwork = false,
            Timeout = TimeSpan.FromSeconds(5)
        });

        Assert.Equal("macOS:seatbelt(fs,net)+setpgid+rlimit(core)", blocked.IsolationMechanism);
        Assert.False(blocked.Succeeded);
        Assert.Contains("Operation not permitted", blocked.StandardError, StringComparison.Ordinal);

        SandboxExecutionResult allowed = await _sandbox.ExecuteAsync(new SandboxOptions(
            "/usr/bin/python3",
            "-c",
            $"import socket; s=socket.socket(); s.connect(('127.0.0.1', {port})); s.close(); print('connected_ok')")
        {
            AllowNetwork = true,
            Timeout = TimeSpan.FromSeconds(5)
        });

        Assert.True(allowed.Succeeded, allowed.StandardError);
        Assert.Contains("connected_ok", allowed.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("macOS:seatbelt(fs)+setpgid+rlimit(core)", allowed.IsolationMechanism);
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_FilesystemIsolation_EnforcesWorkDirRoRwAndHostBlocks()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"glacier_mac_sbx_{Guid.NewGuid():N}");
        string workDir = Path.Combine(root, "work");
        string readDir = Path.Combine(root, "ro");
        string writeDir = Path.Combine(root, "rw");
        string blockedDir = Path.Combine(root, "secret_host");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(readDir);
        Directory.CreateDirectory(writeDir);
        Directory.CreateDirectory(blockedDir);

        string readFile = Path.Combine(readDir, "input.txt");
        string writeFile = Path.Combine(writeDir, "out.txt");
        string blockedFile = Path.Combine(blockedDir, "secret.txt");
        await File.WriteAllTextAsync(Path.Combine(workDir, "work.txt"), "work_rw_ok");
        await File.WriteAllTextAsync(readFile, "allowed_ro_content");
        await File.WriteAllTextAsync(blockedFile, "host_secret_must_stay_blocked");

        try
        {
            string script =
                "set -e; " +
                "wd=$(cat work.txt); " +
                "ro=$(cat \"$RO_FILE\"); " +
                "printf '%s|%s' \"$wd\" \"$ro\" > \"$RW_FILE\"; " +
                "if (echo x > \"$RO_DIR/denied.txt\") 2>/dev/null; then echo ROWRITE=ALLOWED; else echo ROWRITE=BLOCKED; fi; " +
                "if (cat \"$BLOCKED_FILE\") >/dev/null 2>&1; then echo HOSTREAD=ALLOWED; else echo HOSTREAD=BLOCKED; fi; " +
                "if (echo x > \"$BLOCKED_DIR/denied.txt\") 2>/dev/null; then echo HOSTWRITE=ALLOWED; else echo HOSTWRITE=BLOCKED; fi";

            SandboxExecutionResult result = await _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", script)
            {
                WorkingDirectory = workDir,
                ReadablePaths = new[] { readDir },
                WritablePaths = new[] { writeDir },
                AllowNetwork = false,
                EnableNamespaceIsolation = true,
                EnvironmentVariables = new Dictionary<string, string>
                {
                    ["RO_FILE"] = readFile,
                    ["RO_DIR"] = readDir,
                    ["RW_FILE"] = writeFile,
                    ["BLOCKED_FILE"] = blockedFile,
                    ["BLOCKED_DIR"] = blockedDir
                },
                Timeout = TimeSpan.FromSeconds(10)
            });

            Assert.True(result.Succeeded, $"Exit={result.ExitCode} Out={result.StandardOutput} Err={result.StandardError}");
            Assert.Contains("ROWRITE=BLOCKED", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("HOSTREAD=BLOCKED", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("HOSTWRITE=BLOCKED", result.StandardOutput, StringComparison.Ordinal);
            Assert.Equal("work_rw_ok|allowed_ro_content", await File.ReadAllTextAsync(writeFile));
            Assert.False(File.Exists(Path.Combine(readDir, "denied.txt")));
            Assert.False(File.Exists(Path.Combine(blockedDir, "denied.txt")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_MaxProcessesOne_BlocksChildFork()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        SandboxExecutionResult result = await _sandbox.ExecuteAsync(new SandboxOptions(
            "/usr/bin/python3",
            "-c",
            "import subprocess; subprocess.check_call(['/usr/bin/true'])")
        {
            MaxProcesses = 1,
            AllowNetwork = false,
            EnableNamespaceIsolation = true,
            Timeout = TimeSpan.FromSeconds(5)
        });

        Assert.False(result.Succeeded);
        Assert.Equal("macOS:seatbelt(fs,net,no-fork)+setpgid+rlimit(core)", result.IsolationMechanism);
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_MemoryLimit_EnforcesPhysicalFootprintCap()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        SandboxExecutionResult okResult = await _sandbox.ExecuteAsync(new SandboxOptions(
            "/usr/bin/python3",
            "-c",
            "print('mem_ok')")
        {
            MemoryLimitBytes = 256L * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(10)
        });
        Assert.True(okResult.Succeeded, okResult.StandardError);
        Assert.Contains("pgrp-limits", okResult.IsolationMechanism, StringComparison.Ordinal);

        SandboxExecutionResult oomResult = await _sandbox.ExecuteAsync(new SandboxOptions(
            "/usr/bin/python3",
            "-c",
            "import time; b = bytearray(96 * 1024 * 1024); b[0] = 1; b[-1] = 1; time.sleep(2); print('survived')")
        {
            MemoryLimitBytes = 32L * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(10)
        });

        Assert.False(oomResult.Succeeded);
        Assert.DoesNotContain("survived", oomResult.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Memory limit exceeded", oomResult.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_ForbiddenWorkingDirectory_AndNullChars_ThrowArgumentException()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo ok")
            {
                WorkingDirectory = "/etc",
                EnableNamespaceIsolation = true
            }).AsTask());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo\0evil")).AsTask());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo ok")
            {
                EnvironmentVariables = new Dictionary<string, string> { ["BAD=KEY"] = "val" }
            }).AsTask());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", "echo ok")
            {
                EnvironmentVariables = new Dictionary<string, string> { ["GOOD_KEY"] = "bad\0val" }
            }).AsTask());
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_DotnetVersion_RunsUnderSeatbeltIsolation()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        SandboxExecutionResult result = await _sandbox.ExecuteAsync(new SandboxOptions("dotnet", "--version")
        {
            AllowNetwork = false,
            EnableNamespaceIsolation = true,
            MemoryLimitBytes = 512L * 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(15)
        });

        Assert.True(result.Succeeded, $"Exit={result.ExitCode} Err={result.StandardError}");
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput));
    }

    [Fact]
    public async Task ExecuteAsync_MacOs_ConcurrentExecutions_AreIsolatedAndClean()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var tasks = new Task<SandboxExecutionResult>[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            int idx = i;
            tasks[i] = _sandbox.ExecuteAsync(new SandboxOptions("/bin/sh", "-c", $"echo worker_{idx}")
            {
                AllowNetwork = false,
                EnableNamespaceIsolation = true,
                Timeout = TimeSpan.FromSeconds(10)
            }).AsTask();
        }

        SandboxExecutionResult[] results = await Task.WhenAll(tasks);
        for (int i = 0; i < results.Length; i++)
        {
            Assert.True(results[i].Succeeded, results[i].StandardError);
            Assert.Contains($"worker_{i}", results[i].StandardOutput, StringComparison.Ordinal);
        }
    }
}
