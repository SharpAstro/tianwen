using System;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>Kept so a consumer of the published <c>TianWen.Lib</c> still compiles. Holds no logic: every call goes to <see cref="StagedStrategy.Footprint(IntegrationCostModel?, double)"/>.</summary>
[Obsolete("Use StagedStrategy.Footprint")]
public sealed class FootprintStagedStrategy : IIntegrationStrategy
{
    private readonly StagedStrategy _inner;

    /// <param name="costs">Cost-model coefficients (default ok).</param>
    /// <param name="footprintFraction">Average per-frame non-NaN coverage as a fraction of the canvas.</param>
    public FootprintStagedStrategy(IntegrationCostModel? costs = null, double footprintFraction = 0.92)
        => _inner = StagedStrategy.Footprint(costs, footprintFraction);

    public IntegrationStrategyKind Kind => _inner.Kind;

    public double FidelityScore => _inner.FidelityScore;

    public bool SupportsLiveStacking => _inner.SupportsLiveStacking;

    public StrategyFit Evaluate(IntegrationProbe probe, ResourceBudget budget) => _inner.Evaluate(probe, budget);

    public ValueTask<IntegrationResult> RunAsync(IntegrationJob job, CancellationToken ct) => _inner.RunAsync(job, ct);
}
