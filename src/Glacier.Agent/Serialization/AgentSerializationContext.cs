using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using Glacier.Agent.Llm;
using Glacier.Agent.Recipes;
using Glacier.Agent.Reporting;
using Glacier.Agent.Sandbox;
using Glacier.Agent.Tools;
using Glacier.Agent.Verification;
using Glacier.Agent.Workflows;

namespace Glacier.Agent.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(List<LlmContent>))]
[JsonSerializable(typeof(LlmContent))]
[JsonSerializable(typeof(LlmPart))]
[JsonSerializable(typeof(LlmInlineData))]
[JsonSerializable(typeof(LlmFunctionCall))]
[JsonSerializable(typeof(LlmFunctionResponse))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(VerificationStatus))]
[JsonSerializable(typeof(CircuitBreakerStatus))]
[JsonSerializable(typeof(VerificationIssue))]
[JsonSerializable(typeof(List<VerificationIssue>))]
[JsonSerializable(typeof(VerificationResult))]
[JsonSerializable(typeof(List<VerificationResult>))]
[JsonSerializable(typeof(VerificationContext))]
[JsonSerializable(typeof(VerificationCircuitBreakerState))]
[JsonSerializable(typeof(VerificationEventPayload))]
[JsonSerializable(typeof(ToolErrorPayload))]
[JsonSerializable(typeof(VerificationFeedbackPayload))]
[JsonSerializable(typeof(SelfVerificationToolArgs))]
[JsonSerializable(typeof(ConsultArchitectArgs))]
[JsonSerializable(typeof(ConsultArchitectResult))]
[JsonSerializable(typeof(SandboxOptions))]
[JsonSerializable(typeof(SandboxExecutionResult))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(OpenAiModelsListResponse))]
[JsonSerializable(typeof(GeminiGenerateResponse))]
[JsonSerializable(typeof(List<GeminiGenerateResponse>))]
[JsonSerializable(typeof(StrixTeamStatus))]
[JsonSerializable(typeof(StrixTeamMemberStatus))]
[JsonSerializable(typeof(StrixTeamReloadRequest))]
[JsonSerializable(typeof(StrixTeamReloadResponse))]
[JsonSerializable(typeof(StrixTeamMessage))]
[JsonSerializable(typeof(StrixTeamToolTaskInput))]
[JsonSerializable(typeof(StrixTeamDispatchTask))]
[JsonSerializable(typeof(StrixTeamDispatchRequest))]
[JsonSerializable(typeof(StrixTeamTokenUsage))]
[JsonSerializable(typeof(StrixTeamDispatchTaskResult))]
[JsonSerializable(typeof(StrixTeamSynthesisResult))]
[JsonSerializable(typeof(StrixTeamNeuraleseTaskMetrics))]
[JsonSerializable(typeof(StrixTeamNeuraleseMetrics))]
[JsonSerializable(typeof(StrixTeamDispatchResponse))]
[JsonSerializable(typeof(StrixTeamDispatchToolArgs))]
[JsonSerializable(typeof(StrixTeamStreamStartTask))]
[JsonSerializable(typeof(StrixTeamStreamStartPayload))]
[JsonSerializable(typeof(StrixTeamStreamWorkerDonePayload))]
[JsonSerializable(typeof(StrixTeamStreamSynthesisStartPayload))]
[JsonSerializable(typeof(HardwareGateKind))]
[JsonSerializable(typeof(WorkingSetMode))]
[JsonSerializable(typeof(HardwareTargetPlatform))]
[JsonSerializable(typeof(HardwareTargetSpec))]
[JsonSerializable(typeof(List<HardwareTargetSpec>))]
[JsonSerializable(typeof(KernelShapeSpec))]
[JsonSerializable(typeof(List<KernelShapeSpec>))]
[JsonSerializable(typeof(NumericalParityThresholds))]
[JsonSerializable(typeof(NumericalParityMetrics))]
[JsonSerializable(typeof(HoldoutParityThresholds))]
[JsonSerializable(typeof(HoldoutParityShapeOutcome))]
[JsonSerializable(typeof(List<HoldoutParityShapeOutcome>))]
[JsonSerializable(typeof(HoldoutParityReport))]
[JsonSerializable(typeof(BenchmarkTimingPair))]
[JsonSerializable(typeof(List<BenchmarkTimingPair>))]
[JsonSerializable(typeof(BenchmarkSignificanceReport))]
[JsonSerializable(typeof(RooflineSanityReport))]
[JsonSerializable(typeof(DiffHygienePolicy))]
[JsonSerializable(typeof(SingleFileDiffPolicy))]
[JsonSerializable(typeof(DiffHygieneReport))]
[JsonSerializable(typeof(HardwareGateOutcome))]
[JsonSerializable(typeof(List<HardwareGateOutcome>))]
[JsonSerializable(typeof(MoatRole))]
[JsonSerializable(typeof(MoatFailureCategory))]
[JsonSerializable(typeof(MoatSkillLesson))]
[JsonSerializable(typeof(List<MoatSkillLesson>))]
[JsonSerializable(typeof(MoatLessonCatalog))]
[JsonSerializable(typeof(MoatStageRecord))]
[JsonSerializable(typeof(List<MoatStageRecord>))]
[JsonSerializable(typeof(MoatMigrationRequest))]
[JsonSerializable(typeof(MoatMigrationResult))]
[JsonSerializable(typeof(GenerateImageToolArgs))]
[JsonSerializable(typeof(SpeakTextToolArgs))]
[JsonSerializable(typeof(TranscribeAudioToolArgs))]
[JsonSerializable(typeof(EmbedMediaToolArgs))]
[JsonSerializable(typeof(LocalMediaToolResponse))]
[JsonSerializable(typeof(OpenAiImageGenerationWireRequest))]
[JsonSerializable(typeof(OpenAiSpeechWireRequest))]
[JsonSerializable(typeof(OpenAiEmbeddingWireRequest))]
[JsonSerializable(typeof(SearchSmugglingSeverity))]
[JsonSerializable(typeof(SearchSmugglingOptions))]
[JsonSerializable(typeof(SearchSmugglingAuditResult))]
[JsonSerializable(typeof(List<SearchSmugglingAuditResult>))]
[JsonSerializable(typeof(AgentRecipe))]
[JsonSerializable(typeof(RecipeParameterSpec))]
[JsonSerializable(typeof(List<RecipeParameterSpec>))]
[JsonSerializable(typeof(RecipeMcpServerSpec))]
[JsonSerializable(typeof(List<RecipeMcpServerSpec>))]
[JsonSerializable(typeof(LeadWorkerEscalationEvent))]
[JsonSerializable(typeof(List<LeadWorkerEscalationEvent>))]
[JsonSerializable(typeof(LeadWorkerRunReport))]
[JsonSerializable(typeof(BenchSlipVerdict))]
[JsonSerializable(typeof(BenchSlipTaskCategory))]
[JsonSerializable(typeof(BenchSlipRunSample))]
[JsonSerializable(typeof(List<BenchSlipRunSample>))]
[JsonSerializable(typeof(BenchSlipVariantSummary))]
[JsonSerializable(typeof(BenchSlipComparisonReport))]
[JsonSerializable(typeof(BenchSlipJsonlRecord))]
[JsonSerializable(typeof(ChecklistFirstRunReport))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(HtmlWorkbenchSpan))]
[JsonSerializable(typeof(List<HtmlWorkbenchSpan>))]
[JsonSerializable(typeof(HtmlWorkbenchCodeNode))]
[JsonSerializable(typeof(List<HtmlWorkbenchCodeNode>))]
[JsonSerializable(typeof(HtmlWorkbenchCodeEdge))]
[JsonSerializable(typeof(List<HtmlWorkbenchCodeEdge>))]
[JsonSerializable(typeof(HtmlWorkbenchRoutingDecision))]
[JsonSerializable(typeof(List<HtmlWorkbenchRoutingDecision>))]
[JsonSerializable(typeof(HtmlWorkbenchReport))]
public partial class AdkJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(List<LlmContent>))]
[JsonSerializable(typeof(LlmInlineData))]
[JsonSerializable(typeof(VerificationResult))]
[JsonSerializable(typeof(SandboxExecutionResult))]
[JsonSerializable(typeof(MoatLessonCatalog))]
[JsonSerializable(typeof(MoatMigrationResult))]
public partial class AdkIndentedJsonContext : JsonSerializerContext
{
}

internal sealed class PooledByteBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[]? _buffer;
    private int _written;

    public PooledByteBufferWriter(int initialCapacity = 1024)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));
    }

    public ReadOnlyMemory<byte> WrittenMemory
    {
        get
        {
            byte[] buf = _buffer ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
            return buf.AsMemory(0, _written);
        }
    }

    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            byte[] buf = _buffer ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
            return buf.AsSpan(0, _written);
        }
    }

    public void Reset() => _written = 0;

    public void Advance(int count)
    {
        byte[] buf = _buffer ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        if (count < 0 || _written + count > buf.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        byte[] buf = EnsureCapacity(sizeHint);
        return buf.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        byte[] buf = EnsureCapacity(sizeHint);
        return buf.AsSpan(_written);
    }

    private byte[] EnsureCapacity(int sizeHint)
    {
        byte[] buf = _buffer ?? throw new ObjectDisposedException(nameof(PooledByteBufferWriter));
        int needed = Math.Max(sizeHint, 1);
        if (buf.Length - _written >= needed)
        {
            return buf;
        }

        int newSize = Math.Max(buf.Length * 2, _written + needed);
        byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
        buf.AsSpan(0, _written).CopyTo(next);
        ArrayPool<byte>.Shared.Return(buf);
        _buffer = next;
        return next;
    }

    public void Dispose()
    {
        byte[]? buf = Interlocked.Exchange(ref _buffer, null);
        if (buf != null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
