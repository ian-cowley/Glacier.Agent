namespace Glacier.Agent;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Pluggable hardware or hygiene validation gate used by MOAT verification pipelines.
/// </summary>
public interface IHardwareValidationGate
{
    string Name { get; }
    HardwareGateKind Kind { get; }
    ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default);
}

/// <summary>
/// Delegate-backed implementation of <see cref="IHardwareValidationGate"/> with zero reflection.
/// </summary>
public sealed class DelegateHardwareValidationGate : IHardwareValidationGate
{
    private readonly Func<HardwareGateContext, CancellationToken, ValueTask<HardwareGateOutcome>> _handler;

    public string Name { get; }
    public HardwareGateKind Kind { get; }

    public DelegateHardwareValidationGate(
        string name,
        HardwareGateKind kind,
        Func<HardwareGateContext, CancellationToken, ValueTask<HardwareGateOutcome>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Kind = kind;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
        => _handler(context, ct);

    public static DelegateHardwareValidationGate Create(
        string name,
        HardwareGateKind kind,
        Func<HardwareGateContext, HardwareGateOutcome> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new DelegateHardwareValidationGate(name, kind, (ctx, _) => ValueTask.FromResult(handler(ctx)));
    }

    public static DelegateHardwareValidationGate CreateAsync(
        string name,
        HardwareGateKind kind,
        Func<HardwareGateContext, CancellationToken, ValueTask<HardwareGateOutcome>> handler)
        => new(name, kind, handler);
}
