using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Glacier.Agent;

public static class Telemetry
{
    public static readonly ActivitySource ActivitySource = new("Glacier.Agent");
    public static readonly Meter Meter = new("Glacier.Agent");

    // Metrics
    public static readonly Counter<long> TokenCounter = Meter.CreateCounter<long>("Glacier.Agent_tokens_total", "tokens", "Total tokens consumed by agents");
    public static readonly Counter<long> AgentRunsCounter = Meter.CreateCounter<long>("Glacier.Agent_agent_runs_total", "runs", "Total number of agent executions");
    public static readonly Counter<long> ToolExecutionCounter = Meter.CreateCounter<long>("Glacier.Agent_tool_executions_total", "calls", "Total number of tool calls");
    public static readonly Counter<long> VerificationAttemptsCounter = Meter.CreateCounter<long>("Glacier.Agent_verification_attempts_total", "attempts", "Total number of agent self-verification checks attempted");
    public static readonly Counter<long> VerificationPassesCounter = Meter.CreateCounter<long>("Glacier.Agent_verification_passes_total", "passes", "Total number of agent self-verification checks that passed");
    public static readonly Counter<long> VerificationFailuresCounter = Meter.CreateCounter<long>("Glacier.Agent_verification_failures_total", "failures", "Total number of agent self-verification checks that failed");
    public static readonly Counter<long> CircuitBreakerTripsCounter = Meter.CreateCounter<long>("Glacier.Agent_verification_circuit_breaker_trips_total", "trips", "Total number of times the consecutive verification retry circuit breaker tripped");
    public static readonly Counter<long> MoatStageRunsCounter = Meter.CreateCounter<long>("Glacier.Agent_moat_stage_runs_total", "runs", "Total number of MOAT pipeline role executions");
    public static readonly Counter<long> MoatHardwareGateChecksCounter = Meter.CreateCounter<long>("Glacier.Agent_moat_hardware_gate_checks_total", "checks", "Total number of MOAT hardware validation gate evaluations");
    public static readonly Counter<long> MoatLessonsExtractedCounter = Meter.CreateCounter<long>("Glacier.Agent_moat_lessons_extracted_total", "lessons", "Total number of MOAT compounding skill lessons extracted");
    public static readonly Counter<long> SearchSmugglingAlertsCounter = Meter.CreateCounter<long>("Glacier.Agent_search_smuggling_alerts_total", "alerts", "Total number of search queries flagged for potential hypothesis leakage");
    public static readonly Counter<long> LeadWorkerEscalationsCounter = Meter.CreateCounter<long>("Glacier.Agent_lead_worker_escalations_total", "escalations", "Total number of worker-to-lead model escalations");
    public static readonly Counter<long> RecipeRunsCounter = Meter.CreateCounter<long>("Glacier.Agent_recipe_runs_total", "runs", "Total number of declarative agent recipe executions");
    public static readonly Counter<long> OtlpSpansExportedCounter = Meter.CreateCounter<long>("Glacier.Agent_otlp_spans_exported_total", "spans", "Total number of trace spans exported over OTLP/HTTP");
}
