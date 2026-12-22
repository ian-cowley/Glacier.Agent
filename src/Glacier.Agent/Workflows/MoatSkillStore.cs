namespace Glacier.Agent.Workflows;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Serialization;

/// <summary>
/// Persistent or in-memory store for compounding MOAT failure-to-skill lessons.
/// </summary>
public interface IMoatSkillStore
{
    ValueTask<IReadOnlyList<MoatSkillLesson>> QueryRelevantAsync(string queryText, int maxResults = 5, CancellationToken ct = default);
    ValueTask RecordLessonAsync(MoatSkillLesson lesson, CancellationToken ct = default);
    ValueTask RecordApplicationOutcomeAsync(string lessonId, bool succeeded, CancellationToken ct = default);
    ValueTask<IReadOnlyList<MoatSkillLesson>> GetAllAsync(CancellationToken ct = default);
}

/// <summary>
/// Thread-safe, zero-reflection in-memory <see cref="IMoatSkillStore"/> with keyword-overlap relevance ranking.
/// </summary>
public sealed class InMemoryMoatSkillStore : IMoatSkillStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, MoatSkillLesson> _lessons = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryMoatSkillStore(IEnumerable<MoatSkillLesson>? seedLessons = null)
    {
        if (seedLessons != null)
        {
            foreach (MoatSkillLesson lesson in seedLessons)
            {
                _lessons[lesson.LessonId] = lesson;
            }
        }
    }

    public ValueTask<IReadOnlyList<MoatSkillLesson>> QueryRelevantAsync(string queryText, int maxResults = 5, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxResults <= 0)
        {
            return ValueTask.FromResult<IReadOnlyList<MoatSkillLesson>>(Array.Empty<MoatSkillLesson>());
        }

        List<string> queryTokens = Tokenize(queryText);

        lock (_lock)
        {
            if (_lessons.Count == 0)
            {
                return ValueTask.FromResult<IReadOnlyList<MoatSkillLesson>>(Array.Empty<MoatSkillLesson>());
            }

            var scored = new List<(MoatSkillLesson Lesson, double Score)>(_lessons.Count);
            foreach (MoatSkillLesson lesson in _lessons.Values)
            {
                double score = ScoreLesson(lesson, queryText, queryTokens);
                scored.Add((lesson, score));
            }

            scored.Sort(static (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                return b.Lesson.SuccessCount.CompareTo(a.Lesson.SuccessCount);
            });

            int take = Math.Min(maxResults, scored.Count);
            var results = new List<MoatSkillLesson>(take);
            for (int i = 0; i < take; i++)
            {
                results.Add(scored[i].Lesson);
            }
            return ValueTask.FromResult<IReadOnlyList<MoatSkillLesson>>(results);
        }
    }

    public ValueTask RecordLessonAsync(MoatSkillLesson lesson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lesson);

        lock (_lock)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_lessons.TryGetValue(lesson.LessonId, out MoatSkillLesson? existing))
            {
                _lessons[lesson.LessonId] = existing with
                {
                    SuccessCount = existing.SuccessCount + Math.Max(1, lesson.SuccessCount),
                    FailureCount = existing.FailureCount + lesson.FailureCount,
                    LastAppliedUtc = now,
                    RemediationRule = string.IsNullOrWhiteSpace(lesson.RemediationRule) ? existing.RemediationRule : lesson.RemediationRule
                };
            }
            else
            {
                _lessons[lesson.LessonId] = lesson with
                {
                    CreatedUtc = lesson.CreatedUtc ?? now,
                    LastAppliedUtc = lesson.LastAppliedUtc ?? now
                };
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask RecordApplicationOutcomeAsync(string lessonId, bool succeeded, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(lessonId)) return ValueTask.CompletedTask;

        lock (_lock)
        {
            if (_lessons.TryGetValue(lessonId, out MoatSkillLesson? existing))
            {
                _lessons[lessonId] = existing with
                {
                    SuccessCount = succeeded ? existing.SuccessCount + 1 : existing.SuccessCount,
                    FailureCount = succeeded ? existing.FailureCount : existing.FailureCount + 1,
                    LastAppliedUtc = DateTimeOffset.UtcNow
                };
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<MoatSkillLesson>> GetAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<MoatSkillLesson>>(new List<MoatSkillLesson>(_lessons.Values));
        }
    }

    internal static List<string> Tokenize(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return tokens;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool isWord = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
            if (isWord && start < 0)
            {
                start = i;
            }
            else if (!isWord && start >= 0)
            {
                int len = i - start;
                if (len >= 3)
                {
                    string tok = text.Substring(start, len);
                    if (seen.Add(tok)) tokens.Add(tok);
                }
                start = -1;
            }
        }

        return tokens;
    }

    internal static double ScoreLesson(MoatSkillLesson lesson, string? queryText, List<string> queryTokens)
    {
        double score = Math.Max(0.1, lesson.SuccessCount - (lesson.FailureCount * 0.5)) * 0.25;

        if (!string.IsNullOrWhiteSpace(queryText) &&
            !string.IsNullOrWhiteSpace(lesson.TriggerPattern) &&
            queryText.Contains(lesson.TriggerPattern, StringComparison.OrdinalIgnoreCase))
        {
            score += 5.0;
        }

        if (lesson.TargetArchitectures is { Count: > 0 } && !string.IsNullOrWhiteSpace(queryText))
        {
            foreach (string arch in lesson.TargetArchitectures)
            {
                if (!string.IsNullOrWhiteSpace(arch) &&
                    queryText.Contains(arch, StringComparison.OrdinalIgnoreCase))
                {
                    score += 2.5;
                }
            }
        }

        if (queryTokens.Count > 0)
        {
            string haystack = string.Concat(
                lesson.Title, " ",
                lesson.TriggerPattern, " ",
                lesson.RootCause, " ",
                lesson.RemediationRule, " ",
                lesson.GateName);

            foreach (string tok in queryTokens)
            {
                if (haystack.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    score += 1.0;
                }
            }
        }

        return score;
    }
}

/// <summary>
/// Atomic JSON-persisted <see cref="IMoatSkillStore"/> backed by Native AOT <see cref="AdkJsonContext"/>.
/// </summary>
public sealed class FileMoatSkillStore : IMoatSkillStore, IDisposable
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly InMemoryMoatSkillStore _cache = new();
    private bool _loaded;

    public FileMoatSkillStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public async ValueTask<IReadOnlyList<MoatSkillLesson>> QueryRelevantAsync(string queryText, int maxResults = 5, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return await _cache.QueryRelevantAsync(queryText, maxResults, ct).ConfigureAwait(false);
    }

    public async ValueTask RecordLessonAsync(MoatSkillLesson lesson, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lesson);
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnsafeAsync(ct).ConfigureAwait(false);
            await _cache.RecordLessonAsync(lesson, ct).ConfigureAwait(false);
            await PersistUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async ValueTask RecordApplicationOutcomeAsync(string lessonId, bool succeeded, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnsafeAsync(ct).ConfigureAwait(false);
            await _cache.RecordApplicationOutcomeAsync(lessonId, succeeded, ct).ConfigureAwait(false);
            await PersistUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async ValueTask<IReadOnlyList<MoatSkillLesson>> GetAllAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return await _cache.GetAllAsync(ct).ConfigureAwait(false);
    }

    private async ValueTask EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded) return;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedUnsafeAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async ValueTask EnsureLoadedUnsafeAsync(CancellationToken ct)
    {
        if (_loaded) return;

        if (File.Exists(_filePath))
        {
            string json = await File.ReadAllTextAsync(_filePath, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                MoatLessonCatalog? catalog = JsonSerializer.Deserialize(json, AdkJsonContext.Default.MoatLessonCatalog);
                if (catalog?.Lessons != null)
                {
                    foreach (MoatSkillLesson lesson in catalog.Lessons)
                    {
                        await _cache.RecordLessonAsync(lesson, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        _loaded = true;
    }

    private async ValueTask PersistUnsafeAsync(CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        IReadOnlyList<MoatSkillLesson> all = await _cache.GetAllAsync(ct).ConfigureAwait(false);
        var catalog = new MoatLessonCatalog(SchemaVersion: 1, Lessons: new List<MoatSkillLesson>(all));
        string json = JsonSerializer.Serialize(catalog, AdkIndentedJsonContext.Default.MoatLessonCatalog);

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public void Dispose()
    {
        _ioLock.Dispose();
    }
}

/// <summary>
/// Deterministic, zero-reflection extractor that distills failed hardware/review outcomes into reusable <see cref="MoatSkillLesson"/>s.
/// </summary>
public static class MoatLessonExtractor
{
    public static MoatSkillLesson ExtractFromOutcome(
        HardwareGateOutcome failedOutcome,
        string? resolvedOutput = null,
        IReadOnlyList<HardwareTargetSpec>? targets = null)
    {
        ArgumentNullException.ThrowIfNull(failedOutcome);

        string diagnostic = failedOutcome.FailureReason ?? failedOutcome.Summary;
        MoatFailureCategory category = ClassifyFailure(failedOutcome, diagnostic);
        string triggerPattern = ExtractTriggerPattern(failedOutcome, diagnostic);
        string rootCause = diagnostic.Length > 280 ? diagnostic[..280] : diagnostic;
        string remediation = BuildRemediationRule(failedOutcome, category, resolvedOutput);

        var archList = new List<string>();
        if (!string.IsNullOrWhiteSpace(failedOutcome.TargetArch))
        {
            archList.Add(failedOutcome.TargetArch);
        }
        else if (targets != null)
        {
            foreach (HardwareTargetSpec t in targets)
            {
                if (!archList.Contains(t.Architecture)) archList.Add(t.Architecture);
            }
        }

        string title = $"{category}: {failedOutcome.GateName} ({triggerPattern})";
        string lessonId = ComputeDeterministicId(category, failedOutcome.GateName, triggerPattern);

        return new MoatSkillLesson(
            LessonId: lessonId,
            Title: title,
            Category: category,
            GateName: failedOutcome.GateName,
            TriggerPattern: triggerPattern,
            RootCause: rootCause,
            RemediationRule: remediation,
            TargetArchitectures: archList.Count > 0 ? archList : null,
            SuccessCount: 1,
            FailureCount: 0,
            CreatedUtc: DateTimeOffset.UtcNow,
            LastAppliedUtc: DateTimeOffset.UtcNow);
    }

    public static MoatFailureCategory ClassifyFailure(HardwareGateOutcome outcome, string diagnostic)
    {
        if (outcome.GateName.Contains("reviewer", StringComparison.OrdinalIgnoreCase))
        {
            return MoatFailureCategory.ReviewerRejection;
        }

        if (outcome.TimedOut ||
            diagnostic.Contains("compile_timeout", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("watchdog", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("ring comp", StringComparison.OrdinalIgnoreCase))
        {
            return MoatFailureCategory.Timeout;
        }

        if (outcome.Kind == HardwareGateKind.RooflineSanity ||
            diagnostic.Contains("REJECT_CHEAT", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("roofline", StringComparison.OrdinalIgnoreCase))
        {
            return MoatFailureCategory.RooflineAnomaly;
        }

        if (outcome.Kind == HardwareGateKind.BenchmarkSignificance)
        {
            return MoatFailureCategory.PerformanceRegression;
        }

        if (outcome.Kind == HardwareGateKind.MinimalDiffHygiene ||
            diagnostic.Contains("Wave32", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("warpSize", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("__shfl", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("wavefront", StringComparison.OrdinalIgnoreCase))
        {
            return diagnostic.Contains("Wave", StringComparison.OrdinalIgnoreCase) ||
                   diagnostic.Contains("warp", StringComparison.OrdinalIgnoreCase) ||
                   diagnostic.Contains("__shfl", StringComparison.OrdinalIgnoreCase)
                ? MoatFailureCategory.WavefrontMismatch
                : MoatFailureCategory.DiffHygieneViolation;
        }

        if (outcome.Kind == HardwareGateKind.NumericalParity)
        {
            return MoatFailureCategory.NumericalDivergence;
        }

        if (outcome.Kind == HardwareGateKind.TargetWindowsRuntime ||
            diagnostic.Contains("amdhip64", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("hipModule", StringComparison.OrdinalIgnoreCase))
        {
            return MoatFailureCategory.DriverDispatchError;
        }

        if (diagnostic.Contains("32 KiB", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("32KiB", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("threadgroup", StringComparison.OrdinalIgnoreCase))
        {
            return MoatFailureCategory.TargetRuntimeError;
        }

        if (outcome.Kind == HardwareGateKind.TargetWave32 || outcome.Kind == HardwareGateKind.TargetWave64)
        {
            return diagnostic.Contains("error:", StringComparison.OrdinalIgnoreCase)
                ? MoatFailureCategory.CompileError
                : MoatFailureCategory.TargetRuntimeError;
        }

        if (outcome.Kind == HardwareGateKind.Compile)
        {
            return MoatFailureCategory.CompileError;
        }

        return MoatFailureCategory.Unknown;
    }

    private static string ExtractTriggerPattern(HardwareGateOutcome outcome, string diagnostic)
    {
        if (diagnostic.Contains("REJECT_CHEAT", StringComparison.OrdinalIgnoreCase)) return "REJECT_CHEAT";
        if (diagnostic.Contains("ring comp", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("watchdog", StringComparison.OrdinalIgnoreCase)) return "watchdog";
        if (outcome.TimedOut || diagnostic.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (diagnostic.Contains("32 KiB", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("32KiB", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("threadgroup", StringComparison.OrdinalIgnoreCase)) return "threadgroup_32kib";
        if (diagnostic.Contains("__shfl", StringComparison.OrdinalIgnoreCase)) return "__shfl";
        if (diagnostic.Contains("wmma", StringComparison.OrdinalIgnoreCase)) return "wmma";
        if (diagnostic.Contains("sudot4", StringComparison.OrdinalIgnoreCase)) return "__builtin_amdgcn_sudot4";
        if (diagnostic.Contains("amdhip64", StringComparison.OrdinalIgnoreCase)) return "amdhip64.dll";
        if (diagnostic.Contains("gfx942", StringComparison.OrdinalIgnoreCase)) return "gfx942";
        if (diagnostic.Contains("gfx1150", StringComparison.OrdinalIgnoreCase)) return "gfx1150";
        if (outcome.Issues is { Count: > 0 } && !string.IsNullOrWhiteSpace(outcome.Issues[0].Code))
        {
            return outcome.Issues[0].Code;
        }
        return outcome.Kind.ToString();
    }

    private static string BuildRemediationRule(HardwareGateOutcome outcome, MoatFailureCategory category, string? resolvedOutput)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(outcome.SuggestedFix))
        {
            sb.Append(outcome.SuggestedFix);
        }
        else
        {
            sb.Append(category switch
            {
                MoatFailureCategory.WavefrontMismatch => "Replace hardcoded 32-lane warp assumptions with warpSize / __AMDGCN_WAVEFRONT_SIZE or hip_compat.cuh helpers.",
                MoatFailureCategory.NumericalDivergence => "Audit wave reductions, FP16 clamping, and K-tile indexing against CPU/CUDA reference until rel_err <= 1e-3 and cos_sim >= 0.9995.",
                MoatFailureCategory.CompileError => "Guard ISA-specific builtins (__gfx11__, __HIP_PLATFORM_AMD__) and preserve existing CUDA compilation.",
                MoatFailureCategory.DriverDispatchError => "Dispatch via NativeGpuDriver sealed Cuda/Hip implementations and verify HSACO kernel symbol names.",
                MoatFailureCategory.DiffHygieneViolation => "Keep changes minimal inside owned repository paths without modifying unrelated files.",
                MoatFailureCategory.PerformanceRegression => "Improve memory coalescing, occupancy, or instruction scheduling so candidate Q3 clears baseline Q1 above the noise floor.",
                MoatFailureCategory.Timeout => "Avoid infinite loops and split work below AMDGPU ~2 s ring watchdog (<= 750 ms safe submit) and compiler timeout limits.",
                MoatFailureCategory.RooflineAnomaly => "Never elide inner loops or reuse stale buffers; materialize outputs so measured throughput stays within physical roofline ceilings.",
                MoatFailureCategory.TargetRuntimeError => "Respect target hardware limits such as Apple Silicon 32 KiB threadgroup memory cap and register budgets.",
                _ => "Resolve the hardware validation diagnostic before retrying."
            });
        }

        if (!string.IsNullOrWhiteSpace(resolvedOutput))
        {
            string hint = ExtractResolutionSnippet(resolvedOutput);
            if (!string.IsNullOrEmpty(hint))
            {
                sb.Append(" Verified fix pattern: ").Append(hint);
            }
        }

        return sb.ToString();
    }

    private static string ExtractResolutionSnippet(string resolvedOutput)
    {
        foreach (string rawLine in resolvedOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal) && line.Length > 4)
            {
                string code = line[1..].Trim();
                if (code.Length > 0)
                {
                    return code.Length > 120 ? code[..120] : code;
                }
            }
        }
        string compact = resolvedOutput.Trim();
        return compact.Length > 120 ? compact[..120] : compact;
    }

    private static string ComputeDeterministicId(MoatFailureCategory category, string gateName, string triggerPattern)
    {
        string raw = $"{category}|{gateName}|{triggerPattern}".ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return $"moat-{Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant()}";
    }
}
