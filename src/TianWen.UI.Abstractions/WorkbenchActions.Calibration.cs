using System;
using System.Threading;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// Calibrate's inspection (#1644): the frame group panels say which masters the lights take and which lights take the darks, flats and bias.
// Every choice and every reason is the Lib's (CalibrationInspector, which asks the stack's own StackCalibration); this file asks for it off the
// render thread and hands the answer to the frame thread.
public sealed partial class WorkbenchActions
{
    private int _calibrationGeneration;

    /// <summary>A press on the Calibration line of the Lights panel: shows the masters and their reasons, or folds them back to one line a group.</summary>
    public void ToggleCalibration()
    {
        state.CalibrationOpen = !state.CalibrationOpen;
        state.NeedsRedraw = true;
    }

    /// <summary>
    /// Reads what the frame group panels show of calibration, off the render thread. A read answered after a newer one was asked for is dropped.
    /// It reads the file headers of the capture, so it is asked when a group is selected and when the capture's kinds change, never per frame.
    /// </summary>
    public void RequestCalibration()
    {
        if (state.View is not { } view || CaptureFolderOf(view) is null)
        {
            return;
        }

        var folder = view.Folder;
        var generation = Interlocked.Increment(ref _calibrationGeneration);
        state.Calibrating = true;
        state.CalibrationRefusal = null;
        state.NeedsRedraw = true;
        tracker.RunGuarded(async ct =>
        {
            var answer = await CalibrationInspector.InspectAsync(folder, null, ct);
            HandToFrame(() =>
            {
                if (generation != Volatile.Read(ref _calibrationGeneration))
                {
                    return;
                }

                state.Calibrating = false;
                state.Calibration = answer.Inspection;
                state.CalibrationRefusal = answer.Refusal;
            });
        }, appToken, logger, "Inspect the calibration of the capture",
            onError: ex => HandToFrame(() =>
            {
                if (generation == Volatile.Read(ref _calibrationGeneration))
                {
                    state.Calibrating = false;
                    state.CalibrationRefusal = $"The calibration was not inspected: {ex.Message}";
                }
            }),
            onFinally: () => state.NeedsRedraw = true);
    }
}
