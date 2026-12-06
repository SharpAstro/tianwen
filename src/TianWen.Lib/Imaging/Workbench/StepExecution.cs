using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>What one call of an operation came to.</summary>
/// <param name="Outcome">Whether it succeeded, and why not.</param>
/// <param name="Named">The results a run that names its own results gave (<see cref="IRunNamedOperation"/>); empty for every other kind.</param>
public readonly record struct StepRunResult(OperationOutcome Outcome, ImmutableArray<NamedResult> Named)
{
    /// <summary>A call that gave one outcome and no named results.</summary>
    public static StepRunResult Of(OperationOutcome outcome) => new(outcome, []);
}

/// <summary>
/// The one routine that calls an operation for a step, whatever its kind. <see cref="WorkbenchRunner"/> calls it for the
/// step it runs in this process (and stages and commits around it), and <c>tianwen workbench step</c> calls it for the
/// step it runs in a worker process, so the two reach the same method of the operation and cannot differ.
/// </summary>
/// <remarks>
/// The kind is told by the interfaces the operation implements, in the order the runner has always asked them: a finding,
/// a joint run, a run that names its results, a run with several results, else the plain one. A derived operation is
/// called by its plain routine (the file a person asks for); making its result in memory is the runner's own business.
/// </remarks>
public static class StepExecution
{
    /// <summary>
    /// Calls <paramref name="operation"/> for one step.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="canonicalSettings">The settings, as <see cref="IOperation.TryReadSettings"/> answered them.</param>
    /// <param name="inputs">The inputs, as the operation's kind takes them (the members of the run for a joint one).</param>
    /// <param name="outputs">Where the results go: one place, whose <see cref="StepOutputs.Path"/> is the result's file, the finding's
    /// file or the run's folder by kind and whose <see cref="StepOutputs.Extra"/> names the extra results of a run with several; a joint
    /// run has one place for each member, in the members' order.</param>
    /// <param name="say">Takes each line the operation reports, or null.</param>
    /// <param name="progress">Where a fraction is reported, by the kinds whose routine takes one; null for none.</param>
    /// <param name="cancellationToken">Ends the work.</param>
    public static async ValueTask<StepRunResult> RunAsync(IOperation operation, string canonicalSettings, IReadOnlyList<OperationInput> inputs,
        IReadOnlyList<StepOutputs> outputs, Action<string>? say, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(outputs);
        if (outputs.Count == 0)
        {
            return StepRunResult.Of(OperationOutcome.BadInput($"'{operation.Description.Id}' was given no place for its result"));
        }

        switch (operation)
        {
            case IFindingOperation finder:
                return StepRunResult.Of(await finder.FindAsync(canonicalSettings, inputs, outputs[0].Path, say, progress, cancellationToken));
            case IJointOperation joint:
                return StepRunResult.Of(await joint.RunJointAsync(canonicalSettings, inputs, outputs, say, cancellationToken));
            case IRunNamedOperation named:
            {
                var ran = await named.RunIntoAsync(canonicalSettings, inputs, outputs[0].Path, say, progress, cancellationToken);
                return new StepRunResult(ran.Outcome, ran.Results.IsDefault ? [] : ran.Results);
            }
            case IMultiResultOperation several:
                return StepRunResult.Of(await several.RunAsync(canonicalSettings, inputs, outputs[0], say, cancellationToken));
            default:
                return StepRunResult.Of(await operation.RunAsync(canonicalSettings, inputs, outputs[0].Path, say, progress, cancellationToken));
        }
    }
}
