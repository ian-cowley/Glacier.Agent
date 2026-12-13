namespace Glacier.Agent.Workflows;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Agent.Serialization;

/// <summary>
/// Implements AMD MOAT's 5-agent hardware-gated migration and verification pipeline
/// (<c>Intake -&gt; Planner -&gt; Porter -&gt; Reviewer -&gt; Hardware Validator</c> + compounding skill loop)
/// on top of <see cref="SequentialAgent"/>, <see cref="LoopAgent"/>, and <see cref="VerificationCircuitBreaker"/>.
/// </summary>
public sealed class HardwareGatedMigrationPipeline : IAgent
{
    private readonly IAgent _intakeAgent;
    private readonly IAgent _plannerAgent;
    private readonly IAgent _porterAgent;
    private readonly IAgent _reviewerAgent;
    private readonly List<IHardwareValidationGate> _hardwareGates;
    private readonly MoatPipelineOptions _options;
    private readonly IMoatSkillStore? _skillStore;
    private readonly VerificationOptions _verificationOptions;

    public string Name { get; }
    public string Description { get; }
    public MoatPipelineOptions Options => _options;
    public IMoatSkillStore? SkillStore => _skillStore;
    public MoatMigrationResult? LastResult { get; private set; }

    public event Action<AgentEvent>? EventPublished;

    public HardwareGatedMigrationPipeline(
        string name,
        string description,
        IAgent intakeAgent,
        IAgent plannerAgent,
        IAgent porterAgent,
        IAgent reviewerAgent,
        IEnumerable<IHardwareValidationGate> hardwareGates,
        MoatPipelineOptions? options = null,
        IMoatSkillStore? skillStore = null,
        VerificationOptions? verificationOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Description = description ?? string.Empty;
        _intakeAgent = intakeAgent ?? throw new ArgumentNullException(nameof(intakeAgent));
        _plannerAgent = plannerAgent ?? throw new ArgumentNullException(nameof(plannerAgent));
        _porterAgent = porterAgent ?? throw new ArgumentNullException(nameof(porterAgent));
        _reviewerAgent = reviewerAgent ?? throw new ArgumentNullException(nameof(reviewerAgent));

        ArgumentNullException.ThrowIfNull(hardwareGates);
        _hardwareGates = new List<IHardwareValidationGate>(hardwareGates);
        if (_hardwareGates.Count == 0)
        {
            throw new ArgumentException("At least one hardware validation gate is required.", nameof(hardwareGates));
        }

        _options = options ?? new MoatPipelineOptions();
        _skillStore = skillStore;
        _verificationOptions = verificationOptions ?? new VerificationOptions
        {
            MaxConsecutiveVerificationRetries = Math.Max(0, _options.MaxRepairTurns - 1),
            StopOnVerificationPass = true,
            RequireVerificationForStopCondition = true,
            HaltOnCircuitBreaker = true,
            AppendStructuredFeedbackToPrompt = true
        };
    }

    public async Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
    {
        var request = new MoatMigrationRequest(
            TaskId: sessionId ?? $"moat-{Guid.NewGuid():N}",
            SourceSummary: prompt,
            TargetRepository: "Glacier",
            SourceFiles: new List<string>(),
            Targets: new List<HardwareTargetSpec>(),
            SessionId: sessionId);

        MoatMigrationResult result = await ExecuteAsync(request, llmService, CancellationToken.None).ConfigureAwait(false);
        return _options.ReturnStructuredJsonFromRunAsync ? result.ToJson() : result.FinalOutput;
    }

    public async IAsyncEnumerable<string> RunStreamingAsync(
        string prompt,
        ILlmService llmService,
        string? sessionId = null)
    {
        MoatMigrationResult result = await ExecuteAsync(
            new MoatMigrationRequest(
                TaskId: sessionId ?? $"moat-{Guid.NewGuid():N}",
                SourceSummary: prompt,
                TargetRepository: "Glacier",
                SourceFiles: new List<string>(),
                Targets: new List<HardwareTargetSpec>(),
                SessionId: sessionId),
            llmService,
            CancellationToken.None).ConfigureAwait(false);

        foreach (MoatStageRecord stage in result.StageHistory)
        {
            yield return $"[{stage.Role} | attempt={stage.Attempt} | ok={stage.Succeeded}]\n{stage.Output}\n";
        }
    }

    /// <summary>
    /// Executes the full 5-agent hardware-gated pipeline and compounding skill loop for a structured <see cref="MoatMigrationRequest"/>.
    /// </summary>
    public async Task<MoatMigrationResult> ExecuteAsync(
        MoatMigrationRequest request,
        ILlmService llmService,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(llmService);
        ct.ThrowIfCancellationRequested();

        using var activity = Telemetry.ActivitySource.StartActivity($"MoatPipeline {Name}");
        activity?.SetTag("moat.pipeline", Name);
        activity?.SetTag("moat.task_id", request.TaskId);
        activity?.SetTag("moat.target_repo", request.TargetRepository);

        var totalSw = Stopwatch.StartNew();
        var stageHistory = new List<MoatStageRecord>();
        var pendingFailures = new List<HardwareGateOutcome>();
        var extractedLessons = new List<MoatSkillLesson>();
        var appliedLessons = new List<MoatSkillLesson>();
        string? lastPorterOutput = null;
        string? lastReviewerOutput = null;
        int repairAttempt = 0;

        // Phase 0: Query compounding skill store for relevant prior lessons.
        if (_skillStore != null && _options.EnableCompoundingSkillLoop && _options.MaxInjectedSkillLessons > 0)
        {
            string query = BuildSkillQuery(request);
            IReadOnlyList<MoatSkillLesson> recalled = await _skillStore
                .QueryRelevantAsync(query, _options.MaxInjectedSkillLessons, ct)
                .ConfigureAwait(false);
            if (recalled.Count > 0)
            {
                appliedLessons.AddRange(recalled);
            }
        }

        // Phase 1: Outer SequentialAgent (Intake -> Planner)
        string intakePrompt = BuildInitialPrompt(request, appliedLessons);
        var intakeStage = new RecordingStageAgent(
            MoatRole.Intake,
            _intakeAgent,
            () => 1,
            (role, name, attempt, ok, output, ms) =>
            {
                stageHistory.Add(new MoatStageRecord(role, name, attempt, ok, output, ms));
                EmitStageEvent(role, request.TaskId, attempt, ok);
            });

        var plannerStage = new RecordingStageAgent(
            MoatRole.Planner,
            _plannerAgent,
            () => 1,
            (role, name, attempt, ok, output, ms) =>
            {
                stageHistory.Add(new MoatStageRecord(role, name, attempt, ok, output, ms));
                EmitStageEvent(role, request.TaskId, attempt, ok);
            });

        var intakePlannerSeq = new SequentialAgent(
            $"{Name}-intake-planner",
            "MOAT Intake and Migration Planner sequence",
            new IAgent[] { intakeStage, plannerStage });

        string migrationPlan = await intakePlannerSeq.RunAsync(intakePrompt, llmService, request.SessionId ?? request.TaskId)
            .ConfigureAwait(false);

        // Phase 2: Inner LoopAgent (Porter -> Reviewer) gated by CompositeHardwareGateHook (HardwareValidator)
        var activeGates = new List<IHardwareValidationGate>(_hardwareGates.Count + 1);
        if (_options.EnforceReviewerApprovalGate)
        {
            activeGates.Add(DelegateHardwareValidationGate.Create(
                "reviewer_approval_gate",
                HardwareGateKind.Custom,
                _ =>
                {
                    if (!string.IsNullOrEmpty(lastReviewerOutput) &&
                        lastReviewerOutput.Contains(_options.ReviewerRejectionMarker, StringComparison.OrdinalIgnoreCase))
                    {
                        return new HardwareGateOutcome(
                            GateName: "reviewer_approval_gate",
                            Kind: HardwareGateKind.Custom,
                            Passed: false,
                            Summary: $"Reviewer rejected candidate patch ({_options.ReviewerRejectionMarker}).",
                            FailureReason: lastReviewerOutput,
                            Issues: new List<VerificationIssue>
                            {
                                new("reviewer_rejected", lastReviewerOutput, "review", "Address all Reviewer findings before hardware validation.")
                            },
                            SuggestedFix: "Address all Reviewer critique items and resubmit.");
                    }

                    return new HardwareGateOutcome(
                        GateName: "reviewer_approval_gate",
                        Kind: HardwareGateKind.Custom,
                        Passed: true,
                        Summary: "Reviewer approved candidate patch for hardware validation.");
                }));
        }
        activeGates.AddRange(_hardwareGates);

        var compositeHook = new CompositeHardwareGateHook(
            activeGates,
            contextFactory: verCtx => new HardwareGateContext(
                Verification: verCtx,
                WorkingDirectory: request.WorkingDirectory,
                PatchOrDiffText: lastPorterOutput ?? verCtx.CandidateOutput,
                Targets: request.Targets,
                ParityThresholds: request.ParityThresholds,
                DiffPolicy: request.DiffPolicy),
            failFast: _options.FailFastOnGateFailure,
            name: $"{Name}-hardware-validator");

        var porterStage = new RecordingStageAgent(
            MoatRole.Porter,
            _porterAgent,
            () => Math.Max(1, repairAttempt + 1),
            (role, name, attempt, ok, output, ms) =>
            {
                repairAttempt = attempt;
                lastPorterOutput = output;
                stageHistory.Add(new MoatStageRecord(role, name, attempt, ok, output, ms));
                EmitStageEvent(role, request.TaskId, attempt, ok);
            });

        var reviewerStage = new RecordingStageAgent(
            MoatRole.Reviewer,
            _reviewerAgent,
            () => Math.Max(1, repairAttempt),
            (role, name, attempt, ok, output, ms) =>
            {
                lastReviewerOutput = output;
                bool approved = !(_options.EnforceReviewerApprovalGate &&
                    output.Contains(_options.ReviewerRejectionMarker, StringComparison.OrdinalIgnoreCase));
                stageHistory.Add(new MoatStageRecord(role, name, attempt, approved, output, ms));
                EmitStageEvent(role, request.TaskId, attempt, approved);
            },
            transformInput: _ => BuildReviewerInput(migrationPlan, lastPorterOutput ?? string.Empty));

        var porterReviewerSeq = new SequentialAgent(
            $"{Name}-porter-reviewer",
            "MOAT Porter and Reviewer sequence",
            new IAgent[] { porterStage, reviewerStage });

        var gatedHook = new RecordingVerificationHook(
            compositeHook,
            (verResult, outcomes, ms) =>
            {
                var copy = new List<HardwareGateOutcome>(outcomes);
                stageHistory.Add(new MoatStageRecord(
                    MoatRole.HardwareValidator,
                    compositeHook.Name,
                    Math.Max(1, repairAttempt),
                    verResult.Passed,
                    verResult.Summary,
                    ms,
                    copy));
                EmitStageEvent(MoatRole.HardwareValidator, request.TaskId, Math.Max(1, repairAttempt), verResult.Passed);

                if (!verResult.Passed)
                {
                    foreach (HardwareGateOutcome o in copy)
                    {
                        if (!o.Passed) pendingFailures.Add(o);
                    }
                }
            });

        var loopAgent = new LoopAgent(
            $"{Name}-repair-loop",
            "MOAT Hardware-Gated Repair Loop",
            porterReviewerSeq,
            _verificationOptions,
            gatedHook,
            maxTurns: _options.MaxRepairTurns);

        loopAgent.EventPublished += ev => EventPublished?.Invoke(ev);

        string loopOutput = await loopAgent.RunAsync(migrationPlan, llmService, request.SessionId ?? request.TaskId)
            .ConfigureAwait(false);

        VerificationCircuitBreakerState? breakerState = loopAgent.LastVerificationState;
        bool succeeded = loopAgent.LastVerificationResult is { Passed: true };
        bool tripped = breakerState is { IsTripped: true };

        // Phase 3: Compounding Skill Loop — distill lessons from failed->resolved transitions (or unresolved failures)
        if (_skillStore != null && _options.EnableCompoundingSkillLoop)
        {
            var seenLessonIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (HardwareGateOutcome failure in pendingFailures)
            {
                MoatSkillLesson lesson = MoatLessonExtractor.ExtractFromOutcome(
                    failure,
                    succeeded ? lastPorterOutput : null,
                    request.Targets);
                if (seenLessonIds.Add(lesson.LessonId))
                {
                    extractedLessons.Add(lesson);
                    await _skillStore.RecordLessonAsync(lesson, ct).ConfigureAwait(false);
                    Telemetry.MoatLessonsExtractedCounter.Add(
                        1,
                        new KeyValuePair<string, object?>("category", lesson.Category.ToString()));
                    EventPublished?.Invoke(new AgentEvent(
                        Name,
                        "MoatLessonExtracted",
                        JsonSerializer.Serialize(lesson, AdkJsonContext.Default.MoatSkillLesson)));
                }
            }

            foreach (MoatSkillLesson applied in appliedLessons)
            {
                await _skillStore.RecordApplicationOutcomeAsync(applied.LessonId, succeeded, ct).ConfigureAwait(false);
            }
        }

        totalSw.Stop();

        string finalOutput = succeeded ? (lastPorterOutput ?? loopOutput) : loopOutput;
        var finalOutcomes = new List<HardwareGateOutcome>(compositeHook.LastOutcomes);

        var migrationResult = new MoatMigrationResult(
            TaskId: request.TaskId,
            Succeeded: succeeded,
            CircuitBreakerTripped: tripped,
            RepairAttempts: repairAttempt,
            FinalOutput: finalOutput,
            StageHistory: stageHistory,
            FinalGateOutcomes: finalOutcomes,
            ExtractedLessons: extractedLessons,
            AppliedLessons: appliedLessons,
            VerificationState: breakerState,
            TotalDurationMs: totalSw.Elapsed.TotalMilliseconds);

        LastResult = migrationResult;
        return migrationResult;
    }

    private static string BuildSkillQuery(MoatMigrationRequest request)
    {
        var sb = new StringBuilder();
        sb.Append(request.TargetRepository).Append(' ').Append(request.SourceSummary);
        foreach (string f in request.SourceFiles)
        {
            sb.Append(' ').Append(f);
        }
        foreach (HardwareTargetSpec t in request.Targets)
        {
            sb.Append(' ').Append(t.Architecture).Append(' ').Append(t.Platform);
        }
        return sb.ToString();
    }

    private static string BuildInitialPrompt(MoatMigrationRequest request, IReadOnlyList<MoatSkillLesson> appliedLessons)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[MOAT MIGRATION TASK: {request.TaskId}]");
        sb.AppendLine($"Target Repository: {request.TargetRepository}");
        if (request.SourceFiles.Count > 0)
        {
            sb.AppendLine($"Source Files: {string.Join(", ", request.SourceFiles)}");
        }
        if (request.Targets.Count > 0)
        {
            sb.Append("Hardware Targets: ");
            for (int i = 0; i < request.Targets.Count; i++)
            {
                HardwareTargetSpec t = request.Targets[i];
                if (i > 0) sb.Append(", ");
                sb.Append($"{t.TargetId}({t.Architecture}/wave{t.WavefrontSize}/{t.Platform})");
            }
            sb.AppendLine();
        }
        if (appliedLessons.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[COMPOUNDED SKILL LESSONS]");
            foreach (MoatSkillLesson lesson in appliedLessons)
            {
                sb.AppendLine($"- [{lesson.LessonId}] ({lesson.Category}) {lesson.RemediationRule}");
            }
        }
        sb.AppendLine();
        sb.AppendLine(request.SourceSummary);
        return sb.ToString();
    }

    private static string BuildReviewerInput(string migrationPlan, string porterOutput)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[MIGRATION PLAN]");
        sb.AppendLine(migrationPlan);
        sb.AppendLine();
        sb.AppendLine("[CANDIDATE PORTER OUTPUT]");
        sb.AppendLine(porterOutput);
        return sb.ToString();
    }

    private void EmitStageEvent(MoatRole role, string taskId, int attempt, bool succeeded)
    {
        Telemetry.MoatStageRunsCounter.Add(
            1,
            new KeyValuePair<string, object?>("pipeline", Name),
            new KeyValuePair<string, object?>("role", role.ToString()),
            new KeyValuePair<string, object?>("succeeded", succeeded));

        EventPublished?.Invoke(new AgentEvent(
            Name,
            "MoatStageCompleted",
            $"{{\"taskId\":\"{EscapeJson(taskId)}\",\"role\":\"{role}\",\"attempt\":{attempt},\"succeeded\":{(succeeded ? "true" : "false")}}}"));
    }

    private static string EscapeJson(string s)
        => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private sealed class RecordingStageAgent : IAgent
    {
        private readonly MoatRole _role;
        private readonly IAgent _inner;
        private readonly Func<int> _attemptSelector;
        private readonly Action<MoatRole, string, int, bool, string, double> _onCompleted;
        private readonly Func<string, string>? _transformInput;

        public string Name => _inner.Name;
        public string Description => _inner.Description;

        public RecordingStageAgent(
            MoatRole role,
            IAgent inner,
            Func<int> attemptSelector,
            Action<MoatRole, string, int, bool, string, double> onCompleted,
            Func<string, string>? transformInput = null)
        {
            _role = role;
            _inner = inner;
            _attemptSelector = attemptSelector;
            _onCompleted = onCompleted;
            _transformInput = transformInput;
        }

        public async Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            var sw = Stopwatch.StartNew();
            string input = _transformInput != null ? _transformInput(prompt) : prompt;
            string output = (await _inner.RunAsync(input, llmService, sessionId).ConfigureAwait(false)) ?? string.Empty;
            sw.Stop();
            _onCompleted(_role, _inner.Name, _attemptSelector(), true, output, sw.Elapsed.TotalMilliseconds);
            return output;
        }

        public IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        {
            string input = _transformInput != null ? _transformInput(prompt) : prompt;
            return _inner.RunStreamingAsync(input, llmService, sessionId);
        }
    }

    private sealed class RecordingVerificationHook : IVerificationHook
    {
        private readonly CompositeHardwareGateHook _inner;
        private readonly Action<VerificationResult, IReadOnlyList<HardwareGateOutcome>, double> _onEvaluated;

        public string Name => _inner.Name;

        public RecordingVerificationHook(
            CompositeHardwareGateHook inner,
            Action<VerificationResult, IReadOnlyList<HardwareGateOutcome>, double> onEvaluated)
        {
            _inner = inner;
            _onEvaluated = onEvaluated;
        }

        public async ValueTask<VerificationResult> VerifyAsync(VerificationContext context, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            VerificationResult result = await _inner.VerifyAsync(context, ct).ConfigureAwait(false);
            sw.Stop();
            _onEvaluated(result, _inner.LastOutcomes, sw.Elapsed.TotalMilliseconds);
            return result;
        }
    }
}
