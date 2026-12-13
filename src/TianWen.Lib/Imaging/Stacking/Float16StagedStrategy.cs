using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>Kept so a consumer of the published <c>TianWen.Lib</c> still compiles. Holds no logic: every call goes to <see cref="StagedStrategy.Float16(IntegrationCostModel?)"/>.</summary>
[Obsolete("Use StagedStrategy.Float16")]
public sealed class Float16StagedStrategy : IIntegrationStrategy
{
    private readonly StagedStrategy _inner;

    public Float16StagedStrategy(IntegrationCostModel? costs = null) => _inner = StagedStrategy.Float16(costs);

    public IntegrationStrategyKind Kind => _inner.Kind;

    public double FidelityScore => _inner.FidelityScore;

    public bool SupportsLiveStacking => _inner.SupportsLiveStacking;

    public StrategyFit Evaluate(IntegrationProbe probe, ResourceBudget budget) => _inner.Evaluate(probe, budget);

    public ValueTask<IntegrationResult> RunAsync(IntegrationJob job, CancellationToken ct) => _inner.RunAsync(job, ct);
}
