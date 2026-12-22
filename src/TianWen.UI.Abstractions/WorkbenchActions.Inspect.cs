using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DIR.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// Inspect (#1644): the Lights group's panel. Every number and verdict is the Lib's (LightInspector, LightHandEdits); this file routes
// presses to them, keeps the selection and the blink, and never reads a pixel or a file on the render thread.
public sealed partial class WorkbenchActions
{
    /// <summary>How long Play shows each light before the next.</summary>
    public static readonly TimeSpan BlinkInterval = TimeSpan.FromMilliseconds(700);

    /// <summary>The longest a Play runs unattended; it ends sooner with the panel, a Stop or the app.</summary>
    public static readonly TimeSpan BlinkMostTime = TimeSpan.FromMinutes(10);

    private CancellationTokenSource? _blinkCts;
    private int _inspectGeneration;

    /// <summary>The lights in the order the table shows them: each group's rows sorted by the chosen column.</summary>
    public ImmutableArray<InspectedLight> InspectedInOrder()
        => [.. state.Inspection.SelectMany(group => WorkbenchInspectTable.Sorted(group.Rows, state.InspectSort, state.InspectDescending))];

    /// <summary>
    /// Reads what Inspect shows, off the render thread: before a stack from the readings the window's grading run found
    /// (<see cref="WorkbenchState.LightReadings"/>; a light it has not reached yet reads unmeasured, and its end asks again), after one from
    /// what the stack recorded. No pixel is read here, so a look at the lights or a Reject or Restore costs a header walk, never a grading.
    /// A read that is answered after a newer one was asked for is dropped.
    /// </summary>
    public void RequestInspection()
    {
        if (state.View is not { } view || CaptureFolderOf(view) is null)
        {
            return;
        }

        var folder = view.Folder;
        var readings = state.LightReadings;
        var generation = Interlocked.Increment(ref _inspectGeneration);
        state.Inspecting = true;
        state.InspectRefusal = null;
        state.NeedsRedraw = true;
        tracker.RunGuarded(async ct =>
        {
            var answer = await LightInspector.InspectAsync(folder, runner, null, grade: false, readings, cancellationToken: ct);
            HandToFrame(() =>
            {
                if (generation != Volatile.Read(ref _inspectGeneration))
                {
                    return;
                }

                state.Inspecting = false;
                state.Inspection = answer.Groups;
                state.InspectRefusal = answer.Refusal;
                var shown = InspectedInOrder().Select(static row => row.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
                state.InspectSelected = [.. state.InspectSelected.Where(shown.Contains)];
                if (state.InspectCurrent is { } current && !shown.Contains(current))
                {
                    state.InspectCurrent = null;
                }
            });
        }, appToken, logger, "Inspect the lights of the capture",
            onError: ex => HandToFrame(() =>
            {
                if (generation == Volatile.Read(ref _inspectGeneration))
                {
                    state.Inspecting = false;
                    state.InspectRefusal = $"The lights were not inspected: {ex.Message}";
                }
            }),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>A header press: sorts by <paramref name="column"/>, and a second press on the same column turns the order round.</summary>
    public void SortInspect(InspectColumn column)
    {
        state.InspectDescending = state.InspectSort == column && !state.InspectDescending;
        state.InspectSort = column;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// A press on a light: plain selects it alone and shows it on the canvas, Shift extends the selection from the last pressed light
    /// through the shown order, Ctrl adds the light or takes it off.
    /// </summary>
    public void SelectInspected(string place, InputModifier modifiers)
    {
        var order = InspectedInOrder().Select(static row => row.Place).ToList();
        if ((modifiers & InputModifier.Shift) != 0 && state.InspectAnchor is { } anchor
            && order.FindIndex(each => string.Equals(each, anchor, StringComparison.OrdinalIgnoreCase)) is >= 0 and var fromAt
            && order.FindIndex(each => string.Equals(each, place, StringComparison.OrdinalIgnoreCase)) is >= 0 and var toAt)
        {
            state.InspectSelected = [.. order.Skip(Math.Min(fromAt, toAt)).Take(Math.Abs(toAt - fromAt) + 1)];
        }
        else if ((modifiers & InputModifier.Ctrl) != 0)
        {
            state.InspectSelected = state.InspectSelected.Contains(place, StringComparer.OrdinalIgnoreCase)
                ? [.. state.InspectSelected.Where(each => !string.Equals(each, place, StringComparison.OrdinalIgnoreCase))]
                : state.InspectSelected.Add(place);
            state.InspectAnchor = place;
        }
        else
        {
            state.InspectSelected = [place];
            state.InspectAnchor = place;
        }

        ShowInspected(place);
    }

    private void ShowInspected(string place)
    {
        // What the last Reject or Restore was refused for is said until the next look at a light.
        state.HandRefusal = null;
        state.InspectCurrent = place;
        if (state.View is { } view && CaptureFolderOf(view) is { } capture)
        {
            ShowFrameFile(Path.Combine(capture, place.Replace('/', Path.DirectorySeparatorChar)));
        }

        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Blink by hand: shows the light <paramref name="step"/> places on from the current one in the shown order (-1 back, 1 forward), wrapping
    /// round at either end. With none current it starts at the first (forward) or the last (back).
    /// </summary>
    public void StepBlink(int step)
    {
        var order = InspectedInOrder();
        if (order.IsEmpty)
        {
            return;
        }

        var at = state.InspectCurrent is { } current
            ? order.IndexOf(order.FirstOrDefault(row => string.Equals(row.Place, current, StringComparison.OrdinalIgnoreCase)))
            : -1;
        var next = at < 0 ? (step >= 0 ? 0 : order.Length - 1) : (((at + step) % order.Length) + order.Length) % order.Length;
        state.InspectSelected = [order[next].Place];
        state.InspectAnchor = order[next].Place;
        state.InspectScrollToCurrent = true;
        ShowInspected(order[next].Place);
    }

    /// <summary>Starts Play: steps forward every <see cref="BlinkInterval"/> on the app's clock until Stop, the panel ending, the app ending or <see cref="BlinkMostTime"/>.</summary>
    public void PlayBlink()
    {
        if (state.BlinkPlaying || InspectedInOrder().IsEmpty)
        {
            return;
        }

        var own = CancellationTokenSource.CreateLinkedTokenSource(appToken);
        _blinkCts = own;
        state.BlinkPlaying = true;
        state.NeedsRedraw = true;
        tracker.RunGuarded(async ct =>
        {
            using var deadline = timeProvider.CancelAfter(BlinkMostTime);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, own.Token, deadline.Token);
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    await timeProvider.SleepAsync(BlinkInterval, linked.Token);
                    HandToFrame(() =>
                    {
                        if (!own.IsCancellationRequested)
                        {
                            StepBlink(1);
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // Stop, the panel ending, the app or the deadline: the loop ends, which is the point.
            }
        }, appToken, logger, "Blink through the inspected lights",
            onError: static _ => { },
            onFinally: () => HandToFrame(() =>
            {
                if (ReferenceEquals(_blinkCts, own))
                {
                    _blinkCts = null;
                    state.BlinkPlaying = false;
                }

                own.Dispose();
            }));
    }

    /// <summary>Ends a Play; the light shown stays on the canvas.</summary>
    public void StopBlink()
    {
        _blinkCts?.Cancel();
        state.BlinkPlaying = false;
        state.NeedsRedraw = true;
    }

    /// <summary>Leaves the selected lights out of the stack by hand, through <see cref="LightHandEdits.RejectAsync(string, OperationCatalog, System.Collections.Generic.IReadOnlyList{string}, CancellationToken)"/>, one write a press.</summary>
    public void RejectSelected() => ChangeByHand(reject: true);

    /// <summary>Puts the selected lights back, through <see cref="LightHandEdits.RestoreAsync(string, OperationCatalog, System.Collections.Generic.IReadOnlyList{string}, CancellationToken)"/>, one write a press.</summary>
    public void RestoreSelected() => ChangeByHand(reject: false);

    /// <summary>Why Reject is not offered now, or null when it is.</summary>
    public string? RejectWaits => HandEditWaits(WorkbenchInspectTable.CanReject, "Select a light that is not left out by you");

    /// <summary>Why Restore is not offered now, or null when it is.</summary>
    public string? RestoreWaits => HandEditWaits(WorkbenchInspectTable.CanRestore, "Select a light that is left out");

    private string? HandEditWaits(Func<InspectedLight, bool> can, string nothing)
    {
        if (_jobs.IsRunning)
        {
            return "A run is under way; change the lights when it ends";
        }

        var chosen = SelectedInspected();
        return chosen.IsEmpty ? "Select the lights first (click a row, Shift or Ctrl to add more)" : chosen.Any(can) ? null : nothing;
    }

    private ImmutableArray<InspectedLight> SelectedInspected()
        => [.. InspectedInOrder().Where(row => state.InspectSelected.Contains(row.Place, StringComparer.OrdinalIgnoreCase))];

    private void ChangeByHand(bool reject)
    {
        if (_jobs.IsRunning || state.View is not { } view)
        {
            return;
        }

        var places = SelectedInspected().Where(reject ? WorkbenchInspectTable.CanReject : WorkbenchInspectTable.CanRestore).Select(static row => row.Place).ToList();
        if (places.Count == 0)
        {
            return;
        }

        state.HandRefusal = null;
        ChangeProject(view.Folder, reject ? "Leave lights out of the stack by hand" : "Put lights back into the stack", async ct =>
        {
            // Every selected light in one change of the project: one write a press, whatever the selection.
            var result = reject
                ? await LightHandEdits.RejectAsync(view.Folder, catalog, places, ct)
                : await LightHandEdits.RestoreAsync(view.Folder, catalog, places, ct);
            return result.Refusal is { } why ? () => Refused(why) : Changed;
        }, Refused);

        // The stack step's settings changed, so its key did: the project is read again and the step shows as not run yet.
        void Changed()
        {
            RequestInspection();
            ReadAgain(view.Folder);
        }

        // A light the project does not know may be one that is no longer in the capture: what the folder holds is read again too.
        void Refused(string why)
        {
            state.HandRefusal = $"The lights were not {(reject ? "left out" : "put back")}: {why}";
            RequestFrames(view, force: true);
            Changed();
        }
    }

    // The panel ended (another group or a step was selected): a Play ends with it.
    private void EndInspect() => StopBlink();
}
