using System;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Gives the embedded viewer the picture the guided screen wants (<see cref="WorkbenchActions.Wanted"/>), between frames: the
/// original or a step's result is one file request, and a comparison is two in order, so that the viewer's own
/// <see cref="SplitCompareController"/> compares them.
/// </summary>
/// <remarks>
/// A comparison opens the step's input and waits until the viewer has loaded and uploaded it; only then does it turn the split on, ask the
/// viewer to keep the picture on show as its left half (<see cref="ViewerState.RetainBeforePixelsRequested"/>, consumed by the upload that
/// replaces it) and open the result. The split is on first because that upload then moves the input's textures aside; for a split that is off it
/// lets them go, and they would be read and uploaded once more. No divider is drawn until there is something on either side of it, and where
/// there cannot be, the screen says why. What
/// the viewer has been given is remembered by file, so a status that changes nothing about the picture asks for nothing.
/// </remarks>
internal sealed class WorkbenchViewDriver<TSurface>(
    WorkbenchActions actions,
    ViewerState viewerState,
    ViewerController controller,
    ImageRendererBase<TSurface> viewer)
{
    private WorkbenchShown? _shown;
    private string? _displayed;
    private int _stage;

    /// <summary>One step of the loop, after the viewer's file request was handled for this frame.</summary>
    public void Advance()
    {
        if (actions.Wanted() is not { } want)
        {
            return;
        }

        if (!Equals(want, _shown))
        {
            Begin(want);
            return;
        }

        if (_stage == 0 || !ViewerIdle)
        {
            return;
        }

        if (_stage == 1 && want.File is { } result)
        {
            if (!viewer.Split.IsOn)
            {
                viewer.Split.Toggle(hasBeforePixels: true);
            }

            viewerState.RetainBeforePixelsRequested = true;
            Request(result);
            _stage = 2;
        }
        else if (viewer.BeforeRefusal is { } why)
        {
            // The person gets the result alone, so say so instead of leaving a Comparison that shows nothing to compare.
            _stage = 0;
            actions.NoteComparisonRefused(why);
        }
    }

    /// <summary>
    /// True when <see cref="Advance"/> has the next step of a comparison to take: its input is on the card, so the result can be asked for, or the viewer has said
    /// that it cannot compare.
    /// </summary>
    /// <remarks>The upload that ends the first step is a frame's own work and asks for no other frame, so an idle window took the second step with the next move of
    /// the mouse, or when the input's stars had been counted.</remarks>
    public bool WantsFrame => _stage != 0 && ViewerIdle && _shown is { } shown && Equals(actions.Wanted(), shown)
        && (viewer.BeforeRefusal is not null || (_stage == 1 && shown.File is not null));

    // Loaded, uploaded and nothing asked for: the pixels on show are the ones last requested.
    private bool ViewerIdle => viewerState.RequestedFilePath is null && !controller.IsLoadPending && !controller.TextureUploadWantsFrame;

    private void Begin(WorkbenchShown want)
    {
        _shown = want;
        _stage = 0;
        actions.NoteComparisonRefused(null);
        if (viewer.Split.IsOn)
        {
            viewer.Split.Toggle(hasBeforePixels: false);
        }

        viewer.DropBefore();
        viewerState.RetainBeforePixelsRequested = false;
        if (want.Kind is WorkbenchViewKind.Comparison)
        {
            if (want.Input is { } input)
            {
                Request(input);
                _stage = 1;
            }
        }
        else if (want.File is { } file)
        {
            Request(file);
        }
    }

    private void Request(string file)
    {
        if (!string.Equals(_displayed, file, StringComparison.OrdinalIgnoreCase))
        {
            _displayed = file;
            viewerState.RequestedFilePath = file;
        }
    }
}
