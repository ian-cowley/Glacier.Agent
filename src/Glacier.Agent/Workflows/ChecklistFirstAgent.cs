using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;

namespace Glacier.Agent.Workflows;

/// <summary>
/// Result emitted by an optional programmatic acceptance verifier inside <see cref="ChecklistFirstAgent"/>.
/// </summary>
public sealed record ChecklistVerificationOutcome(bool AllPassed, IReadOnlyList<string> FailedCriteria);

/// <summary>
/// Execution telemetry captured by <see cref="ChecklistFirstAgent.RunAsync"/>.
/// </summary>
public sealed class ChecklistFirstRunReport
{
    public List<string> ChecklistItems { get; set; } = [];
    public int RemediationRounds { get; set; }
    public bool AllCriteriaPassed { get; set; } = true;
    public List<string> FailedCriteria { get; set; } = [];
    public string FinalOutput { get; set; } = string.Empty;
}

/// <summary>
/// Two-phase verification-first workflow wrapper: forces the model to write a concrete acceptance
/// checklist ("what done means") before invoking tools or edits, then executes the inner
/// <see cref="IAgent"/> against that frozen checklist and runs optional remediation rounds.
/// </summary>
public sealed partial class ChecklistFirstAgent : IAgent
{
    private readonly IAgent _worker;
    private readonly string _plannerModel;
    private readonly int _maxRemediationRounds;
    private readonly Func<string, IReadOnlyList<string>, Task<ChecklistVerificationOutcome>>? _verifier;

    public string Name { get; }
    public string Description { get; }
    public ChecklistFirstRunReport? LastReport { get; private set; }

    public ChecklistFirstAgent(
        IAgent worker,
        string plannerModel,
        Func<string, IReadOnlyList<string>, Task<ChecklistVerificationOutcome>>? verifier = null,
        int maxRemediationRounds = 2,
        string? name = null,
        string? description = null)
    {
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        ArgumentException.ThrowIfNullOrWhiteSpace(plannerModel);
        if (maxRemediationRounds < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRemediationRounds), "maxRemediationRounds cannot be negative.");

        _plannerModel = plannerModel;
        _verifier = verifier;
        _maxRemediationRounds = maxRemediationRounds;
        Name = string.IsNullOrWhiteSpace(name) ? $"{worker.Name}-checklist" : name;
        Description = string.IsNullOrWhiteSpace(description)
            ? $"Checklist-first wrapper around {worker.Name}"
            : description;
    }

    public async Task<string> RunAsync(string prompt, ILlmService llmService, string? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(llmService);
        using var activity = Telemetry.ActivitySource.StartActivity($"ChecklistFirst {Name}");
        activity?.SetTag("agent.name", Name);
        activity?.SetTag("agent.planner_model", _plannerModel);

        // Phase 1: generate concrete acceptance checklist before execution
        var planReq = new LlmRequest
        {
            Model = _plannerModel,
            SystemInstruction = new LlmContent
            {
                Role = "system",
                Parts =
                {
                    new LlmPart
                    {
                        Text = "Before making any changes or calling tools, write a concise numbered checklist " +
                               "(3-7 concrete, verifiable items) describing exactly what 'done' means for this task. " +
                               "Output ONLY the numbered checklist."
                    }
                }
            },
            Contents = { LlmContent.User(prompt) }
        };

        LlmResponse planResp = await llmService.GenerateContentAsync(planReq).ConfigureAwait(false);
        List<string> checklist = ExtractChecklistItems(planResp.Content);

        var report = new ChecklistFirstRunReport { ChecklistItems = checklist };
        LastReport = report;

        // Phase 2: execute inner agent with frozen acceptance checklist
        string enrichedPrompt = FormatPromptWithChecklist(prompt, checklist);
        string output = await _worker.RunAsync(enrichedPrompt, llmService, sessionId).ConfigureAwait(false);
        report.FinalOutput = output;

        if (_verifier is null)
        {
            report.AllCriteriaPassed = true;
            return output;
        }

        ChecklistVerificationOutcome check = await _verifier(output, checklist).ConfigureAwait(false);
        report.AllCriteriaPassed = check.AllPassed;
        report.FailedCriteria = check.FailedCriteria.ToList();

        for (int round = 1; !check.AllPassed && round <= _maxRemediationRounds; round++)
        {
            report.RemediationRounds = round;
            string remediationPrompt = BuildRemediationPrompt(prompt, checklist, check.FailedCriteria, output);
            output = await _worker.RunAsync(remediationPrompt, llmService, sessionId).ConfigureAwait(false);
            report.FinalOutput = output;

            check = await _verifier(output, checklist).ConfigureAwait(false);
            report.AllCriteriaPassed = check.AllPassed;
            report.FailedCriteria = check.FailedCriteria.ToList();
        }

        return output;
    }

    public IAsyncEnumerable<string> RunStreamingAsync(string prompt, ILlmService llmService, string? sessionId = null)
        => RunStreamingAsync(prompt, llmService, sessionId, CancellationToken.None);

    public async IAsyncEnumerable<string> RunStreamingAsync(
        string prompt,
        ILlmService llmService,
        string? sessionId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string output = await RunAsync(prompt, llmService, sessionId).ConfigureAwait(false);
        yield return output;
    }

    public static List<string> ExtractChecklistItems(string? text)
    {
        var items = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return items;

        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            Match m = ChecklistItemRegex().Match(line);
            if (m.Success)
            {
                string item = m.Groups[1].Value.Trim();
                if (item.Length > 0) items.Add(item);
            }
        }

        return items;
    }

    private static string FormatPromptWithChecklist(string prompt, List<string> checklist)
    {
        if (checklist.Count == 0) return prompt;
        var sb = new StringBuilder();
        sb.AppendLine(prompt);
        sb.AppendLine();
        sb.AppendLine("Acceptance checklist (verify every item before concluding):");
        for (int i = 0; i < checklist.Count; i++)
        {
            sb.Append(i + 1).Append(". [ ] ").AppendLine(checklist[i]);
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildRemediationPrompt(
        string originalPrompt,
        List<string> checklist,
        IReadOnlyList<string> failedCriteria,
        string previousOutput)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Previous attempt failed acceptance verification.");
        sb.AppendLine("Original task:");
        sb.AppendLine(originalPrompt);
        sb.AppendLine();
        sb.AppendLine("Failed acceptance criteria:");
        for (int i = 0; i < failedCriteria.Count; i++)
        {
            sb.Append("- ").AppendLine(failedCriteria[i]);
        }
        sb.AppendLine();
        sb.AppendLine($"Checklist items ({checklist.Count}): {string.Join(" | ", checklist)}");
        sb.AppendLine($"Previous output preview: {(previousOutput.Length > 300 ? previousOutput[..297] + "..." : previousOutput)}");
        sb.AppendLine("Fix every failed criterion and return the verified result.");
        return sb.ToString().TrimEnd();
    }

    [GeneratedRegex(@"^(?:\d+[\.\)]|[-*]\s*(?:\[[ xX]\])?)\s+(.+)$")]
    private static partial Regex ChecklistItemRegex();
}
