# The processing app (`tianwen-edit`)

The window over the workbench's runner: a project's images, each a list of steps, one screen that shows where the list
stands and lets a person run it. The design is [the stacking workbench plan](../plans/stacking-workbench.md) ("W2 The
app's shell", #1642); what a step is and how the runner decides is [workbench-operations.md](workbench-operations.md).
The program is `TianWen.UI.Workbench`; everything that is not SDL, Vulkan or the window lives in `TianWen.UI.Abstractions`.

## The shared host

`WorkbenchHost<TSurface>` is the whole of the app's input handling, between-frame work, redraw question and paint. The
window (`Program.cs`) and the headless harness (`WorkbenchE2E` in the tests) both construct that one class, as
`StandaloneViewerHost` is for `tianwen-fits`, so the path a test drives is the path the window runs. A new host step goes
into the host, never into `Program.cs`.

The pieces it holds:

- `WorkbenchState`: the project on show, the selected step and the loop's flags. What the runner said is one immutable
  `WorkbenchView` (the project, the image, its report, which outputs exist and what the original is, all worked out off the
  render thread with the answer), replaced whole, so the render thread never sees half an answer and never asks the disk.
  The state itself holds mutable flags and the selection, set from the runner's answer or a click on the selection only.
  **The selection, `View` and `IsReading` are written on the frame thread only** (#2554). A job (a `RunGuarded` body, its
  `onError`, or the run's settle) never writes them after an `await`: it hands its tail to the frame through
  `WorkbenchActions`' one lock-free handover (`HandToFrame`, a queue on the state), which `TryAdoptStatus` drains at the top of
  `BeforeFrame`, before it collects the status slot. A failed read hands its refused view the same way, so the frame ends
  `IsReading` (unless a newer read has begun: each read takes a number from the state, and the refused view is adopted only
  while its read's number is still the newest, so no timing is involved). `WorkbenchHost.IsBusy` counts a tail still waiting for the frame.
- `WorkbenchActions`: what the window does (open a project, choose an image or a step, copy a command line, start a run).
  It asks the runner off the render thread and its answer is adopted in `BeforeFrame`, where the document may change.
- `WorkbenchJobs`: one run at a time (see "Jobs and cancel").
- `WorkbenchViewDriver`: gives the viewer the file for the chosen view.
- `FrameDemand`: when the window draws, and how much of it: the rule `tianwen-fits` has too ([damage-based-repaint.md](../plans/damage-based-repaint.md),
  "One rule for the viewer's two windows" and "The viewer's two windows on the same schedule"). The host says what waits for a frame and nothing else, and the event loop is told what each frame is for.
- `WorkbenchScreen<TSurface>`: the layout.

## The screen and the layout

One `Layout` tree, built each frame from the state, as `docs/designs/workbench/Main.dc.html` draws it (#2553, section 3): the
top bar (it does not draw the app's name: the window title says "Workbench", or "Workbench - <target>" once a project is open, from `DesktopAppIdentity.WorkbenchName`, the one constant; the bar starts with the target and the folder dim as "<target> · <workdir>", the image choice where the project has more than one image that starts on its own, and the subtle New project and Open… ›), the toolbar,
then left to right the **project tree** (300 wide), the **panel slot** (340 wide: the selected step's panel, or a frame
group's files) and the canvas column (the viewer's own renderer in a keyed fill over a 44 px run bar with the log behind a disclosure), and under all three the full-width **pixel strip** (the pixel readout at the left, where the results are kept at the right). The
viewer is drawn as the picture alone (`HideChrome`, no info panel, no file list): its own toolbar and info panel are not
shown, because the workbench's toolbar has the view, Fit, 1:1 and the stretch and the panel beside the tree has a file's
details. The layout lives in `WorkbenchScreen.cs` (frame, top bar, panel),
`WorkbenchScreen.Tree.cs` (toolbar, tree, canvas empty state, run bar, pixel strip) and `WorkbenchScreen.NewProject.cs` (the two
pages); the actions for the tree are `WorkbenchActions.Tree.cs`.

### Home (#2581)

With no project on show and none being opened the window is **Home**, drawn as `docs/designs/workbench/Home.dc.html`: the top bar
(New project, Open and, once a project is open, Close project), then the page: the two actions (**New project from a capture
folder**, the accent, and **Open a project...**), the recent projects as cards, newest first, and one line on what a project is
when the list is empty. There is no toolbar, tree, panel, canvas or viewer switch on it, and no empty state on the workbench.
`WorkbenchActions.OnHome` is that fact (`View` is null, no `Opening`, the workbench stage); Home is deliberately not a
`WorkbenchStage`, which would be a second source of truth for it. The code is `WorkbenchScreen.Home.cs` and `WorkbenchActions.Home.cs`.

- **The list** is `WorkbenchRecentProjects` (the CLI's workbench verbs write it too). The frame that first shows Home reads it and
  refreshes each entry from its project in the background (`StartHomeLoadIfNeeded`), handing each answer to the frame through
  `HandToFrame`; a card is replaced where it stands, so the list never reorders while shown. A card carries the target, the capture
  folder (ellipsised at the start, whole path on hover), the workflow, when it was last opened (local time, `yyyy-MM-dd HH:mm`, as the
  mockup's samples show it), and its state as a mark plus words (finished, unfinished, failed, folder not found). At 1200 design
  units and wider the cards stand in two columns (a grid), below 760 a card drops its picture and stacks its buttons under its words;
  a missing folder is a card with a dashed border and offers Locate folder instead of Open. With an empty list the first-start block
  is centred in the window, and its line on what a project is is drawn while the list is still read too, so the block keeps its height
  and the buttons do not move when an empty list comes in. Locate folder (`LocateRecent`) opens the project found and takes the missing
  entry off the list, so the project is listed once, at its new place. The missing entry is noted only once the picked folder is handed
  to the open, and only that folder's answer forgets it: a cancelled dialog, a refused open, any other open and Close project leave the
  card listed.
- **Forget** takes the entry off the list only (`ForgetRecent`); the folder is not touched.
- **Recording**: every open of a project that is not the one on show (a card, Open, New project's finish) sets `RecordNextView`; another image of the open project does not, and when the answer is
  adopted and is not refused the project is recorded off the render thread (`RecordOpened`).
- **Close project** (`CloseProject`) is refused with `ChoiceWaits` while a run holds the project; otherwise the project on show is
  let go and Home reads the list afresh. Everything of the project goes with it, through `ForgetTheProject`, the one routine an open of
  another project goes through too: its frames, the lights' and the calibration's answers, the grading and its verdicts, a pending
  workflow switch, refusals, the selected step with its plan and what was asked for next, so nothing of one project is ever
  shown as another's (until 2026-12-22 a project with no capture of its own showed the frames of the one before it). A read or a change
  of the closed project that ends later does nothing (below, "One answer at a time").
  Each visit to Home has its own load token, cancelled when Home is left: when a project's answer is adopted with none on show before
  (`TryAdoptStatus`, which also drops the list so the next visit reads it afresh), on Close project and on the next visit. The viewer's last picture stays in its renderer until another replaces it, and is drawn only
  where the project on show asks for a picture (`Wanted`): one that has none (it could not be read, an image with no step and no file) says
  "There is no picture to show here." instead of showing the last project's.
- **The picture** in a card's 96x64 slot is the project's last kept result, a CPU render of the kept FITS (`ThumbnailRenderer`, read by
  `WorkbenchRecentProjects.ReadAsync` beside the refresh, off the render thread) held on `WorkbenchHome.Pictures`. The screen paints it
  into a keyed leaf through `ImageRendererBase.DrawRaster`; the Vulkan viewer uploads it once per project (`VkRasterPictures`, queued
  upload, drawn from the frame after), other hosts draw nothing and keep the slot's frame. A project with no kept result says
  "no preview" in the slot. A stack's masters are named by its run, so its step has no output of its own: its results are found in
  the project's store (`StepKey.OfResult`), the first named first (`AStacksMasterInTheStoreIsTheCardsPictureThoughTheStepHasNoOutputOfItsOwn`).
  The Home bar names the app, "Workbench", as the mockup's does; an open project's bar names the project instead. A finding, an unreadable file or one the renderer cannot draw is passed over for the next older result,
  and nothing but a cancellation escapes, so a card keeps its status. A picture is made once per kept file (keyed by its path, length
  and time; the store writes a result once under its key) and kept across visits, bounded at twice the list's cap.
- **Tests**: `WorkbenchHomeTests` drives the behaviour (the empty list, a card opening on a click, Forget, a missing folder, a
  recorded open, Close project, no reorder, a cancelled Locate that leaves the missing card, a kept result's picture in the slot,
  opening a project ends Home's load); `WorkbenchRecentProjectsTests` checks which result becomes the picture. `WorkbenchCaptureTests.HomeCutsNothingSilentlyMeetsContrastAndKeepsOneHeightAndOneMiddle`
  renders Home with an empty list and with five projects (unfinished, failed, missing, a 120-character path, a long target name) at
  1280x800 and 2000x1100 (DPI 1), 1280x800 at DPI 1.5 and a narrow 700, in Light, Dark and Night, and asserts that every cut text
  carries its whole text on hover, that words and marks meet 4.5:1 (Night 3.0) on the fill they are drawn on, a hovered card
  included (its fill moves toward the page fill, away from the words' ink), and that a card's controls share one height and middle.
  `TIANWEN_KEEP_TEST_OUTPUT=1` keeps the PNGs for a look.

### The toolbar

One accent **▶ Run to <step>** (a plain, dimmed button, with the reason on hover, while no run can start: `RunWaits`), **■ Stop**, the
view choice **Output / Input / Before / after / Log / Files**, Fit, 1:1 and the stretch (a menu of the viewer's stretch modes; the
viewer's own state is the one source). The step's title is cut to 28 characters on a button, the whole title on hover.
What a run to the step does ("Runs Add pedestal, then Deblur stars. Step 1 is kept.") is the Run
button's hover text, and where nothing needs running the button is disabled and its hover says "Up to date: nothing to run." (the one wording, `WorkbenchActions.NothingToRunWords`; a selected derived step such as a crop, with nothing before it to run, says instead that it is computed from its input when the step after it asks), never a line beside it: a sentence there said the button again (the 2026-12-08 review of the finished screens).
The hits keep their old names (`View:Result` is Output, `View:Original` is Input, `View:Comparison` is Before and after,
`View:Log`, `View:Files`).
**The canvas has one switch, and it is this one.** All five segments are always shown; one that has nothing to show is
dimmed and says why on hover, and nothing moves (Input is the step's own input where it has a picture, else the image's
original; Before / after needs a result and an input; Files needs a selected step). The shown view is
`WorkbenchActions.EffectiveView()`: a view the person chose (`WorkbenchState.ChosenView`, null until a press) is kept
while it can be shown; otherwise a step with an image shows Output and a step with none shows its Log, switching to Output
when the image arrives. There is no empty card and no second Run button in the canvas; the toolbar's is the only one.
**The log lives in the Log view**, not in a disclosure at the bottom: it carries the Normal / Detailed level
(`LogLevel:Normal`, `LogLevel:Detailed`) and **the log of the selected step** (`WorkbenchActions.Log`). A run that only takes a
step from the store says nothing but "kept", so every step a run makes keeps what it said beside its result
(`StepStore.LogPathOf`, written by the runner once the step ran, `WorkbenchRunner.ReadStepLog`): its last 20,000 lines, the job
log's own bound (`WorkbenchRunner.StepLog`), with a first line saying how many earlier ones were not kept. **A step taken from the
store** shows that kept log, headed "Log of Grade, from the run that made it", read off the render thread
(`AStepTakenFromTheStoreShowsTheLogOfTheRunThatMadeIt`). **A step the last run made**, in this project
(`WorkbenchJobState.MadeStep`, which names the project, since two projects made from one template share image names), shows that
run's lines, the same ones and live, with the job log's count of what it dropped. So does a run that is going, nothing selected,
and a step with no kept log (not made, refused, made before logs were kept), all headed "Log of the last run". The **Files view** (`WorkbenchActions.Files.cs`) lists
the step's inputs and results with path, kind, size and state; a stack step lists the frames taken and the frames left out
with why (the Needs a look group is not listed, its files sit in another group). **Which frames a stack leaves out is the Lib's answer**, the
one the Lights panel shows (`InspectedLight.LeftOutWhy`: by you, by the quality cut, too few stars) and Calibrate's (a dark no group of lights
takes, `CalibrationInspection.Taken`), so a light rejected by hand is never listed as taken. While it is being read, and where it cannot be,
the view's header says so (`FilesNote`). Each part lists at most 300 files and says how many more there are, so a capture of many frames
still shows what its stack leaves out and what it gave. A step with named results lists those masters, not its
`.results.json` record; a master is a name only, so its size is a dash and Reveal has no file for it. A row is opened in the viewer (a picture) or revealed in the file manager (where the host sets
`RevealFile`); long paths break at separators with the whole path on hover; sizes are read off the render thread.

### The project tree

- **Frames**: Lights, Darks, Flats and Bias, each selectable with its count, read once for a project from its capture
  folder (`CaptureDetection`, an inventory with no grading, off the render thread; a project not in a `workdir` has none). Selecting one
  lists its files in the panel slot. Each group row is a coloured mark (✓ with files, ⚠ for Needs a look, – for Not stacked,
  ○ empty), its name and its count, on the shared selected-row look (`SelectableRow`).
- **Workflow**: the Lib's tree (`WorkbenchWorkflows.Tree`) of every image of the project, nested as the mockups draw it: a
  master's steps one level in under the step that produced it, the steps after a split (Denoise on the starless plate) one level
  further, and a join back out to the split's depth. Only steps are drawn: a source (the comet track) and the result a split
  hands on (the stars) are said by the step that takes or gives them; an image with no step yet keeps its name row
  (`TheTreeDrawsStepsOnlyNoSourceRowAndAnImageWithNoStepKeepsItsName`). Each step row shows a mark from the runner's report (✓ up to date, ↻ stale, ○ not run yet, ◐ running, ⚠
  refused, – off; `WorkbenchActions.TreeMarkFor`, the one set the panel shares), its title, a note ("splits", "joins") and a ▶, with no
  step number. The selected row takes the shared selected-row look (an accent tint and a bar). The marks of the images not on show are read with the image on show: the status
  is asked for every image at once (`WorkbenchView.Reports`). A press selects (a row of another image opens that image
  first), nothing runs; a row that cannot be pressed (a project being opened, another image's row during a run) says why on hover
  (`RowWaits`). The ▶ and the toolbar's button are the same run: every step up to the step, the kept ones
  kept, the stale and the missing ones first (`RunToRow`, `RunToHere`). The ▶ is on the selected row and on the row
  under the pointer (`PlaySlot`): two declared marks, since a layout node has one ink and the fill under it changes. The row reveals the
  one that is grey on the row's own fill, and the slot, which is the accent under the pointer, covers it and reveals the one in the
  button's ink (`RevealOnRowHover`). The slot is always there, so nothing moves under the pointer. Until 2026-12-23 a second pass over
  the arranged tree painted one mark in the button's ink wherever the pointer was: dark on dark on a hovered row, and outside the list's
  clip, so a row scrolled behind the header drew its mark on the header.
- **Header**: one row, as the mockup draws it: the workflow's name (a subtle clickable text that takes the room the buttons
  leave and ends in an ellipsis, so Remove is never cut; the engine has no bold) as a dropdown that switches workflow (`SwitchWorkflow`, through
  `WorkbenchWorkflows.ApplyAsync` with the capture's facts read afresh), + Step › (a menu of the operations that take no
  other image; `WorkbenchWorkflows.AddStepAsync` after the selected step, or at the end of the image's steps while a frame group
  is selected, since no step is then shown as selected) and Remove (`RemoveStepAsync`). A switch asks
  first only when `WorkbenchWorkflows.HandChanges` counts a change by hand (in a project no workflow wrote, every step is one), in the Lib's words ("Your 3 changes to the
  steps are replaced; results that are up to date are kept"), with Switch workflow and Keep my steps; a refusal of any of the
  three is said under the header, and so is what a switch could not bring along (a comet's track that was not fetched, a step that
  needs an enhancer this computer does not have). A comet's track that is not there has a row of its own under them on every open, not only
  after the fetch that failed (`WorkbenchActions.MissingTrack`, from the runner's answer): the comet stack waits for it, and **Fetch the
  track** asks for it again (`FetchMissingTrack`, the Lib's `WorkbenchWorkflows.FetchTrackAsync`). It writes the one file the project names
  and touches no step; the row says what is being done meanwhile. The words used to be to make the project again, which the window refuses
  for a folder that holds one, so a track that could not be fetched was a dead end (2026-12-22). A track the project reads from outside its
  own folder is named and not offered: it is a file of the person's. While a run goes, a project is opened, a change is being written or the steps are read
  again, the three are dimmed with the reason (`StepsWait`).

### One answer at a time

A step has no name of its own but its number, and a number is only certain once the answer to the last change is on show. Two quick
presses of Remove once took two steps away, and a ▶ pressed while a removal was read back ran two steps (2026-12-22). So:

- **Every change of the project goes through `ChangeProject`** and is counted from the press (`WorkbenchState.ChangesUnderWay`) until
  its tail has run on the frame, when the read of the new steps is on its way. While one is counted, or a read is on its way
  (`IsReading`), nothing runs (`RunWaits`) and no step is added, removed or switched (`StepsWait`): the controls are dimmed with those
  words, and the actions refuse too. A setting and a step's On switch are not held back; they name their step, and the Lib refuses one
  that is no longer the step that was shown.
- **What is asked for is one value**, `WorkbenchState.Asked` (`WorkbenchAsked`: the project, the image, the step to select, whether to
  run it), replaced whole by the latest press. The answer that comes is measured against it, so an image chosen during a read is the one
  that comes, and a run asked for with one image never runs on another.
- **A tail that comes late does nothing.** One of a project that was closed, or over which another is being opened, never brings it back
  (`IsOnShow`).
- `WorkbenchQuickPressTests` holds the answers back at each of these points and presses in between; `WorkbenchProjectOnShowTests` looks
  for anything of the project before.

### A dimmed control says why

A layout node's own hover text stands before the reason it is disabled for, so a control that was only disabled still said what it does.
Every control of the screen that waits is therefore made by `DimmedFor(why, control)`, which puts the reason in the place of the hover
text and dims it; `EveryControlARunHoldsSaysOnHoverWhatItWaitsFor` asks each of them during a run.

### The frame group panel

A selected group shows its name, a detail line (the Import page's, with the sensor temperature: `WorkbenchFrameGroup.Detail`), a
`File | Kind | Grade` header, then a row for each file: its name without what every name of the group starts with (cut at the last
separator, `CommonPrefix`; the whole path on hover; a press shows the file), its kind as dim text that opens the reassign menu, and
its grade right-aligned. The selected file's details (SELECTED FILE) follow, then the footer "Change a file's kind from its menu; a
left-out file is not stacked."

### The canvas, the run bar and the pixel strip

The canvas shows Output, Input or both. A step with no output (and Output or Before and after chosen) says so, says what a
run will do and which steps are kept ("Runs Remove stars, then Denoise. Steps 1 to 5 are kept."; `EmptyStateWords`, from
the runner's plan through the step) and offers its ▶. With no project open the window is Home (below), not an empty workbench. The caption (what the canvas shows: "Output of Remove stars (stale)", "Light · 60 s · −5 °C · good" for a previewed
file) is top left and the zoom ("Fit · 22 %") top right, each on a small tag of its own; nothing is drawn across the picture
and an empty text draws no tag. A before/after split has an "Input · ..." and an "Output · ..." tag at its two sides, and the viewer's own words beside the
divider are off (`SplitCompareController.HostNamesHalves`): they said it twice, and on a narrow canvas the caption covered one. The
run bar under the canvas shows the last run (its words, a bar, "9 of 13 up to date" for the whole project) and the log behind a
disclosure; the pixel strip under all three columns reads the pixel under the pointer and says where the results are kept.

The look follows `.github/docs/ui-changes.md`. Specifically:

- A step's title (`WorkbenchStepItem.Title`; `Label` is the same title, kept for the callers that name a row by it) is shared by the panel heading and the hover text, so a cut title is cut with an ellipsis and its whole text is on hover.
- A coloured mark on the selected row's accent tint is pulled toward the body ink so it keeps 4.5:1 there.
- Step words and marks use the palette's body or error ink and meet contrast in every palette; Night is judged against a
  lower floor than Light and Dark.
- The image choice is offered only where the project has more than one image that starts on its own (`HasImagesOfTheirOwn`: an image
  with no `From` and at least one step). Images that go on from another (a stack's light master, a starless plate, a chain a press laid
  out) are rows of the one tree already, nested under the step they go on from, so a box listing them again is a second way to the same
  rows; the mockup's bar has none. A project made from one capture therefore shows no box, and a project of several captures (or of
  several files each with its own steps) shows it with every image.
- The image choice is the shared `MenuBox`, the chevron box every other menu uses (closed `⌄`, open the same mark): the box
  shows the image on show, ellipsised with the whole name on hover, and its menu lists every image of the project to pick
  directly. `TheImageDropdownListsEveryImageAndAPickShowsThatImageDirectly` pins that the box holds the `⌄` text closed and
  open; the engine's `DropdownBox` draws its filled triangle as an icon, never as that text, so a box built from it fails the test.
- The panel scrolls (`WithScroll`) rather than cutting what does not fit; the job's lines scroll and follow the end.
- **What the canvas says in place of a picture wraps too** (`CanvasWords`), and so do the log's lines and the files' reasons. The canvas is
  arranged by the screen and what stands on it is a tree of its own, arranged after it, so `RenderCanvas` reads its flows' widths back and
  builds it again when one changed, as the screen does for its own. A note that names a file was one line, cut at the canvas's edge with
  nothing to say the rest.
- **A project opens on its first image with something to show** (`WorkbenchProjects.FirstPictureOf`), and Home lists it by that image's
  name: the comet workflow writes the comet's track first, which is positions and no picture (`CometTrack.IsTrackFile`).
- Text in the panel wraps word by word. A word wider than its flow (a path in a command line) is broken into the longest
  pieces the engine measures as fitting the width the engine arranged that flow at, after a folder separator where one
  lies in the second half of a piece. The screen arranges once, reads each flow's arranged width, and arranges again in
  the same frame only when one changed (the first frame, a resize, a new DPI), so no width is restated by hand. The pieces
  sit edge to edge (the space between words is a word's own trailing space, not a gap between leaves), so a broken path
  never reads as two words.
- `WorkbenchCaptureTests` renders the guided screen at 1280x800 and 2000x1100 in Light, Dark and Night, and 2000x1100 at DPI 1.5,
  with 14 steps, long titles, a refused step with its reason, a long command line and run lines in the job strip. It
  asserts that no text is cut without an ellipsis and its whole text on hover, that step words and marks meet contrast
  against the fill under each text, and that the toolbar's controls and the tree's rows share one height and one middle. With
  `TIANWEN_KEEP_TEST_OUTPUT=1` it keeps a PNG per case in the test binary's folder. The class is in `ThemeCollection`
  because it applies a theme, which is process-wide.
- The test host paints the chrome on a CPU surface and **paints no image**: the viewer's draw of a picture is Vulkan's. So
  every capture, Result and Comparison included, shows the screen's chrome over an empty canvas; a capture named Result
  or Comparison shows which view is chosen and what the panel says, not the picture or the split. The picture in a live
  window is the controller's to look at.

## Step states

Each tree row shows a mark and the title, with the word from the runner's status on hover, never from a click: kept, will run, not needed,
derived, off, refused, blocked, and a "changed" note (↻ stale) when a step's settings (or a step before it) are not what the last run produced it from.
A step a run is working on shows running (◐, in the accent colour) in its row and its panel, with no ▶ and never "Not run yet"
(`WorkbenchActions.IsRunningStep`, from the job's image and step index); the job strip at the foot of the canvas says where it stands. A refused step (the operation is unknown, or its settings are refused) says why in the panel, and the steps after it are
blocked. Selecting a step shows its panel, described under "The step's panel" below.

**The state words are one set, `StepWording`** (the owner chose these words on 2026-11-30): a step is up to date, stale, not run yet,
running or refused, and the tree's legend, a row's hover, the panel's state line, the Gives rows and the run bar's count ("9 of 13 up to date")
all read them from there. Internal identifiers (`MadeCount`, `StepState.Ran`) keep their names.

## The step's panel (#2553, section 3)

The panel right of the tree, top to bottom: the step's title (one line, an ellipsis and the whole title on hover) with its **On**
switch beside it and always whole, what the operation does, the state line (the tree's mark and the mockup's words,
`WorkbenchActions.StateLineFor`: "Up to date", "Stale: X ran again" (or "will run again" while X is itself still to run), "Not run yet", "Running", "Refused: why",
with the runner's message folded in), the settings as controls (no heading), **Gives** (each result with its state word;
every result has the step's until a state per result exists, #2570), **Served by** and a subtle **Command line**, folded behind a
disclosure (it can be a path wide) with Copy inside it, then the stack's masters. Section labels
are the small dim upper-case ones, never the accent, which is kept for the one main action: the toolbar's **Run to <step>**.
The panel has no run button of its own (the toolbar's and the row's ▶ are the run; the canvas's empty state keeps a standard
button, drawn with the accent as the mockup does: the empty state's Run is the owner's call).

**A step's few settings show; the rest are folded** (the owner, 2026-12-06: "these options are very cluttered, a lot of text with
the occasional input box"). An operation marks the settings a person changes often as everyday ones (`OperationSetting.Everyday`:
Denoise's strength, Remove stars' protect cores, fill digs and keep overshoot, as the mockup draws them); the panel shows those with
the step and folds every other option behind **More settings (N)** (`WorkbenchState.MoreSettingsOpen`). A step whose options are
all folded says "It runs with the recommended settings."; one with none, the mockup's "This step has no settings to change.". Each
setting is one row, its label beside its control on one height and one middle, and what it does is on hover, never a paragraph
under it. A label is the operation's own plain words where it gives them (`OperationSetting.Label`: "Faintest star (signal to
noise)" for `snrMin`), else read off the property's name.

**Settings are controls the Lib derives**, never written by hand per operation. `OperationSettingsForm.Describe(operation)` reads the
operation's `JsonTypeInfo` from `OperationSettingsJsonContext` (`IOperation.SettingsContract`) and gives each setting a name, a
kind, whether it can be left out, its choices and its default, with the summary from `OperationDescription.Settings`; no
reflection over the settings type, so a new setting is a control with no change in the UI. The kinds and their controls:

| Kind | Control |
|------|---------|
| `Bool` | the label on the left (its explanation on hover) and a switch on the right, as the mockup draws one (`Builder.Switch`) |
| `Choice` (an enum) | a dropdown of the enum's names, or of the words the operation gives them (`OperationSetting.ValueNames`); one that can be left out offers that first, as `OperationSetting.LeftOut` or "Automatic" |
| `Integer`, `Number`, `Text` | a field, saved with Enter (the mockup's slider with a numeric field waits for DIR.Lib#330; no range is known to the contract, so there is no slider) |
| `Other` (a list or a record) | words: "none" when empty, else how many entries it holds ("2 entries, in project.json"), counted off the settings' JSON node (`WorkbenchSettingControl.Entries`), never raw JSON; a list of entries with add and remove is missing, marked `MISSING` in the code. The frame kinds set by hand and the lights left out or kept by hand (`reassign`, `reject`, `keep`) are not rows at all: they are set in the Frames list and in Inspect (`WorkbenchActions.SetElsewhere`) |

An edit goes through `WorkbenchActions.SetSetting`, which parses the text (`OperationSettingsForm.TryParse`: a text that is not a
value of the setting is refused in words under the controls and nothing is written), then `WorkbenchWorkflows.SetStepSettingAsync`
off the render thread. That routine joins the one value to the edit's settings, requires the result to read as the operation's
settings (`TryReadSettings`) and writes `project.json` atomically; the project is then read again with the step selected, so the
step's key has changed and the tree and the panel show the **runner's** answer, stale, never the click. The **On** switch is
`WorkbenchWorkflows.SetStepEnabledAsync` the same way (an edit that is off is passed over; switching it on finds its result in the
store). While a run goes the controls are dimmed with the reason on hover. A field that is not being typed in follows the runner's
answer; what was typed and not saved is dropped when the field loses focus.

**A frame group's panel** lists its files: the name (a press shows the file on the canvas, through the viewer's own load path,
`WorkbenchActions.Wanted` handing the viewer the file and `WorkbenchViewDriver` asking for it between frames, off the render
thread), the same kind dropdown as the Import page (`WorkbenchActions.ReassignFrame`, `WorkbenchProjects.ReassignAsync`, then the
frames and the project are read again, so the stack step reads stale), and its grade as a short word on the row, dim when not graded. The grades are the project's Grade step's (#2649): the first look at
the Lights reads its finding where the step is made, and where it is not runs the chain up to it without moving the selection
(`WorkbenchActions.StartGrading`, `_jobs.TryStart`); the status read after that run brings the finding in. While it runs the line says
"Grade is running: N of M lights", the count taken from the job's own progress (`SyncGradingWithTheJob`). A project with no Grade step
(one made before #2649) shows no grades until one is added before its stack. Under the list the selected file's details stand as a few dim
lines (exposure, filter, temperature, gain, camera, and why it is taken for its kind). A step has no picture of its own: that is said once, on the canvas,
not again in the panel (only a comparison the viewer could not keep is said in the panel). A project created from no built-in workflow is titled "Custom workflow" in the tree's header.

A refused New project is said in the top bar's own row, in the place of the folder, with the whole text on hover: there is no band
of its own, so nothing is reserved for it and nothing moves when it comes.

## Run to here

A run makes the image up to the selected step: the toolbar's **Run to <step>**, the row's ▶ and the canvas's button. Its
offer (`RunToHereOffer`) is the runner's word for what that would do (a status through that step), read once the answer is in,
so the button never promises what the runner did not say; the words are its hover text, and a run that cannot go dims it. To make
everything, run the last step. (A second kind of run, "Run on until a step needs me", had code and no control, and was removed on
2026-12-22.)

## Where the app's steps run

`tianwen-edit` lists `TianWen.Cli` as `ExeBesideThis` (`src/ExeBeside.targets`), so `tianwen` lands beside it in a checkout and in a
publish, and at start `Program.cs` asks `WorkbenchExecutionChoice.Choose` once: the contained worker where `tianwen` is beside the
app, with a budget of half the RAM measured then, else in this process (the reason goes to the log). The result is set on
`WorkbenchActions.Jobs.Execution`, which every run passes to the runner, so the UI thread never waits on a step and the app stays
responsive while a stack uses the machine. How the worker is held, NDJSON, Stop, refusals and the GPU are in
[workbench-operations.md](workbench-operations.md#where-a-step-runs); the web host never starts processes and stays in process.
The measurement of frame times and input latency in-process against worker on a real 100+ light folder is the controller's, off
SE1; none is recorded yet.

## Jobs and cancel

### Progress in words and the two log levels (#2576)

A step may tell more than a fraction. The runner hands an operation a progress object that also implements `IStepReports`
(`StepProgress.cs`): `Detail` says where the step stands (phase in words, group, done of total, unit) and `Line` says one line
of its log at a `StepLogLevel`. Lib owns the words (`StackProgressWords`); the strip only draws them: "Stack, 10P/Tempel 2
(60 s): registering lights, 42 of 135", with the elapsed time beside it, and a remaining time only when the running phase's own
measured rate gives one (at least 3 items done and 5 s spent; never a guess). A step that says only a fraction keeps "Step N,
Title: P percent".

The log keeps **every** line with its level in a persistent list (`WorkbenchJobState.Log`): Normal is one line a stage (a
phase's start and end, with counts and time); Detailed adds one line an item (a calibration master built, a light calibrated,
a light registered with its stars, shift and rotation or why it was left out, a strip integrated). The level is a property of
the log and not of the run, so switching it after a run ended shows the per-frame lines the run kept. The selector (a
Normal | Detailed segmented control) sits on the log's own header and is remembered per person
(`WorkbenchLogLevelSettings`). A run keeps at most `WorkbenchJobs.MostLines` lines; the log says how many older ones were
dropped. Lines come from many threads and are appended lock-free (a compare-and-swap of the immutable state). `tianwen stack`
prints the stage lines by default and the per-frame lines with `--verbose`.

The stack's **measure pass** (load, calibrate and find the stars of each light) reported nothing until it ended, so on a
135-light folder the strip stood at the share of the phase before it ("10 percent"). It now ticks per light, as master
building ticks per set and registration per frame (a skipped frame too). The integration then stood on the last
registration line: its ticks went through `Progress<T>`, which posts each to the thread pool its own parallel loops hold, so
they came after it; `StackingPipeline.IntegrationTicks` now passes them on inline. And the combine itself said nothing
(14.8 s of a 132-light stack on DE1): `Integrator` and `StreamingIntegrator` now tick a frame measured (normalisation and
drift, "integrating, measuring frame levels") and a strip of 64 rows of a channel combined ("integrating, strip 7 of 24"),
on the combine's own thread and in order. A calibration master's median combine, after its frames are read, ticks the same
strips ("building the calibration masters, strip 7 of 32"; 5.2 s with no tick for 200 bias frames before). `StackPhaseTimingProbe` (Heavy, `TIANWEN_STACK_PROBE_OUT`) measures each phase's
time and its longest stretch with no tick on a synthetic 135-light night and fails at 10 s. The bar's shares are masters
0-10 %, measuring 10-30 %, registering 30-50 %, integrating 50-90 % (loading the frames 50-70 %, measuring them 70-75 %,
combining the strips 75-90 %).

`WorkbenchJobs` starts `WorkbenchRunner.RunAsync` on the background tracker with a token linked to the app's, takes the
engine's `IProgress` and log lines into one immutable `WorkbenchJobState` (running, step, title, fraction where the
operation reports one, every line, how it ended) and says when it ended. A second start while one runs is refused, and no
screen offers it. The panel shows the running step, a bar and the lines; **■ Stop** in the toolbar ends the run at its next check of
the token. A run ends as Finished, Stopped (at a refused or blocked step, with the reason), Cancelled or Failed (an
exception). What a run did to the steps is never read from the job: the settled callback asks the runner afresh.

The cancel source is created before a run is published and travels in the same `WorkbenchJobState` swap that says it is
running (`Owner`), so Cancel finds it from the first moment `Running` is true, and a run's end clears only its own state:
a start pressed on the very frame the previous run's end asked for keeps its own source and can be cancelled
(`WorkbenchJobTests.AStartTheMomentTheFirstRunEndedCanBeCancelledAndKeepsItsOwnSource`).

While a run goes it writes the step store, so nothing else asks the runner for a status: no plan is asked for, and the
image choice, Open project and New project are dimmed with the reason on hover. The reason is one property,
`WorkbenchActions.ChoiceWaits`: `ChoiceWaitsForTheRun` while a run goes, `ChoiceWaitsForTheChain` while a press of Process
this master lays out its chain (below), null otherwise; the controls' hover and the log lines of a refused open both say it.
`OpenProject`, `ChooseProject`, `NewProject` and `ChooseImage` refuse on the same property. When the run ends, the image on show is read afresh, unless a read of
another answer is already on its way, which the run's end then leaves alone rather than superseding it through the one
status slot. A project's path is resolved inside that read, off the render thread.

## The three views

Original, Result (the selected step's stored result) and Comparison (the step's input against its result, through the
viewer's `SplitCompareController`). A view the selected step cannot offer is not offered, and the canvas shows the
original with the words saying why: a step that is not run yet, one that is refused or blocked, one that wrote no pixels
(a finding, the plate solve), one whose results are named by its run (a stack's masters, which has no image of its own),
and a first step, which has no input to compare. An original the viewer cannot draw (a folder of frames, a SER capture)
is described in words, in the canvas too. Which pictures a step offers is worked out once with the runner's answer, off the render thread, and
every part of a frame reads that one value.

## New project

A "New project" button stands beside "Open project" in the top bar, on one row of one height and one middle. It makes a
project from a folder of captured frames and then leads through two pages (below) before the workbench opens on it.

**Open project on a capture folder opens its workdir.** A project lives in the capture's `workdir` (`WorkbenchProjects.WorkdirOf`), and New
project refuses a capture whose workdir already holds one, saying to open it. So Open project, given a folder with no `project.json` of its
own whose `workdir` holds one, opens that workdir (`WorkbenchProjects.ProjectFolderOf`, resolved off the render thread in the read): the view,
its runs and the Home entry all name the workdir, never the capture folder. A folder holding its own `project.json` wins over a `workdir`.
Whether a picked folder is the project on show (the Opening band, one record per open, a Locate forgetting its missing card) is asked of
`WorkbenchActions.NamesProject`, which also accepts the capture folder whose workdir it is.

### The two pages (#2553, `docs/designs/workbench/Import.dc.html` and `Workflow.dc.html`)

`WorkbenchState.Stage` (`WorkbenchStage`: Workbench, Import, Workflow) says which page is on show and `WorkbenchState.Import`
(a `WorkbenchImport`, replaced whole) holds what they show. `WorkbenchHost` paints the page through
`WorkbenchScreen.NewProject.cs` and the actions are `WorkbenchActions.Import.cs`; both call only the Lib routines and show
their answers, never a click. While a page is on show the screen lists no viewer regions (`Children` is empty). Opening an
existing project (`Open project`, a project argument) is always the workbench and clears nothing of a page.

- **Import (1 of 2)**: New project picks the folder, makes the project in its workdir (`WorkbenchProjects.NewAsync`, which is
  what a reassignment is saved into), and takes the folder's inventory off the render thread (`CaptureDetection.DetectAsync`: the FITS headers and the folder
  names only, never a grade and no pixel; `WorkbenchImport.HeaderProgress` feeds the "Read N of M file headers" line, and the
  read runs under a token `CancelImport` cancels at once). "Choose a workflow ›" is disabled until the inventory is in. The page
  shows the groups found on the left (mark, name, detail, count, and what needs a look said once; a lights group is named by its
  object, `GroupName`) and the chosen group's
  files as a table: file, "Is" (a dropdown of the kinds a stack takes, `FrameReassignment.Kinds`, and "Detected" to take an
  answer back), why, exposure, filter, sensor temperature, and the night last. There is no Grade column: grading is the frame
  group panel's. A file of kind unknown (`DetectedFile.KindUnknown`) is read from its pixels only through "Read the pixels of the
  N unknown files" (`WorkbenchActions.ReadPixelsOfUnknown`). The "needs a look" callout groups the files by
  reason with counts and names a file only where it is alone with its reason (`NeedsALookSummary`); each file's own sentence is
  on hover, capped at fifteen lines. A guessed kind carries a question mark, never colour alone.
  Columns that do not fit the window are given up from the right (sensor first), never cut. A choice calls
  `WorkbenchProjects.ReassignAsync` and then detects again, so the table shows the saved
  answer. Cancel takes back the project this New project created. "Choose a workflow ›" is the one accent action.
- **Workflow (2 of 2)**: `BuiltInWorkflows.Answer` for the detected facts; those that fit are cards with their one-line why
  (a press selects, a double-click uses it), those that do not fit say why not and cannot be chosen, the best fit is
  preselected, and the chosen workflow's tree (`WorkbenchWorkflows.Tree`) is previewed at the right. "Use selected workflow ›"
  (the accent action, also Enter) writes it through `WorkbenchWorkflows.ApplyAsync` and opens the workbench; "Start from an
  empty workflow" applies the empty one. The DIR.Lib switch of the mockups (DIR.Lib#156) is not used here: nothing on these
  pages is an on/off setting.
- Tests: `WorkbenchImportScreenTests` through `WorkbenchE2E` at DPI 1 and 1.5, with captures at 1280 x 800 and 2000 x 1100 in
  Light, Dark and Night kept under `TIANWEN_KEEP_TEST_OUTPUT=1`.

The older one-step behaviour below (the stack step selected on opening) is what Use selected workflow does with the Quick look
or Empty workflow; the dialog and refusal rules are unchanged.

- **The frame is the only writer of the pages' state** (#2616): `state.Import`, `state.Stage` and `state.NewProjectRefusal` are
  written on the frame's thread. Whatever the pool finishes after an await (the project's made, the detection's answer, the
  header count, a refusal, an `onError`) goes through `HandToFrame`, and `Update` queues its change so the frame reads the
  page as it is when it applies it. A pool write of `Detecting = false` once raced the frame's header-progress copy and was
  written back as `Detecting = true`, so the page waited for ever. A test that reads these after an action pumps a frame first.
- **One folder dialog**, through `IFileDialogs.OpenFolderAsync`: "New project: choose the folder of the capture to stack" (it
  opens where the current project is). The project and every result are kept in **`<capture>\workdir\`** (`project.json`
  and the step store); the frames are read, never written, and the stack's scan never reads anything under `workdir`
  (`StackingPipeline.WorkdirName`, skipped before the header read in `FitsFolderFrameSource.ExcludedFolder`). Cancelling the
  dialog changes nothing: no file is written, no message is shown.
- **The work is the Lib routine's**, `WorkbenchProjects.NewAsync(captureFolder)`, the one `tianwen workbench new <folder>` calls
  (both make `workdir`; `new --project <dir>` and the two-argument `NewAsync` keep a project elsewhere, outside the capture).
  `WorkbenchActions.NewProject` runs the dialog and the routine through the background tracker, never on the render thread,
  and then shows the Import page; the Workflow page's action opens the project through `OpenProject`, so the step bar and the
  status come from the runner.
- **A refusal is said in words.** The routine refuses a `workdir` that already holds a `project.json`, a missing capture folder,
  a capture folder equal to the project folder, one inside the step store and a project folder inside the capture folder that
  is not its `workdir` (the stack would read `project.json` and the store among the frames). A failure the routine throws (a project folder that is a
  file, a read-only folder, a drive that went away) is said in the same words. The words are kept in
  `WorkbenchState.NewProjectRefusal` and shown in the top bar's own row, in the place of the folder ("No project was created: ..."), ellipsised with the
  whole text on hover. No row is reserved for it, so its appearing moves nothing; the next successful open clears it.
- **While a run goes or a master is processed the button is dimmed** with the same reason as Open project
  (`WorkbenchActions.ChoiceWaits`), and `NewProject` refuses too, so no dialog opens: a run writes the store, and a press's
  chain would land on whatever was chosen meanwhile. `NewProjectIsDimmedWithItsReasonWhileARunGoes` asserts the press
  started no work on the tracker (it fails with the guard dropped). A refusal's hover
  is its whole text (`TheRefusalInTheTopBarMovesNothingWhenItAppears`).
- **A project created but not opened is said in words.** If a run (or a chain) started while the dialogs were open, the project
  is on disk but the open is refused: the open project stays as it was and `NewProjectRefusal` says "The project was created
  in <folder> but not opened: <reason>. Use Open project to show it." The reason is read once; when none is left (the run
  ended meanwhile) the sentence names no cause. The text is ellipsised with the whole text on hover, and the log says the
  same. `ANewProjectMadeWhileARunStartsIsNotOpenedAndSaysSoInWordsWithTheWholeTextOnHover` pins it.
- **The two buttons are subtle** in both states, as the mockup draws them: the one accent of the view is the toolbar's Run (or the
  empty canvas's own button). The empty canvas says "Open a project, or make a new one from a capture
  folder, to see the steps of an image."
- **A long name never pushes the buttons off the bar.** The project's folder (cut at its start) and a single image name
  (cut at its end) share the width the buttons leave, each with its whole text on hover.
- Tests: `WorkbenchE2ETests` presses the button with one faked folder pick at DPI 1 and 1.5 (the project is the Lib
  routine's, byte for byte, with one selected stack step; a refusal is said; a cancelled dialog changes nothing; a run
  dims it). No stack is run. `WorkbenchCaptureTests` renders the empty window, a new project, a long capture path and a
  refusal at 1280x800 and 2000x1100 in Dark and Night, and at DPI 1.5.

## What is in the folder: detection and reassignment

Before a project is created, `CaptureDetection.DetectAsync(folder)` (Lib; `tianwen workbench detected <folder>`) says what the
capture holds (#2553, design: `docs/designs/workbench/Import.dc.html`). It is not a second classifier: the files are the
stack's own scan (`StackingPipeline.ScanFramesAsync`: no `workdir`, maps or integrations; another program's finished masters apart),
the kinds are the frame types the scan read, the calibration sets are `CalibrationResolver.GroupCalibration`'s and a light has a dark when
`CalibrationResolver.BestDark` finds one.

- **Groups:** Lights (one per target, exposure, filter, gain, camera; the detail reads `10P/Tempel 2 · 60 s · IDAS LPS-D3 ·
  gain 1600`), Darks, Flats, Bias, Flat darks, Comet track (a `.json` that reads as a `CometTrack`), Needs a look and Not
  stacked (focus, scout, processed, left out by the person).
- **Per file:** place, kind, **why** (`IMAGETYP = Light`; `no IMAGETYP; folder named Darks`; `no IMAGETYP; even field at 48 % of
  full scale`; `set by you (detected: ...)`), exposure, filter, sensor temperature, gain, camera, the object (OBJECT) and the
  night, and an unsure flag. A detection is an inventory and grades nothing (`GradeLights` is off); the grade is
  `CaptureDetection.GradeAsync(capture)`, which the frame group panel asks for in the background (bounded-parallel, each image
  released once graded, `LightGrading.Verdict` read against the graded lights of the file's own light group so a group of another
  exposure or gain never sets its baselines).
- **A finished calibration master of another program** (`DetectedFile.IsFinishedMaster`, #682) stands in a group of its own after the raw frames
  of its kind (`Flats · finished by another program`) and can be given another kind or left out like any file. Its bad pixel map is listed as not
  stacked and is nothing to look at.
- **Order of evidence:** the cards, then the folder's names (the deepest folder holding a whole word such as `darks`), then,
  only if asked (`GuessKindFromPixels`), the pixels for a file both leave open; otherwise that file is `KindUnknown`. **The folder's
  word is the scan's own** (`FolderFrameKind`, `FrameInfo.KindFolder`), so the stack takes such a file for the kind this page says it is;
  until 2026-12-22 only the page read it, and the stack left every such file out. A file whose `IMAGETYP` is a word nobody knows
  says that word and is unknown: its folder does not answer for it. A guess from the pixels (an even field mid-scale is a flat, no exposure and near black a
  bias, stars a light, near black a dark) is always unsure; its numbers are constants on `CaptureDetection`.
- **Needs a look** gathers the unsure files and the lights no dark matches (the file's `Note`); each also stays in the group of
  the kind it was taken for.
- **A reassignment** (`WorkbenchProjects.ReassignAsync`, `workbench reassign <folder> <file> <kind|auto>`) is recorded in the
  stack step's settings in `workdir\project.json` (`reassign`: place inside the capture and kind, or `ignore` to leave the file
  out). It is a setting, so the step's key changes and the stack runs again; the scan applies it through
  `StackingOptions.Reassigned`, and `tianwen stack --reassign path=kind` is the same setting on the verb
  (`WorkbenchStackTests` holds line and verb together). The comet track's request does not apply them. Only a project in the
  capture's workdir holds reassignments: `ReassignAsync` reads `<capture>\workdir`, so a project created elsewhere with
  `workbench new --project` is refused with "has no project in its own workdir folder" and a hint to make one without `--project`.
- **The workdir is left out of every scan of its capture** (`StackingPipeline.WorkdirName`, `<capture>\workdir` only, not a
  `workdir` deeper down); how many files it held is said in the scan's notes and the stack's log ("left out N file(s) under workdir").
- Tests: `CaptureDetectionTests` on synthetic FITS folders.

## Inspecting the lights, and rejecting by hand (headless, #1644)

`LightInspector.InspectAsync` (verb `workbench inspect <project> [group] [--grade]`) answers, per lights group, a row for each light
(`LightInspection`, `InspectedLight`): HFD, FWHM, ellipticity, stars, background, the guiding of its own exposure (unknown where its cards
state none), the grade, the gate's reasons, the person's hand state and what becomes of the light, with the group's `FrameGateLimits`.

- **Before a stack** the numbers are the Grade step's finding (#2649: `GradeFinding.GradesByPlace`, verdicts from
  `GradeFinding.Verdicts`), handed to `InspectAsync` (`readings`), so a look at the lights or a Reject or Restore reads no pixel again; the verb grades for itself with `--grade` (`ReadGradesAsync`). **The Grade step decides**: the lines and
  each light's gate reasons and verdict are the finding's own (`GradeFinding.ToVerdicts`, passed to `LightInspection.Before` as
  `graded`), so a Reject or Restore moves no line until Grade runs again, and the stack after it leaves out the lights Inspect named
  (`InspectBeforeTheStackShowsTheGradesVerdictsAndLinesAndARejectByHandMovesNoLine`). The Stack step's panel does not offer its own
  quality cut or cloud choice where a Grade step that is on comes before it in the same image (`WorkbenchActions.GradeDecidesFor`):
  the cut is set on Grade. Only where no Grade step went before are the lines drawn here by `FrameQualityFilter.Filter`, the stack's
  own routine, over the graded lights not left out by hand, with the Stack step's cut. A light not graded reads unmeasured, never good; a light the grading
  found no stars on is left out by registration, where no keep reaches. A light of a group the stack does not stack (under
  `StackCalibration.MinSubGroupFrames`, 4) reads "left out: a group needs 4 or more lights" (`InspectedOutcome.GroupTooSmall`), graded or
  not, sets no line and is not offered Restore: `InspectAsync` asks the stack's own plan (`StackCalibration.PlanLightGroups` over the
  header scan), the one Calibrate's inspection reads for its "left out of the stack" line, which says it in the same words
  (`InspectedLight.GroupTooSmallWords`). Inspect never says "stacked" of a light Calibrate says is left out. A light of a group the stack's
  group include or exclude filter drops reads "left out: the group is left out by the stack's group filter"
  (`InspectedOutcome.GroupFilteredOut`, `InspectedLight.GroupFilteredOutWords`), is not offered Restore, and Calibrate's inspection says it in the same words.
- **After a stack** the rows are what the stack recorded: `StackManifest` carries each frame's `Metrics`, `Guiding`, `RejectReasons`,
  `Background` and the run's `GateLimits`, all optional (a manifest written before still reads, each absent). Nothing is measured again.
  `Background` is recorded only by a run that judged cloud (`rejectCloud`), which reads the sky anyway; after any other stack the Sky
  column reads `-` rather than the run paying a pass over every frame for it.
- **Reject and restore** are settings of the stack step, `reject` and `keep` (places, as `reassign` names a file), written through
  `WorkbenchWorkflows.WithSettings` by `LightHandEdits` (verbs `workbench reject` and `workbench restore`), so the step's key changes
  and the capture folder is never written. `tianwen stack --reject place --keep place` takes the same. The stack leaves a rejected light
  out before the gate draws its lines, with its own fate (`SkippedHandReject`); a light on the keep list is never left out by the gate or the
  cloud judge (the log says so). Restore takes a hand reject back; for a light the gate or the cloud judge left out it puts it on the keep
  list. A light left out for too few stars or no fit to the reference is not offered Restore (`InspectedLight.CanRestore`): no keep puts
  it in. After a stack, a keep the stack could not honour reads from its fate, "kept by you, but left out: too few stars"
  (`InspectedLight.OutcomeWords`, the verb's and the panel's one wording). Reject wins over keep. Any number of lights is one write of
  the project, both lists of every stack edit of the capture at once (`WorkbenchWorkflows.ChangeProjectAsync`).
- **Which stack edit** is one rule, `ProjectStackEdits`: the capture is the one the first switched-on stack (or comet stack) edit stacks;
  Inspect and Calibrate read that edit's settings, and a hand edit is written into every stack edit of that capture, on or off.
- **The reference** is never a light left out by hand when the score picks it; one pinned by the manifest or `referenceFrame` stays
  (the canvas is theirs to name) and the log says it is left out. A group whose every light is left out by hand is skipped: "no reference
  frame could be picked". Tests: `WorkbenchRejectRestoreTests` (the reference, and one press on two lights over an enabled and a
  disabled stack edit, where a refused second file writes nothing).
- A workflow switch does not yet carry the hand lists over as it does the reassignments.

### The Inspect panel (#1644)

The Lights group's panel is Inspect (`WorkbenchScreen.Inspect.cs`, 440 units wide: `InspectPanelWidth`; the other groups keep their
files panel). Every value and verdict is the Lib's through `WorkbenchInspectTable` (cells, the gate's line per column, which values are past
it, the words for outcome and why); the screen only draws them and the actions (`WorkbenchActions.Inspect.cs`) only route to the Lib.

- **The table.** A row is two lines (a width that holds nine columns on one line would cut text): the file and its outcome, then HFD, FWHM,
  ellipticity, stars, sky, guiding and grade in columns that sit under the header's second line. The gate's line is its own row under the
  header, worded "quality cut" on screen (`≤ 3.10`, `≥ 40`, `-` where a column has none); the outcome a light past it reads is "left out by
  the quality cut", and a light the gate keeps reads "kept" until a stack has run (no fate yet) and "stacked" after. A value past the line carries `▲` and the warning colour, and its hover says
  which line; the marks come from the gate's own `GateReasons`, so they match the stack's gate to the light. Guiding the file does not
  state reads "unknown", never zero, and where no light of the inspection states it (only TianWen's own capture writes the cards:
  `GUIDEPK`, `GUIDERMS`) the column is not shown at all. Its header's hover says what it holds: how far the guiding strayed during
  that light's own exposure, in arcseconds, its largest excursion where the file states it, else its RMS
  (`AColumnNoLightStatesIsNotShownAndTheGuidingHeaderSaysWhatItHolds`). The file column drops the prefix every light shares; the whole place is the hover.
- **Sort.** A header press sorts by that column, a second turns it round; the sorted column wears `⌃` (smallest first) or `⌄`. An unknown
  value stays last either way. Blink, selection and Shift ranges all follow the order shown (`InspectedInOrder`). The caret is an icon
  beside the name in its own room (`SortHeaderCell`): a star-wide name in the auto-wide Outcome cell once had no room and the caret was
  drawn over its last letter, and File's caret once sat at the far end of its wide cell, by "Outcome". A test sorts by every column both
  ways and asserts the caret clears every header glyph and sits just after its own name.
- **A visible gap inside a file name at DPI 1.5** ("ASI2 600MC" in the 1280x800 Night capture) is the text renderer's glyph advance at
  that scale, not a space or a break: the name is one text leaf, and at DPI 1 the same name draws without it.
- **Inspection is read off the render thread** (`RequestInspection`, `tracker.RunGuarded`); an answer to an older ask is dropped by a
  generation counter, and a refusal is said in the panel. The ask walks headers and the project only ("Reading the lights' headers."
  for that instant); it grades nothing.
- **The legend** under the tree is the mockup's five marks and ▶; the mark of a step that keeps no file (∘ made when needed: a crop,
  worked out from its input when the step after it asks) and of a step switched off (– off) join it only where the tree shows one
  (`StepWording.LegendFor`), so no mark on screen goes unexplained. It is one line, cut with an ellipsis where the tree is narrow and
  whole on hover: wrapped, it took three lines of the tree at every width.
- **The tree header** is the workflow's name, + Step and Remove on one row where the name fits whole; where it does not ("Custom
  workflow" in the 300-unit tree) the buttons take a row under it (`OrWhenNarrow`), so the name, which says where you are, is never cut.
- **The run's log** takes each step's lines as the step said them (`WorkbenchRunOptions.SayUnnamed`): its own "Step 2, Gradient: ran"
  lines name the step, so the runner's "[m 2 gradient]" shorthand, which the CLI keeps, is not put in front of each. A run that ends says
  what it ran: "Ran Stack: it is up to date.", "Ran 3 steps: Calibrate, Grade and Stack.", "Nothing to run: every step was up to date."
- **The pixel strip** shows no readout on the Log and Files views, which show no picture; it names where the results are kept from the
  project's own folder ("Results kept in workdir\store", as the mockup does), the top bar carrying the whole path, which is on hover.
- **A missing master is said with its reason while the calibration line is folded** ("no dark: the darks make no set of two frames or
  more, ..."): a bare "no dark" beside a Darks group that lists a file read as a contradiction until the line was opened.
- **The run strip** (`RunBar`) is the mockup's line where it fits: "Last run:", the words, the timing, the bar and the count of steps up
  to date. Where the column is too narrow for all of them (the canvas beside the Inspect panel) it is the words alone before the bar, cut
  with an ellipsis, the whole line on hover (`OrWhenNarrow`): never text drawn over text.
- **While Grade runs.** Before a stack the numbers are the Grade step's finding, which comes when it ends
  (`WorkbenchState.LightReadings`; the status read after its run asks again). Until then the panel says "Grade is running: N of M lights.
  The numbers come when it ends." (`WorkbenchInspectTable.GradingLine`, the frames panel's progress words plus the tail), and a light the run
  has not reached reads "grading…" where its outcome stands (`OutcomeCell`, hover `OutcomeHover`), never "not measured". The line goes
  with the run; a group the stack already answered for waits on nothing and shows none of it.
- **Blink.** Previous and Next (Left and Right, `.WithShortcut`) step through the shown order, wrapping, and show the light on the canvas
  through `ShowFrameFile` (the capture's own file, never written). Play steps every `BlinkInterval` (700 ms) on `ITimeProvider.SleepAsync`
  under a linked token: Stop, choosing another group or step (`EndInspect`), the app ending or `BlinkMostTime` (10 min,
  `time.CancelAfter`) ends it. The current light is scrolled into view only while the pointer is off the list, so a list under the
  pointer holds still.
- **Reject and Restore** act on the selected rows (click selects one; Shift extends from the last pressed row, Ctrl adds or takes off) and
  call `LightHandEdits` once for the selection, one write a press. The project is then read again, so the stack step shows stale on reject and fresh again on restore; the
  buttons say why they wait (nothing selected, a run under way, nothing in the selection to change). A refusal is said beside the lights
  until the next press (`WorkbenchState.HandRefusal`, apart from the inspection's own, which the read after it clears).
- Tests: `WorkbenchInspectPanelTests` (the headless host on the fake clock at DPI 1 and 1.5; captures at 1280x800 and 2000x1100 at DPI 1
  and 1280x800 at DPI 1.5 in Light, Dark and Night with 135 lights and long names, asserting nothing is cut without its whole text on
  hover and that every text of the panel, the header, the warned cells, the outcome words, the dim cells, the selected rows and a hovered
  row, meets contrast against the pixel it is drawn on: 4.5 to 1, Night 3 to 1; and the loading state: mid-run with no readings the
  progress line and "grading…" on every row, at the run's end neither). Mockup: `Main.dc.html`, changed first.

## Calibration: what the lights take, and why (#1644)

`CalibrationInspector.Inspect` (verb `workbench calibration <project> [group]`) answers, per lights group the stack stacks, the four
masters it takes (`CalibrationRole`: the dark, the flat, the flat's own offset, and the bias that stands in where no dark fits), each as a
`CalibrationPick`: the master's set in words and its key (`MasterSlug`, as the stack's log names it), its frame count and paths, the
reasons in words (temperature, gain, offset, exposure, filter, how far the capture date is), and its state (`CalibrationState`): built
when the stack runs, already in the masters folder, already applied (the lights' CALSTAT), missing, or not needed.

- **The choice is the stack's own, never a second matcher.** `StackCalibration` holds what `StackingPipeline` runs on: the master sets it
  builds (`PlanMasters`: one a calibration set of two frames or more, the flat's pedestal suffix), the lights groups it stacks
  (`PlanLightGroups`: per rounded degree unless a temperature tolerance joins them, the include and exclude filters, the pier-side split,
  groups under four lights left out as ghosts), and per group the dark, flat and bias it takes (`ChooseFor` over `Match`: the CALSTAT read
  guard first, then the resolver's gates and penalties as the stack adds them). The inspector reads the same routines. It is not the
  dataset bake (`CalibrationResolver.Choose`): **the stack scales no dark's level**, so a dark inside the exposure band goes on with the level it has and
  the reasons say how far its dark current is off; of its warm photosites a light loses as much as it has (`DarkWarmth`, #455), whatever the headers say; **a bias stands in only where no dark fits**, to take the offset out before the flat
  divides; **a flat of another telescope is ranked last, not refused**, so a group with none of its own takes another's, said
  with its fix (`CalibrationPick.NeedsAttention`). A flat of another known filter neither takes (`CalibrationResolver.StatesAnotherFilter`): the
  group goes without, and the row names the filters that are there. A flat's reasons are the filter, the telescope and the days, the order it is chosen in;
  its temperature is none. Another program's finished masters are among the sets (`PlanSets`), named by their file where one is taken.
- **Cached** is the stack's own check (`MasterSet.IsBuiltIn`): the master's file in the project's masters folder
  (`StepStore.MastersIn`), where the Calibrate step builds them and the Stack step takes them from, declares these very frames.
- **A missing master says what is missing and what fixes it** (shoot darks at the lights' exposure, gain and temperature; flats for the
  lights' filter on this optical train; a bias or darks at the flat's exposure; darks or a bias when neither takes the offset out). A set of
  one frame builds no master, so it is taken by none. Groups too small to stack, and groups the stack's group filter drops, are said once each (`CalibrationInspection.LeftOut`).
- **Kinds are the stack's scan's**, the person's reassignments laid over, with the stack step's grouping settings
  (`StackOperation.OptionsOf`).
- **In the window**: the Lights panel carries a Calibration line per lights group (`WorkbenchScreen.Calibration.cs`), folded to one line
  (`takes dark, flat; no flat offset`, in the warning colour when something is missing or not the lights' own) so the metrics table keeps
  its room; a press shows each master with its reasons and the fix. The Darks, Flats, Bias and Flat darks panels say which lights groups
  take their files and in which role, or that none does and why a set can go untaken (it loses to another set, does not fit, makes no set
  of two, or is a correction the lights' CALSTAT already applied). The inspection is read off the render thread (`RequestCalibration`)
  when a group is selected and when a file is reassigned. Mockup `Main.dc.html`, changed first.
- Tests: `CalibrationCoverageTests` (synthetic headers in memory for the words; and the real pipeline on small FITS captures where the
  stack's rule and the bake's differ or there is a choice to get wrong, another filter's flat, raw and finished, a warm flat of the night against a cold one weeks old,
  a 30 s dark on 60 s lights, lights at two temperatures, no dark with a bias, dark flats against a bias, another program's masters, asserting the inspection names the masters the stack's log names, and that the
  masters it built read as cached) and `WorkbenchCalibrationPanelTests` (the headless host at DPI 1 and 1.5; captures at 1280x800 and
  2000x1100 at DPI 1 and 1280x800 at DPI 1.5 in Light, Dark and Night, nothing cut without its whole text on hover).
- Calibrate as a step of its own (a calibrated light kept in the store, #2567) is not part of this.

## Choosing a workflow, and editing the steps

`BuiltInWorkflows` (Lib, `WorkbenchWorkflows.cs`) holds seven fixed templates, each an edit list and a fit rule, in the order the best
fit is chosen (the first that fits): **Comet, colour camera** (stack on the comet and on the stars with `comet-stack`, finish each,
blend the comet onto the stars), **Narrowband, colour camera** (Deep sky with `separate-lines` right after the white balance, and
`stretch`, `normalize-lines` and `foraxx` at the end; only behind a filter that passes two emission lines and no other light, so it stands
before Deep sky, which fits such a night too), **Deep sky, colour camera** (stack, crop, gradient, white balance, deblur, remove stars, denoise on the
starless plate, add stars: the mockup's order), **Mono LRGB** and **Narrowband SHO** (a mono camera through at
least two filters of the kind, each filter read by its whole name through `Filter.FromName`, never by a letter inside it; both only
stack for now, there is no combine step yet), **Quick look** (stack, crop, stretch) and **Empty** (the capture
only; it fits everything, so it is the last resort). Every stack comes after a calibrate and a grade. There are no gates: that is W9.

**A built-in workflow runs to its end on any computer.** Until 2026-12-22 the colour ones stopped: a stacked master states no white
balance, which the step refused, and a computer without a licensed BlurXTerminator refused the deblur. Now the white balance is
measured from the master's stars, through a line-selective filter too, and is `optional` in the template, so a field that cannot
be solved goes on with its colours as they are. A step the workflow can do without (`WorkflowTemplate.DoesWithout`: deblur, denoise)
and nothing on this computer serves is not written into the project; the page's preview, the project, a switch and the verb take that
one answer (`StepsFor`), and each says which step was left out and what it needs ("Without Deblur: it needs RC-Astro's BlurXTerminator,
installed and licensed, on this computer."). `WorkbenchWorkflowRunTests` runs them to the end.

- **Facts and fit.** `WorkflowFacts.From(detection)` reads the lights (after reassignment), whether the camera is colour
  (`DetectedFile.Colour`, from the sensor type; unknown is not taken for colour), the distinct filters, whether the main group's filter
  passes two lines only (`TwoLines`, by its curve in `FilterCurveDatabase`, which the detection loads for a colour camera's lights; null
  where no curve is known of it, and the card says so), a comet track and the main light
  group's slug: that of the group the stack will make the most lights of, asked of the stack's own plan (`StackCalibration.PlanLightGroups`;
  the first light's group need not be stacked at all). It is what an image that starts from a stack's result names. Each rule answers
  fits or not with one line: colour camera, one filter, a comet track; or the first thing that rules it out. Every workflow with steps
  needs four lights that stack together, the stack's own floor (`StackedLights`, `StackCalibration.MinSubGroupFrames`).
- **Apply.** `WorkbenchWorkflows.ApplyAsync` writes the workflow's images and edits and its id (`Workflow`) into `workdir\project.json`,
  with what it wrote (`WorkflowOrigin`, one line per edit). The step store is not touched: a step with the same settings and inputs
  finds its result by its key. The person's frame reassignments are carried into the new stack step. A comet's track that could not be
  fetched does not stop it: the project is made, its comet stack is blocked until a track is there, and the answer says so
  (`ApplyWorkflowResult.Unfetched`): in one sentence under the tree, where Fetch the track stands, and from `workbench apply` with where the
  track belongs and what to type (`UnfetchedTrack.InFull`).
- **Hand changes.** `HandChanges` compares each image's steps in order with `WorkflowOrigin` (a sequence diff without the edit's
  index): a step added, removed or changed counts one wherever it is, and the steps after it moving are not changes of their own
  (reassignments are the capture's and do not count). A project that records no workflow (`workbench new`, the steps before #2553)
  counts every step, since all of them are the person's. The screen asks before a switch only when it is above 0 ("Your 3 changes to the steps are
  replaced; results that are up to date are kept"); `workbench apply` needs `--replace` for the same case.
- **An outgrown workflow is renewed.** A built-in workflow's steps change between versions, and a project an earlier one wrote can hold
  a step the runner now refuses (10p_tempel: an earlier Quick look put Crop straight after Stack in one chain). When a project is opened
  whose workflow is a built-in one, `HandChanges` is 0 and a step is refused, `WorkbenchActions.RenewOutgrownWorkflow` applies the
  workflow again from the capture, once a session per project. Nothing of the person's is lost: there are no hand changes, the frame
  reassignments are carried, and a step that is the same finds its result by its key. Where the workflow gives the steps the project
  has (its `WorkflowOrigin` unchanged) nothing is read again and nothing is said; otherwise the tree says so under it
  (`WorkbenchState.TreeNote`, `RenewedWords`) until the next change of steps or project (an open of another project drops it). The
  capture's headers are read first and the steps written after, and only over the steps the renewal was decided on
  (`WorkflowApplyOptions.Shown`), so a change made by hand while the headers were read is kept. A renewal
  answers only for the project it was asked of: if that project was closed or switched, or a run started, while the renewal was on its
  way, its answer is dropped. Where the answer is dropped for a read of the same project (an image chosen meanwhile), that read may have
  found the steps from before the renewal wrote them, so the project is looked at again when its status is on show. A renewal never asks
  the network: it happens on an open that nobody pressed anything for, so a comet track not at hand is not fetched
  (`WorkbenchActions.DeclineTrack`; a workflow the person chooses asks through `WorkbenchActions.FetchTrack`, Horizons where none is
  given), and the comet stack stays blocked until the person asks for the track. A project with a hand change keeps its steps
  and its refusal, for the person to choose a switch.
- **Add and remove a step.** `AddStepAsync` inserts an operation of the catalogue at its defaults after a given edit (-1 first),
  refusing an unknown operation or image, a bad index and missing inputs; `RemoveStepAsync` refuses a step whose result another image
  starts from (remove the branch first). Each takes the image **as it is shown** and refuses where the project's steps are others by
  then, under the project file's lock, as do a setting and the On switch: a step's number means the steps the person saw.
- **The tree.** `WorkbenchWorkflows.Tree` makes rows (`Source`, `Image`, `Step`, `Split`, `Join`, each with a depth) from the images'
  starts and the edits' inputs: a step that gives an extra result (remove stars) or several results to several images is a split, its
  branches and the steps after it one level in; the image that goes on from a step's named result (a stack's master) is drawn one
  level in under that step; a step that takes another image is a join, drawn back out where it takes a sibling branch.
- **Verbs.** `workbench workflows <folder>` lists each workflow in its card's words (a fitting one's start with "Fits", a
  refusal is headed "does not fit"), the best marked; `workbench apply <folder>
  <workflow|best> [--replace]` applies one and prints its tree.
- Tests: `WorkbenchWorkflowTests`.

## The stack's masters and "Process this master"

A stack names its results by its run (`IRunNamedOperation`), so the stack step has no image of its own. Its panel therefore
has a "Masters" section between the run controls and the views, fed from `StepReport.Results` (one master per target and
filter group), by `WorkbenchStepPanel.Masters`.

- **Before the stack has run** the section says "The masters come once the stack has run: one for each target and filter
  group." and lists none. A stack that ran and gave none says "The stack gave no masters."
- **After it** each master is one row: its group name (cut at its end, the whole name on hover) and a "Process this master"
  button. All rows share one height and one middle, and the buttons share one width column, so a long group name gives way
  and never pushes a button off the panel.
- **A press is the Lib routine's work**, `WorkbenchProjects.AddMasterChainAsync`, the one the `workbench process` verb calls. It
  adds the enhance's chain as single steps (starless, stars, result, with the result named for the group, given a unique name with a
  `-2` suffix when the name is taken). `WorkbenchActions.ProcessMaster` runs the routine through the background tracker, never on the
  render thread; the open of the chain's result image (and its selection) is applied by the frame, which also ends
  `IsProcessingMaster` there, after the open or its refusal, so no choice lands between the chain and its open. An error or a
  cancel ends it through the same handover, in order.
- **A second press for the same group is not refused**: the routine names the new chain uniquely, so both are kept.
- **A refusal is said in words** beside the list (`WorkbenchState.MasterRefusal`, "<group> was not processed: ..."), for
  example a stack whose files the store has lost ("run it first"). The next open of a project clears it.
- **The buttons are dimmed with their reason** (`ProcessMasterWaits`) while a run goes, while the steps are being read or changed and
  while an earlier press is still laying out its chain (`WorkbenchState.IsProcessingMaster`); `ProcessMaster` refuses in the
  same cases. While a press runs, Open project, New project and the image box (where it is offered) are dimmed with
  `ChoiceWaitsForTheChain` on hover, and `OpenProject`, `ChooseProject`, `NewProject` and `ChooseImage` refuse, so a choice taken meanwhile is not
  landed on by the chain's own open (which goes through a private path that skips that guard).
- **A chain created but not opened is said in words.** If a run started after the press passed its guard, the chain is on disk
  but its image is not opened: the stack step stays selected (its panel, the masters list and the toolbar's Stop stay on screen),
  `MasterRefusal` says "<group> was processed but its image was not opened: <the run's reason>. Choose it from the image
  box.", and the log says the same. `AChainMadeWhileARunStartsIsNotOpenedAndSaysSoInWordsLeavingTheStackStepSelected` pins it.
- **The chain is added under the project file's lock**, re-reading `project.json` there, so a second press or the CLI while
  the app is open never drops the other's images.
- Tests: `WorkbenchMastersE2ETests` at DPI 1 and 1.5 (no masters before the stack; one row per master after it; a press adds
  the chain as the routine does and shows its result; a second press is named uniquely; a lost master is refused in words;
  the dimmed buttons). `WorkbenchCaptureTests` renders one master and several long group names at 1280x800 and 2000x1100
  in Dark and Night, and at DPI 1.5.

## A comparison the viewer cannot show

A Comparison opens the step's input, turns the split on and opens the result, whose upload moves the input's textures aside
(`WorkbenchViewDriver`). Each half is the picture as the Input and the Output view show it, also where one is linear and the other stretched, or
where the step turned or resized the picture ([before-after-slider.md](../plans/before-after-slider.md#the-workbench-compares-pictures-of-other-kinds-and-sizes)). Where
the graphics card has no room for the second picture, or the input's file cannot be read, the split goes off and the person gets the result
alone, and the panel says so with the viewer's reason (`WorkbenchState.ComparisonRefusal`, cleared when another picture is asked for).

## What W2 leaves out

- Editing a setting a control cannot hold (a list or a record: the gradient's exclusion polygons, a white balance), and a slider with a numeric field (DIR.Lib#330): the field stands in. A drawn edit (the exclusion polygons on the image, a crop's rectangle) is W6.
- Gates, and a workflow's own editor (W9).
- The other screens: the planetary steps (W3), deep-sky import, inspect and calibrate (W4), register and integrate (W5),
  processing and colour (W6), profiles and batches (W7).
- Packaging and release (W8).
