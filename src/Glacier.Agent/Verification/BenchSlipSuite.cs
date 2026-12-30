using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Serialization;

namespace Glacier.Agent.Verification;

/// <summary>
/// Task category in the standardized Pillar 23 BenchSlip multi-repo benchmark suite.
/// </summary>
public enum BenchSlipTaskCategory
{
    BugFix = 0,
    SymbolRename = 1,
    BuildTriage = 2,
    DocLookup = 3
}

/// <summary>
/// Deterministic repository task executed inside an isolated Git worktree with objective pass/fail verification.
/// </summary>
public sealed class BenchSlipRepoTask
{
    public required string Id { get; init; }
    public required BenchSlipTaskCategory Category { get; init; }
    public required string RepoName { get; init; }
    public required string Prompt { get; init; }
    public int Seed { get; init; } = 42;
    public int TimeoutSeconds { get; init; } = 120;
    public IReadOnlyDictionary<string, string>? SeedFiles { get; init; }
    public Func<string, CancellationToken, Task<bool>>? VerifyAsync { get; init; }
    public string? ExpectedAnswerSubstring { get; init; }

    public BenchSlipTask ToBaseTask() => new(Id, Prompt);
}

/// <summary>
/// Execution context handed to each A/B variant runner for a single task inside an isolated Git worktree.
/// </summary>
public sealed record BenchSlipWorktreeContext(
    string VariantName,
    BenchSlipRepoTask Task,
    int Repetition,
    int Seed,
    string WorktreePath);

/// <summary>
/// Options controlling isolated Git worktree execution, JSONL logging, and Pillar 23 rejection thresholds.
/// </summary>
public sealed class BenchSlipSuiteOptions
{
    public required string SourceRepoPath { get; init; }
    public string BaseRef { get; init; } = "HEAD";
    public string? WorktreeRootPath { get; init; }
    public string? JsonlOutputPath { get; init; }
    public int Repetitions { get; init; } = 1;
    public double MaxTokenIncreaseRatio { get; init; } = 1.10;
    public double MinToolCallReductionRatio { get; init; } = 0.20;
    public double MinMeaningfulPassGain { get; init; } = 0.02;
    public bool KeepWorktreesOnFailure { get; init; }
}

/// <summary>
/// Native AOT-serializable JSONL record emitted by <see cref="BenchSlipSuite.WriteJsonlAsync"/>.
/// </summary>
public sealed class BenchSlipJsonlRecord
{
    public string RecordType { get; set; } = "sample";
    public string? Variant { get; set; }
    public string? TaskId { get; set; }
    public string? Category { get; set; }
    public string? Repo { get; set; }
    public int? Repetition { get; set; }
    public bool? Passed { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public int? ToolCalls { get; set; }
    public double? WallClockSeconds { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Verdict { get; set; }
    public bool? Rejected { get; set; }
    public string? RejectionReason { get; set; }
    public double? PassRateDelta { get; set; }
    public double? TokenOverheadRatio { get; set; }
    public double? ToolCallReductionRatio { get; set; }
    public BenchSlipVariantSummary? Baseline { get; set; }
    public BenchSlipVariantSummary? Candidate { get; set; }
}

/// <summary>
/// Standardized 24-task deterministic multi-repo suite, isolated Git worktree lifecycle manager,
/// and AOT-safe JSONL writer extending <see cref="BenchSlipHarness"/>.
/// </summary>
public static class BenchSlipSuite
{
    /// <summary>
    /// Returns the standardized 24-task deterministic Pillar 23 benchmark suite
    /// (6 bug fixes, 6 cross-repo symbol renames, 6 build-error triages, 6 doc-lookup Q&amp;A tasks).
    /// Each task provides deterministic seed files and an objective verifier.
    /// </summary>
    public static IReadOnlyList<BenchSlipRepoTask> CreateStandardSuite()
    {
        var tasks = new List<BenchSlipRepoTask>(24);

        // --- 6 Bug Fixes ---
        tasks.Add(CreateFilePatchTask(
            "bug-01-off-by-one", BenchSlipTaskCategory.BugFix, "Glacier.Graph",
            "Fix off-by-one upper bound in PageSlice.Take so the final element is included.",
            "src/Glacier.Graph/PageSlice.cs",
            "public static class PageSlice { public static int Count(int start, int endInclusive) => endInclusive - start; }",
            "endInclusive - start + 1"));

        tasks.Add(CreateFilePatchTask(
            "bug-02-null-guard", BenchSlipTaskCategory.BugFix, "Glacier.Agent",
            "Add ArgumentNullException.ThrowIfNull guard in PromptFormatter.Format.",
            "src/Glacier.Agent/PromptFormatter.cs",
            "public static class PromptFormatter { public static string Format(string template) => template.Trim(); }",
            "ThrowIfNull"));

        tasks.Add(CreateFilePatchTask(
            "bug-03-invariant-culture", BenchSlipTaskCategory.BugFix, "Glacier.Pdf",
            "Parse numeric PDF coordinates using CultureInfo.InvariantCulture.",
            "src/Glacier.Pdf/CoordParser.cs",
            "public static class CoordParser { public static double Parse(string s) => double.Parse(s); }",
            "InvariantCulture"));

        tasks.Add(CreateFilePatchTask(
            "bug-04-case-insensitive-key", BenchSlipTaskCategory.BugFix, "Glacier.Serve",
            "Use StringComparer.OrdinalIgnoreCase for header lookup dictionary.",
            "src/Glacier.Serve/HeaderMap.cs",
            "public static class HeaderMap { public static Dictionary<string, string> Create() => new(); }",
            "OrdinalIgnoreCase"));

        tasks.Add(CreateFilePatchTask(
            "bug-05-cancellation-check", BenchSlipTaskCategory.BugFix, "Glacier.Inference",
            "Check cancellationToken.ThrowIfCancellationRequested() inside token streaming loop.",
            "src/Glacier.Inference/StreamLoop.cs",
            "public static class StreamLoop { public static void Step(CancellationToken ct) { } }",
            "ThrowIfCancellationRequested"));

        tasks.Add(CreateFilePatchTask(
            "bug-06-division-by-zero", BenchSlipTaskCategory.BugFix, "Glacier.Engine",
            "Guard against zero denominator when computing token savings ratio.",
            "src/Glacier.Engine/RatioMath.cs",
            "public static class RatioMath { public static double Ratio(double num, double den) => num / den; }",
            "den == 0"));

        // --- 6 Cross-Repo Symbol Renames ---
        tasks.Add(CreateRenameTask(
            "rename-01-cache-interface", "Glacier.Inference->Glacier.Serve",
            "Rename IPrefixCache to IKVPrefixCache across both repository projects.",
            "IPrefixCache", "IKVPrefixCache",
            "src/Glacier.Inference/IPrefixCache.cs", "src/Glacier.Serve/CacheEndpoint.cs"));

        tasks.Add(CreateRenameTask(
            "rename-02-graph-query", "Glacier.Graph->Glacier.Agent",
            "Rename FindImpactNodes to FindImpactSubgraph across Graph and Agent.",
            "FindImpactNodes", "FindImpactSubgraph",
            "src/Glacier.Graph/Query.cs", "src/Glacier.Agent/GraphTool.cs"));

        tasks.Add(CreateRenameTask(
            "rename-03-token-budget", "Glacier.Pdf->Glacier.Agent",
            "Rename MaxRawTokens to MaxImageBudgetTokens across Pdf and Agent.",
            "MaxRawTokens", "MaxImageBudgetTokens",
            "src/Glacier.Pdf/Budget.cs", "src/Glacier.Agent/PdfAdapter.cs"));

        tasks.Add(CreateRenameTask(
            "rename-04-otlp-endpoint", "Glacier.Agent->Glacier.Cli",
            "Rename OtlpUrl to OtlpEndpointUri across Agent and Cli.",
            "OtlpUrl", "OtlpEndpointUri",
            "src/Glacier.Agent/OtlpConfig.cs", "src/Glacier.Cli/Startup.cs"));

        tasks.Add(CreateRenameTask(
            "rename-05-recipe-retries", "Glacier.Agent->Glacier.EvaluationHarness",
            "Rename ErrorThreshold to MaxConsecutiveToolFailures across Agent and EvaluationHarness.",
            "ErrorThreshold", "MaxConsecutiveToolFailures",
            "src/Glacier.Agent/Recipe.cs", "src/Glacier.EvaluationHarness/Runner.cs"));

        tasks.Add(CreateRenameTask(
            "rename-06-verdict-enum", "Glacier.Agent->Glacier.Dashboard",
            "Rename RejectBloat to PruneBloat across Agent and Dashboard.",
            "RejectBloat", "PruneBloat",
            "src/Glacier.Agent/Verdict.cs", "src/Glacier.Dashboard/Summary.cs"));

        // --- 6 Build-Error Triage Tasks ---
        tasks.Add(CreateFilePatchTask(
            "build-01-missing-using", BenchSlipTaskCategory.BuildTriage, "Glacier.Agent",
            "Resolve CS0246 by adding `using System.Text.Json;`.",
            "src/Glacier.Agent/JsonHelper.cs",
            "public static class JsonHelper { public static JsonDocument Parse(string s) => JsonDocument.Parse(s); }",
            "using System.Text.Json;"));

        tasks.Add(CreateFilePatchTask(
            "build-02-missing-return", BenchSlipTaskCategory.BuildTriage, "Glacier.Graph",
            "Resolve CS0161 by ensuring all code paths return an int.",
            "src/Glacier.Graph/DepthCalc.cs",
            "public static class DepthCalc { public static int Depth(int x) { if (x > 0) return x; } }",
            "return 0;"));

        tasks.Add(CreateFilePatchTask(
            "build-03-nullable-warning", BenchSlipTaskCategory.BuildTriage, "Glacier.Pdf",
            "Resolve CS8603 nullable return warning-as-error on FindTitle.",
            "src/Glacier.Pdf/TitleFinder.cs",
            "public static class TitleFinder { public static string FindTitle(string? s) => s; }",
            "string?"));

        tasks.Add(CreateFilePatchTask(
            "build-04-sealed-override", BenchSlipTaskCategory.BuildTriage, "Glacier.Serve",
            "Resolve CS0239 by removing sealed override mismatch or declaring virtual.",
            "src/Glacier.Serve/Handler.cs",
            "public class HandlerBase { public string Handle() => \"ok\"; }",
            "virtual"));

        tasks.Add(CreateFilePatchTask(
            "build-05-async-return", BenchSlipTaskCategory.BuildTriage, "Glacier.Agent",
            "Resolve CS1983 by changing async void ExecuteAsync to async Task ExecuteAsync.",
            "src/Glacier.Agent/AsyncRunner.cs",
            "public class AsyncRunner { public async void ExecuteAsync() => await Task.CompletedTask; }",
            "async Task"));

        tasks.Add(CreateFilePatchTask(
            "build-06-access-modifier", BenchSlipTaskCategory.BuildTriage, "Glacier.Graph",
            "Resolve CS0050 inconsistent accessibility by making NodeRecord public.",
            "src/Glacier.Graph/NodeRecord.cs",
            "internal record NodeRecord(string Id); public class GraphApi { public NodeRecord Get() => new(\"a\"); }",
            "public record NodeRecord"));

        // --- 6 Doc-Lookup Q&A Tasks ---
        tasks.Add(CreateDocLookupTask(
            "doc-01-token-gate-threshold", "Glacier.Agent",
            "What is the maximum allowed token increase ratio before BenchSlip rejects a candidate with no pass-rate gain?",
            "docs/benchslip_spec.md",
            "# BenchSlip Gate\nReject if token spend rises by > 10% (1.10x) with no pass-rate gain or >= 20% tool-call reduction.",
            "10%"));

        tasks.Add(CreateDocLookupTask(
            "doc-02-pdf-savings-target", "Glacier.Pdf",
            "What minimum token reduction percentage must DocumentMarkdownConverter achieve vs. raw page-image budgeting?",
            "docs/pdf_token_gate.md",
            "# PDF Token Gate\nTarget minimum token reduction: >= 35% vs raw page-image token budgeting.",
            "35%"));

        tasks.Add(CreateDocLookupTask(
            "doc-03-otlp-port", "Glacier.Agent",
            "Which default localhost port does OtlpHttpTraceExporter post /v1/traces spans to?",
            "docs/otlp_ops.md",
            "# OTLP Telemetry\nDefault OTLP/HTTP collector endpoint: http://127.0.0.1:4318/v1/traces",
            "4318"));

        tasks.Add(CreateDocLookupTask(
            "doc-04-fanout-cap", "Glacier.Graph",
            "What is the heuristic bare-call fanout cap in CodeGraph v1?",
            "docs/codegraph_v1.md",
            "# CodeGraph v1\nHeuristic bare-call fanout cap: MaxAmbiguousBareCallFanout = 15.",
            "15"));

        tasks.Add(CreateDocLookupTask(
            "doc-05-escalation-env", "Glacier.Agent",
            "Which environment variable enables OtlpHttpTraceExporter span emission?",
            "docs/otlp_env.md",
            "# Tracing\nSet OTEL_EXPORTER_OTLP_ENDPOINT to enable OTLP/HTTP span export; leave unset for zero-overhead no-op.",
            "OTEL_EXPORTER_OTLP_ENDPOINT"));

        tasks.Add(CreateDocLookupTask(
            "doc-06-recipe-fields", "Glacier.Agent",
            "Which optional YAML field triggers immediate escalation on malformed tool schema arguments?",
            "docs/recipes.md",
            "# Recipe Escalation\nOptional fields: worker_model, lead_model, max_consecutive_tool_failures, max_build_retries, schema_validation_fail.",
            "schema_validation_fail"));

        return tasks;
    }

    /// <summary>
    /// Creates a self-contained fixture Git repository with an initial commit so isolated worktree
    /// benchmarks can execute offline without touching any production repository.
    /// </summary>
    public static async Task<string> CreateFixtureGitRepoAsync(string directoryPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        Directory.CreateDirectory(directoryPath);
        await File.WriteAllTextAsync(Path.Combine(directoryPath, "README.md"), "# BenchSlip Fixture Repo\n", Encoding.UTF8, ct).ConfigureAwait(false);
        await RunGitAsync(directoryPath, "init -b main", ct).ConfigureAwait(false);
        await RunGitAsync(directoryPath, "config user.email \"benchslip@glacier.local\"", ct).ConfigureAwait(false);
        await RunGitAsync(directoryPath, "config user.name \"BenchSlip Harness\"", ct).ConfigureAwait(false);
        await RunGitAsync(directoryPath, "add -A", ct).ConfigureAwait(false);
        await RunGitAsync(directoryPath, "commit -m \"chore: baseline fixture\"", ct).ConfigureAwait(false);
        return directoryPath;
    }

    /// <summary>
    /// Executes one `(variant, task, repetition)` sample inside an isolated detached Git worktree,
    /// runs objective verification, and cleans up the worktree deterministically.
    /// </summary>
    public static async Task<BenchSlipRunSample> ExecuteInWorktreeAsync(
        BenchSlipSuiteOptions options,
        string variantName,
        BenchSlipRepoTask task,
        int repetition,
        Func<BenchSlipWorktreeContext, CancellationToken, Task<BenchSlipExecutionOutcome>> runner,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(variantName);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(runner);

        string root = !string.IsNullOrWhiteSpace(options.WorktreeRootPath)
            ? options.WorktreeRootPath
            : Path.Combine(Path.GetTempPath(), "glacier-benchslip-wt");
        Directory.CreateDirectory(root);

        string safeVariant = SanitizeSegment(variantName);
        string safeTask = SanitizeSegment(task.Id);
        string wtPath = Path.Combine(root, $"{safeTask}-{safeVariant}-r{repetition}-{Guid.NewGuid():N}");

        var sw = Stopwatch.StartNew();
        bool created = false;
        bool passed = false;
        int promptTokens = 0;
        int completionTokens = 0;
        int toolCalls = 0;
        string? errorMessage = null;
        double? reportedWallSeconds = null;

        try
        {
            await RunGitAsync(options.SourceRepoPath, $"worktree add --detach \"{wtPath}\" {options.BaseRef}", ct).ConfigureAwait(false);
            created = true;

            if (task.SeedFiles is not null)
            {
                foreach (var (relPath, content) in task.SeedFiles)
                {
                    string target = Path.Combine(wtPath, relPath.Replace('/', Path.DirectorySeparatorChar));
                    string? parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    await File.WriteAllTextAsync(target, content, Encoding.UTF8, ct).ConfigureAwait(false);
                }
            }

            using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (task.TimeoutSeconds > 0)
            {
                taskCts.CancelAfter(TimeSpan.FromSeconds(task.TimeoutSeconds));
            }

            var ctx = new BenchSlipWorktreeContext(variantName, task, repetition, task.Seed + repetition - 1, wtPath);
            BenchSlipExecutionOutcome outcome = await runner(ctx, taskCts.Token).ConfigureAwait(false);
            promptTokens = Math.Max(0, outcome.PromptTokens);
            completionTokens = Math.Max(0, outcome.CompletionTokens);
            toolCalls = Math.Max(0, outcome.ToolCalls);
            reportedWallSeconds = outcome.WallClockSeconds;
            errorMessage = outcome.ErrorMessage;

            passed = outcome.Passed;
            if (task.VerifyAsync is not null)
            {
                bool verified = await task.VerifyAsync(wtPath, taskCts.Token).ConfigureAwait(false);
                passed = passed && verified;
                if (!verified && string.IsNullOrEmpty(errorMessage))
                {
                    errorMessage = "Objective worktree verification failed.";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            passed = false;
            errorMessage = ex.Message;
        }
        finally
        {
            sw.Stop();
            if (created && !(options.KeepWorktreesOnFailure && !passed))
            {
                await TryRemoveWorktreeAsync(options.SourceRepoPath, wtPath).ConfigureAwait(false);
            }
        }

        double wallSec = reportedWallSeconds.HasValue
            ? Math.Round(Math.Max(0.0, reportedWallSeconds.Value), 6)
            : Math.Round(sw.Elapsed.TotalSeconds, 6);

        return new BenchSlipRunSample
        {
            Variant = variantName,
            TaskId = task.Id,
            Repetition = repetition,
            Passed = passed,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            TotalTokens = promptTokens + completionTokens,
            ToolCalls = toolCalls,
            LatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            WallClockSeconds = wallSec,
            Category = task.Category.ToString(),
            Repo = task.RepoName,
            ErrorMessage = errorMessage,
        };
    }

    /// <summary>
    /// Writes per-sample metrics plus the final A/B verdict summary to a JSONL file
    /// using source-generated <see cref="AdkJsonContext"/> (Native AOT safe).
    /// </summary>
    public static async Task WriteJsonlAsync(string path, BenchSlipComparisonReport report, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(report);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        foreach (BenchSlipRunSample s in report.Samples)
        {
            var rec = new BenchSlipJsonlRecord
            {
                RecordType = "sample",
                Variant = s.Variant,
                TaskId = s.TaskId,
                Category = s.Category,
                Repo = s.Repo,
                Repetition = s.Repetition,
                Passed = s.Passed,
                PromptTokens = s.PromptTokens,
                CompletionTokens = s.CompletionTokens,
                TotalTokens = s.TotalTokens,
                ToolCalls = s.ToolCalls,
                WallClockSeconds = s.WallClockSeconds,
                ErrorMessage = s.ErrorMessage,
            };
            sb.AppendLine(JsonSerializer.Serialize(rec, AdkJsonContext.Default.BenchSlipJsonlRecord));
        }

        var summary = new BenchSlipJsonlRecord
        {
            RecordType = "summary",
            Verdict = report.Verdict.ToString(),
            Rejected = report.Rejected,
            RejectionReason = report.RejectionReason,
            PassRateDelta = report.PassRateDelta,
            TokenOverheadRatio = report.TokenOverheadRatio,
            ToolCallReductionRatio = report.ToolCallReductionRatio,
            Baseline = report.Baseline,
            Candidate = report.Candidate,
        };
        sb.AppendLine(JsonSerializer.Serialize(summary, AdkJsonContext.Default.BenchSlipJsonlRecord));

        await File.WriteAllTextAsync(path, sb.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
    }

    private static BenchSlipRepoTask CreateFilePatchTask(
        string id,
        BenchSlipTaskCategory category,
        string repo,
        string prompt,
        string relPath,
        string seedContent,
        string requiredSubstring) =>
        new()
        {
            Id = id,
            Category = category,
            RepoName = repo,
            Prompt = prompt,
            SeedFiles = new Dictionary<string, string> { [relPath] = seedContent },
            ExpectedAnswerSubstring = requiredSubstring,
            VerifyAsync = async (wt, ct) =>
            {
                string full = Path.Combine(wt, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) return false;
                string text = await File.ReadAllTextAsync(full, Encoding.UTF8, ct).ConfigureAwait(false);
                return text.Contains(requiredSubstring, StringComparison.Ordinal);
            }
        };

    private static BenchSlipRepoTask CreateRenameTask(
        string id,
        string repoSpan,
        string prompt,
        string oldSymbol,
        string newSymbol,
        string fileA,
        string fileB) =>
        new()
        {
            Id = id,
            Category = BenchSlipTaskCategory.SymbolRename,
            RepoName = repoSpan,
            Prompt = prompt,
            SeedFiles = new Dictionary<string, string>
            {
                [fileA] = $"public interface {oldSymbol} {{ void Execute(); }}",
                [fileB] = $"public sealed class Consumer {{ private {oldSymbol}? _dep; }}",
            },
            ExpectedAnswerSubstring = newSymbol,
            VerifyAsync = async (wt, ct) =>
            {
                string pathA = Path.Combine(wt, fileA.Replace('/', Path.DirectorySeparatorChar));
                string pathB = Path.Combine(wt, fileB.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(pathA) || !File.Exists(pathB)) return false;
                string a = await File.ReadAllTextAsync(pathA, Encoding.UTF8, ct).ConfigureAwait(false);
                string b = await File.ReadAllTextAsync(pathB, Encoding.UTF8, ct).ConfigureAwait(false);
                return a.Contains(newSymbol, StringComparison.Ordinal) &&
                       b.Contains(newSymbol, StringComparison.Ordinal) &&
                       !a.Contains(oldSymbol, StringComparison.Ordinal) &&
                       !b.Contains(oldSymbol, StringComparison.Ordinal);
            }
        };

    private static BenchSlipRepoTask CreateDocLookupTask(
        string id,
        string repo,
        string prompt,
        string docPath,
        string docContent,
        string expectedToken) =>
        new()
        {
            Id = id,
            Category = BenchSlipTaskCategory.DocLookup,
            RepoName = repo,
            Prompt = prompt,
            SeedFiles = new Dictionary<string, string> { [docPath] = docContent },
            ExpectedAnswerSubstring = expectedToken,
            VerifyAsync = async (wt, ct) =>
            {
                string answerPath = Path.Combine(wt, "answer.txt");
                if (!File.Exists(answerPath)) return false;
                string ans = await File.ReadAllTextAsync(answerPath, Encoding.UTF8, ct).ConfigureAwait(false);
                return ans.Contains(expectedToken, StringComparison.OrdinalIgnoreCase);
            }
        };

    private static string SanitizeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        }
        return sb.Length > 32 ? sb.ToString(0, 32) : sb.ToString();
    }

    private static async Task TryRemoveWorktreeAsync(string repoPath, string worktreePath)
    {
        try
        {
            await RunGitAsync(repoPath, $"worktree remove --force \"{worktreePath}\"", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Fall through to directory cleanup + prune.
        }

        try
        {
            if (Directory.Exists(worktreePath)) Directory.Delete(worktreePath, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }

        try
        {
            await RunGitAsync(repoPath, "worktree prune", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort prune.
        }
    }

    private static async Task RunGitAsync(string workingDirectory, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start git {arguments}");
        string stdOut = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        string stdErr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments} failed (exit {proc.ExitCode}): {stdErr}{stdOut}".Trim());
        }
    }
}
