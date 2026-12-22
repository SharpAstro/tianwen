using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Workbench;

namespace TianWen.UI.Abstractions;

// The two pages of New project (#2553, sections 1 and 2): what is in the capture folder, then which workflow to start from.
// Every answer is the Lib routine's (CaptureDetection, WorkbenchProjects.ReassignAsync, BuiltInWorkflows, WorkbenchWorkflows.ApplyAsync),
// asked off the render thread, and the page shows what came back, never what was clicked.
public sealed partial class WorkbenchActions
{
    /// <summary>The kinds the "Is" dropdown offers, in the Lib's order, as a person reads them; the first entry takes a reassignment back.</summary>
    public static ImmutableArray<(string Label, FrameType? Kind)> KindChoices { get; } =
    [
        ("Detected", null),
        .. TianWen.Lib.Imaging.Stacking.FrameReassignment.Kinds.Select(static kind => (KindLabel(kind), (FrameType?)kind)),
    ];

    /// <summary>The words for a kind of frame as the table and its dropdown say them.</summary>
    public static string KindLabel(FrameType kind) => kind switch
    {
        FrameType.Light => "Light",
        FrameType.Dark => "Dark",
        FrameType.Flat => "Flat",
        FrameType.Bias => "Bias",
        FrameType.DarkFlat => "Dark flat",
        FrameType.None => "Leave out",
        _ => kind.ToString(),
    };

    /// <summary>Starts the New project pages on <paramref name="captureFolder"/>: its project is made in its workdir, then the folder is detected.</summary>
    private async Task StartImportAsync(string captureFolder, CancellationToken ct)
    {
        var made = await WorkbenchProjects.NewAsync(captureFolder, ct);
        if (made.Refusal is { } refusal)
        {
            HandToFrame(() => state.NewProjectRefusal = $"No project was created: {refusal}");
            return;
        }

        // A run is writing the store (or a master's chain is being laid out): the pages would hide it, so the project is kept and said so.
        if (ChoiceWaits is { } why)
        {
            var workdir = WorkbenchProjects.WorkdirOf(captureFolder);
            logger.LogInformation("{Folder} was created but not shown: {Why}", workdir, why);
            HandToFrame(() => state.NewProjectRefusal = $"The project was created in {workdir} but not opened: {why}. Use Open project to show it.");
            return;
        }

        // The frame writes the page (#2616): the detection's own updates queue behind this one, so they find the page.
        var folder = Path.GetFullPath(captureFolder);
        HandToFrame(() =>
        {
            state.NewProjectRefusal = null;
            state.Import = new WorkbenchImport(folder) { Detecting = true, MadeProject = true };
            state.Stage = WorkbenchStage.Import;
        });
        await ReadInventoryAsync(folder, selectKind: null, pixels: false, ct);
    }

    // The reading Cancel stops at once: it is the app's token linked to one of its own, which the Import page's Cancel cancels.
    private CancellationTokenSource? _reading;

    // The making of a project from a workflow (a comet's track is fetched in it): Cancel stops it, and the page stays as it was.
    private CancellationTokenSource? _applying;

    // Reads the folder's inventory under a token Cancel can end. A cancel by the person ends the read quietly; the app's own ends it loudly.
    private async Task ReadInventoryAsync(string folder, string? selectKind, bool pixels, CancellationToken ct)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _reading = reading;
        try
        {
            await DetectAsync(folder, selectKind, pixels, reading.Token);
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Reading {Folder} was cancelled", folder);
        }
        finally
        {
            Interlocked.CompareExchange(ref _reading, null, reading);
        }
    }

    // Detects the folder with the reassignments the project holds and replaces the page's capture with the answer. The page's detection is an
    // inventory: the FITS headers and the folder's names, never a grade and never the pixels, unless the person asked for those of the files
    // left open. The walk tells how far it is, so the page says so.
    private async Task DetectAsync(string folder, string? selectKind, bool pixels, CancellationToken ct)
    {
        try
        {
            var reassigned = await WorkbenchProjects.ReassignmentsAsync(folder, ct);
            var capture = await CaptureDetection.DetectAsync(folder, new CaptureDetectionOptions
            {
                Reassigned = reassigned,
                GradeLights = false,
                GuessKindFromPixels = pixels,
                // Told from the scan's own thread: the newest count waits in an atomic field and one hand-over to the frame at a time
                // applies it, so the page's value is only ever written on the frame's thread (a Cancel there cannot be undone).
                Progress = new InlineProgress<CaptureReadProgress>(each =>
                {
                    HeaderReadSeen?.Invoke(each, ct);
                    Volatile.Write(ref _headerCount, ((long)each.Read << 32) | (uint)each.Total);
                    if (Interlocked.Exchange(ref _headerHandedOver, 1) == 0)
                    {
                        HandToFrame(() =>
                        {
                            Volatile.Write(ref _headerHandedOver, 0);
                            var count = Volatile.Read(ref _headerCount);
                            var (read, total) = ((int)(count >> 32), (int)(count & 0xFFFFFFFF));
                            UpdateOnFrame(folder, import =>
                                import.HeaderProgress.Read > read && import.HeaderProgress.Total == total ? import : import with { HeaderProgress = (read, total) });
                        });
                    }
                }),
            }, ct);

            var facts = WorkflowFacts.From(capture);
            var workflows = ChoicesFor(facts);
            Update(folder, import =>
            {
                var group = selectKind is null ? import.SelectedGroup : capture.Groups.ToList().FindIndex(g => g.Heading == selectKind);
                return import with
                {
                    Capture = capture,
                    Detecting = false,
                    Reassigning = false,
                    Refusal = null,
                    SelectedGroup = Math.Clamp(group < 0 ? 0 : group, 0, Math.Max(0, capture.Groups.Length - 1)),
                    Workflows = workflows,
                    ChosenWorkflow = workflows.Any(w => w.Id == import.ChosenWorkflow && w.Answer.Fit.Fits)
                        ? import.ChosenWorkflow
                        : workflows.FirstOrDefault(static w => w.Answer.Best)?.Id,
                };
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The capture folder {Folder} could not be read", folder);
            Update(folder, import => import with { Detecting = false, Reassigning = false, Refusal = $"The folder could not be read: {ex.Message}" });
        }
    }

    private long _headerCount;
    private int _headerHandedOver;

    /// <summary>Told on the walk's own thread after each header read, with the read's token: a test holds the walk here to see Cancel end it.</summary>
    internal Action<CaptureReadProgress, CancellationToken>? HeaderReadSeen { get; set; }

    /// <summary>An inventory read is under way: its token has not been let go.</summary>
    internal bool ReadsInventory => Volatile.Read(ref _reading) is not null;

    // Progress told on the thread that reports it, in order: Progress<T> posts to the pool and may reorder.
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // The workflows with their answer for the facts and the tree each becomes, worked out with the detection so no frame does it.
    private ImmutableArray<WorkflowChoice> ChoicesFor(WorkflowFacts facts)
        => [.. BuiltInWorkflows.Answer(facts).Select(answer =>
        {
            // The steps this computer can run, as the project will be written: a preview of steps the project then lacks would be a lie.
            var steps = answer.Template.StepsFor(facts, catalog);
            return new WorkflowChoice(answer, WorkbenchWorkflows.Tree(new WorkbenchProject { Images = steps.Images }, catalog, branchHeadings: true))
            {
                LeftOut = steps.LeftOut,
            };
        })];

    // Replaces the page's value whole, when it is still the folder's. The frame is the only writer of the Import page's state (#2616):
    // a change asked from a pool thread is queued, so the frame reads the value that is current when it applies it and a stale copy
    // is never written back over a newer one.
    private void Update(string folder, Func<WorkbenchImport, WorkbenchImport> change)
        => HandToFrame(() => UpdateOnFrame(folder, change));

    // The same, on the frame's own thread (a handed-over callback).
    private void UpdateOnFrame(string folder, Func<WorkbenchImport, WorkbenchImport> change)
    {
        if (state.Import is { } import && string.Equals(import.Folder, folder, StringComparison.Ordinal))
        {
            state.Import = change(import);
            state.NeedsRedraw = true;
        }
    }

    /// <summary>Shows the group at <paramref name="index"/> of the detection on the Import page.</summary>
    public void SelectGroup(int index)
    {
        if (state.Import is { Capture: { } capture } import && index >= 0 && index < capture.Groups.Length && index != import.SelectedGroup)
        {
            state.Import = import with { SelectedGroup = index };
            state.NeedsRedraw = true;
        }
    }

    /// <summary>
    /// Saves that the file at <paramref name="place"/> is a <paramref name="kind"/> (null takes the reassignment back) through
    /// <see cref="WorkbenchProjects.ReassignAsync"/>, then detects the folder again, so the table shows what the project now
    /// holds. A refusal is said in words on the page. Nothing is asked while an earlier save is under way.
    /// </summary>
    public void Reassign(string place, FrameType? kind)
    {
        if (state.Import is not { Capture: not null, Reassigning: false, Detecting: false } import)
        {
            return;
        }

        var (folder, heading, pixels) = (import.Folder, import.Group?.Heading, import.PixelsAsked);
        state.Import = import with { Reassigning = true, Refusal = null };
        state.NeedsRedraw = true;
        tracker.RunGuarded(async ct =>
        {
            var result = await WorkbenchProjects.ReassignAsync(folder, place, kind, ct);
            if (result.Refusal is { } refusal)
            {
                Update(folder, current => current with { Reassigning = false, Refusal = $"{place} was not changed: {refusal}" });
                return;
            }

            await DetectAsync(folder, heading, pixels, ct);
        }, appToken, logger, "Reassign a frame of the capture",
            onError: ex => Update(folder, current => current with { Reassigning = false, Refusal = $"{place} was not changed: {ex.Message}" }),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>
    /// The person asks for the pixels of the files whose kind the cards and the folder leave open: the folder is read again with the
    /// pixel guess on for those files alone (every other file is as the headers said), and the guesses are marked unsure.
    /// </summary>
    public void ReadPixelsOfUnknown()
    {
        if (state.Import is not { Capture: not null, Reassigning: false, Detecting: false, PixelsAsked: false } import || import.KindUnknown == 0)
        {
            return;
        }

        var (folder, heading) = (import.Folder, import.Group?.Heading);
        state.Import = import with { Detecting = true, PixelsAsked = true, Refusal = null, HeaderProgress = (0, 0) };
        state.NeedsRedraw = true;
        tracker.RunGuarded(ct => ReadInventoryAsync(folder, heading, pixels: true, ct), appToken, logger, "Read the pixels of the files of unknown kind",
            onError: ex => Update(folder, current => current with { Detecting = false, Refusal = $"The pixels could not be read: {ex.Message}" }),
            onFinally: () => state.NeedsRedraw = true);
    }

    /// <summary>The Import page's Cancel: the reading stops at once, the project this New project made is taken back (a project that was there before is not touched) and the workbench shows as it was.</summary>
    public void CancelImport()
    {
        if (state.Import is not { } import)
        {
            return;
        }

        if (import.Applying)
        {
            // The track fetch (or the write) is stopped; the person stays on the Workflow page to choose again or go back.
            _applying?.Cancel();
            return;
        }

        _reading?.Cancel();

        state.Import = null;
        state.Stage = WorkbenchStage.Workbench;
        state.NeedsRedraw = true;
        if (import.MadeProject)
        {
            tracker.RunGuarded(_ =>
            {
                var workdir = WorkbenchProjects.WorkdirOf(import.Folder);
                var file = WorkbenchProjectFile.PathIn(workdir);
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                if (Directory.Exists(workdir) && !Directory.EnumerateFileSystemEntries(workdir).Any())
                {
                    Directory.Delete(workdir);
                }

                return Task.CompletedTask;
            }, appToken, logger, "Take back the project a cancelled New project made", onError: _ => state.NeedsRedraw = true);
        }
    }

    /// <summary>The Import page's main action: on to the Workflow page. Not before the detection has answered.</summary>
    public void ChooseAWorkflow()
    {
        if (state.Import is { Capture: not null, Detecting: false, Reassigning: false } import && !import.Workflows.IsDefaultOrEmpty)
        {
            state.Import = import with { Refusal = null };
            state.Stage = WorkbenchStage.Workflow;
            state.NeedsRedraw = true;
        }
    }

    /// <summary>The Workflow page's Back: to what is in the folder.</summary>
    public void BackToImport()
    {
        if (state.Import is { Applying: false } import)
        {
            state.Import = import with { Refusal = null };
            state.Stage = WorkbenchStage.Import;
            state.NeedsRedraw = true;
        }
    }

    /// <summary>Selects a workflow that fits; one that does not fit is not chosen (its card says why).</summary>
    public void ChooseWorkflow(string id)
    {
        if (state.Import is { Applying: false } import
            && import.Workflows.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal)) is { Answer.Fit.Fits: true })
        {
            state.Import = import with { ChosenWorkflow = id };
            state.NeedsRedraw = true;
        }
    }

    /// <summary>
    /// Writes the selected workflow (or <paramref name="id"/>, when given) into the project through <see cref="WorkbenchWorkflows.ApplyAsync"/>
    /// off the render thread, then opens the workbench on the project. A refusal is said in words on the page.
    /// </summary>
    public void UseWorkflow(string? id = null)
    {
        if (state.Import is not { Capture: { } capture, Applying: false } import)
        {
            return;
        }

        var chosen = id ?? import.ChosenWorkflow;
        if (chosen is null || import.Workflows.FirstOrDefault(w => string.Equals(w.Id, chosen, StringComparison.Ordinal)) is not { Answer.Fit.Fits: true })
        {
            return;
        }

        var (folder, facts) = (import.Folder, WorkflowFacts.From(capture));
        state.Import = import with { Applying = true, ApplyNote = string.Empty, Refusal = null, ChosenWorkflow = chosen };
        state.NeedsRedraw = true;
        var applying = CancellationTokenSource.CreateLinkedTokenSource(appToken);
        _applying = applying;
        tracker.RunGuarded(async _ =>
        {
            var ct = applying.Token;
            ApplyWorkflowResult applied;
            try
            {
                var options = new WorkflowApplyOptions
                {
                    Logger = logger,
                    Progress = new Progress<string>(note =>
                    {
                        Update(folder, current => current with { ApplyNote = note });
                        state.NeedsRedraw = true;
                    }),
                };
                applied = await WorkbenchWorkflows.ApplyAsync(folder, chosen, facts, catalog, options, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                logger.LogInformation("Making the project of {Folder} was cancelled", folder);
                Update(folder, current => current with { Applying = false, ApplyNote = string.Empty, Refusal = "Cancelled: nothing was fetched, and the workflow was not used." });
                return;
            }

            if (applied.Refusal is { } refusal)
            {
                Update(folder, current => current with { Applying = false, ApplyNote = string.Empty, Refusal = $"The workflow was not used: {refusal}" });
                return;
            }

            HandToFrame(() =>
            {
                state.Import = null;
                state.Stage = WorkbenchStage.Workbench;
                state.SelectedStep = -1;
                if (!OpenProject(WorkbenchProjects.WorkdirOf(folder)))
                {
                    state.NewProjectRefusal = $"The project was created in {WorkbenchProjects.WorkdirOf(folder)}. Use Open project to show it.";
                }
                else
                {
                    // The project is open. A comet's track that could not be fetched is said in the top bar, with what to do; the steps the
                    // workflow was written without are said under the tree they are missing from.
                    state.NewProjectRefusal = applied.Notice ?? state.NewProjectRefusal;
                    state.TreeNote = applied.LeftOut;
                }

                state.NeedsRedraw = true;
            });
        }, appToken, logger, "Apply a workflow to the new project",
            onError: ex => Update(folder, current => current with { Applying = false, ApplyNote = string.Empty, Refusal = $"The workflow was not used: {ex.Message}" }),
            onFinally: () =>
            {
                Interlocked.CompareExchange(ref _applying, null, applying);
                applying.Dispose();
                state.NeedsRedraw = true;
            });
    }
}
