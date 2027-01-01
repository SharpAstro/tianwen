# Operations, edit lists and the step store

The headless core of the processing application (Astro Photo Stacker): what an operation is, how an image's edits are
kept, where their results go and what decides whether a step runs. The design and the why are in
[stacking-workbench.md](../plans/stacking-workbench.md) ("An operation", "The edit list"); this page is how the code
does it. Phase W1, #1641. The code is `src/TianWen.Lib/Imaging/Workbench/`, and the verb is `tianwen workbench`.

## The four things

| Thing | Type | What it is |
|---|---|---|
| Operation | `IOperation`, `Operation<TSettings>` | One unit of work: typed settings, one routine, one command-line verb |
| Edit list | `ProjectImage.Edits` | An original file and the ordered edits made to it. The original is never written |
| Step store | `StepStore` | A folder of results, one file a stored step, named by the step's key |
| Project | `WorkbenchProject`, `project.json` | A folder: the images with their edit lists, beside the store |

`WorkbenchRunner` reads a project, works out every step's key, takes from the store each step whose key is there and
runs the rest.

## An operation

An operation is described once (`OperationDescription`: id, version, title, verb, how its output is kept, the images it
takes besides its own, its settings) and everything else reads that.

| Member | What it is for |
|---|---|
| `Description` | What it is. The id and the version are part of every step's key |
| `DefaultSettings`, `TryReadSettings` | Settings as JSON, read into their canonical form: every setting written (but one left out at its default, below), in the type's own order, on one line. A setting the operation does not have is refused |
| `Refusal(settings)` | Says in words why these settings cannot be run, before anything is read |
| `ServedBy(settings)` | What makes the pixels beyond the operation's own code: the backend and model of a step a model serves. Part of the key. Empty for a step a model has to serve and none does here; `Description.Needs` then says in words what it takes, and a workflow that can do without the step leaves it out (`WorkflowTemplate.DoesWithout`) |
| `CommandLine(settings, inputs, output)` | The command that does the step from a terminal, program name first. It writes beside the store, never into it (below) |
| `RunAsync(settings, inputs, outputPath, say, ct)` | The work: reads its inputs, writes one FITS file. The verb's routine |
| `Derive(settings, inputs)` | `IDerivedOperation` only: the result as an input for the next step, with no file |
| `FindAsync`, `Apply`, `Write` | `IFindingOperation` only: find it out and write the finding; the input with the finding applied, for the next step; the result as the file the verb writes, from a finding made before |

The rules that bite:

- **A step writes its result on its input's scale** (#2202). A step that needs [0, 1] divides on the way in and multiplies back on the
  way out: `Image.BackOnTheScaleOf` for an input in ADU (`GradientOperation`, its background too), `Image.ThroughModelRangeAsync` for a
  unit-referred one with a lifted star, `NarrowbandCombination`'s one scale for several masters. Otherwise a file no longer compares with
  its siblings. The enhance does the same (#2804, the owner's decision of 2026-12-17): its models work on [0, 1], where RC-Astro clips,
  and its linear result is multiplied back: by its input's ADU divisor, or, for a unit-referred input with a lifted star, by what
  the pipeline divided it by, the sensor full scale where that stands above the peak, else the peak (`SharpenResult.ModelRangeDivisor`, `Image.BackOnTheScaleOfAnEnhanceOf`; never inside `BackOnTheScaleOf`, whose
  other callers did not divide). The step, `image sharpen` and the node's enhance endpoint all do it. Only what is a picture's stays on [0, 1]: the stretch, a stretched enhance, the combine.
- **A verb's work is its operation's routine.** The verb builds the settings from its options and calls the
  operation; the runner reaches the same method through `IOperation`. `image linear-fit` calls
  `LinearFitOperation.RunAsync`; `image flatten` calls `GradientOperation.ExtractAsync` and writes with
  `OperationOutput.WriteWithCounts`; `image crop` and `image autocrop` build `CropSettings` and call `CropOperation.TryResolve`
  (the four numbers, or `MasterAutoCrop.Scan`, handing the scan back for the verb's declined and margin lines) and
  `CropOperation.Write` (`MasterCrop`); `--dry-run` stops between the two. An operation adds nothing between its routines. `WorkbenchVerbParityTests` runs every step's
  printed command line through the real `tianwen image` command and compares the files to the byte.
  **`image sharpen` shares less than the others.** It takes its start and its program from `EnhanceOperation`
  (`Start`, `ProgramAsync`) and then runs the pipeline and writes its files itself, because it also stretches the
  plates and can write each by itself; `EnhanceOperation.RunAsync` runs the pipeline and writes for a project. So the
  two share the program and not the run, and `WorkbenchEnhanceParityTests` is the one thing that holds their files
  together.
- **A step's command line writes beside the store, never into it.** Its output is
  `<project>/<operation>-<the name the store gives the result>`. What is in the store is taken for what its key names, so a
  copied line run with one number changed would replace the step's result and every later step would take it (it did until
  2026-12-22). An input that is made is named by its file, an original or a result in the store; one that is not made yet by the
  file the earlier step's own line writes, so the lines of a status run one after another in a terminal make what a run makes
  (`TheLinesAStatusGivesBeforeAnythingRanMakeTheRunsFilesWhenRunOneAfterAnother`). A stack's line writes a folder, and a master
  in it is named as the verb names it (`IRunNamedOperation.FileNameOf`; a drizzled master's `_drizzle` is not known before the
  stack ran). After a Calibrate or a Grade the stack's line names the folder of frames: the verb takes no grading file, so that
  line judges the lights again by itself.
- **A setting is a settable property with its default.** The JSON source generator gives an absent init-only property
  its type's default, not the declared one, so `{ get; set; } = default` is the only form. The type goes into
  `OperationSettingsJsonContext`, which refuses a member the type does not have: a misspelt setting must not run at its
  default and say nothing.
- **Other pixels for the same settings is a new `Version`.** A changed algorithm or a changed default raises it, so a
  result of the old code is never taken for the new code's. Adding a setting changes the canonical settings, and with
  them every key of that operation; that costs a re-run and is never wrong. The one exception is a setting that is left
  out of the canonical settings at its default (`[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]`, as
  the enhance's `removeHalos` is): a step that does not ask for it keeps the key, and the stored result, it had before.
  Take it only where the setting at its default makes the same pixels as before it existed, and where that default is
  the type's own (`false`, zero, null), which is what the condition compares with. Changing such a default later raises
  the `Version`, like any default. The enhance's default program is pinned step for step by a test
  (`WorkbenchEnhanceParityTests`), so a change to `LinearEnhanceProgram.For` fails there until the version is raised
  with it.
- **What serves the step is in its key.** `GradientOperation.ServedBy` is `classical` or the registered corrector's
  name, so on a computer where `auto` means GraXpert a result is not taken for the classical fit's. The enhance's is the
  pipeline's word for every role (`SharpenPipeline.DescribeRoles`), asked with the options the step's settings make:
  a role whose backend follows from them is named by the one they choose (`IEnhancerAvailability.NameUnder`), so a
  step that says `backend: tianWen` is keyed by the in-house model where RC-Astro is licensed too, and one that
  says `gradientBackend: classical` by the classical fit where GraXpert is installed too. A role the settings
  leave out is not named: a step with `gradient` off runs no corrector, so installing or removing GraXpert moves no
  key of it, and the same for a denoise, a deconvolution and the stellar sharpening left out. Nor is a role the
  program leaves out on EVERY image: where a deblurrer serves mono and colour alike
  (`SharpenPipeline.DeblurServesEveryInput`) its whole-frame deblur always runs, so the stellar sharpening never
  does and the starless deconvolution only with its blend stated, and a status says `deconvolve left out` as the run
  does. An in-house enhancer's name carries its model file, so a retrained model is another key. An RC-Astro
  role's name carries the model version a run uses, as "RC-Astro NoiseXTerminator (nxt) ML3.1": the newest one
  installed, read from what the CLI says of itself (`rc-astro --json`, `IRcAstroCli.ModelVersion`) and not from the
  licence line, whose "licensed through ML3" covers ML3.1. A new model is another key. The CLI's own version is
  not in the name: 2.6.10 and 2.6.11 gave the same pixels to rounding, and a key that held it would run every
  RC-Astro step again after each update for nothing; it is said in the result's header. Naming an RC-Astro role asks whether
  its product is licensed, which is a
  subprocess, so **the runner asks what serves once for an operation and its settings in a plan**
  (`WorkbenchServedTests`), on a status as on a run.
- **A refusal is an answer, not a throw.** `OperationOutcome` says which kind (`Input`, `Failed`, `NotServed`: the
  verbs' exit codes) and why. A cancellation is thrown and never caught as a failure. What an operation throws all the same (a
  disk that is full, a file another program holds) the runner makes the step's refusal, with the message: the step is `Refused`,
  what comes after it `Blocked`, and the other images of the run go on.
- **A stored step reads a file and writes a file.** `OperationInput` is a file, or the result of a derived step. Only a
  derived step hands its result over in memory, and only to the step after it.

## Stored and derived

- **Stored** (`gradient`, `linear-fit`, `enhance`): the result is written into the store by the run that made it, and
  found there by its key ever after.
- **Derived** (`crop`): the edit holds the rectangle or the rule (`auto`); the pixels are cut out of the input when the
  next step asks, and no file is written. A derived step has a key like any other, so a changed rectangle changes the
  key of every step after it. Its `RunAsync` is still its verb's routine: `tianwen workbench run --image <name>
  --export <file>` writes a derived result as the file `image crop` would write.

**What a derived crop carries.** Handed on in memory it is the pixels, the moved plate solution, and its source's maps, each
cut with the same rectangle when a step asks for it (`OperationInput.WithMaps`). Written as a file from a FILE it also
carries the alignment and stack cards and the map sidecars (`MasterCrop.CropLoaded`). Written from an input made in memory (a crop
of a crop, a solve after a crop) it has the maps that input hands on (`OperationOutput.WriteMapsOf`) and no cards, since there is no
header behind it.

**A step asks for a map one way** (`OperationInput.ReadMap`), whatever its input is made of and whichever process runs it: the
sidecar beside the input's file, or what its derivation hands on. That goes for the automatic crop too: until 2026-12-23 it looked beside
a file alone, so a crop of a crop judged its edges by their noise with the coverage at hand. The step worker is handed a derived input as a file with every
map beside it, written so that it reads back to the bit (`WriteMapBeside(..., exactly: true)`). Until 2026-12-22 the two processes
were handed different maps after a crop, so one project gave other pixels in the app than from the command line.

**It is asked for with the image's own size**, and a map on another grid is let go: it describes other pixels. What cuts a map asks
with the size of what it cuts, BEFORE the cut (`CropOperation.Derive`, `SharpenCoverage.For` for the viewer's crop): a rectangle fits
inside a larger map too, and the piece has the crop's size and passes for the crop's own.

**The frame counts go on with a result.** A step whose every pixel lies where its input's does writes its input's coverage and
saturation beside its own result (`OperationOutput.WriteWithCounts`), for they say the same of it: SPCC leaves out the stars that
were saturated in the frames, a crop finds where the master is whole, a denoise holds a thinly covered border to its own noise.
The steps that do are `gradient`, `white-balance`, `deblur`, `denoise`, `denoise-colour`, `remove-giants` and `remove-stars` (its
starless plate).
The measured noise (the standard error) never goes on: a step that changes the values changes it. A step's verb writes the same
maps (`AStepThatHandsItsMastersFrameCountsOnWritesTheMapsItsVerbWrites`), and the chain of single steps is the one-step enhance on
a master with its counts beside it too (`TheChainOnAMasterWithItsFrameCountsIsTheOneStepEnhance`).

**No two images share a map.** What lies beside an image, its maps and a stack's manifest, is named from the image's own name in one
place (`IntegrationFitsWriter.SidecarBaseOf`): `master.fits` leaves its ending out (`master.coverage.fits.gz`), any other FITS file
keeps its whole name (`master.fit.coverage.fits.gz`). So whatever is written, copied or removed beside one image is never another's,
and no writer has to look who else is in the folder. Until 2026-12-23 every ending was left out: a crop, a step's result or an export
written to `master.fit` beside `master.fits` replaced that master's maps or took them away, and a list of special cases in the writers
missed one of them.

**An image is written under a FITS file's name.** An export, and every verb that writes one FITS file, puts `.fits` after a name that is
not one (`Image.FitsOutputPath`): nothing here reads a file without the ending as FITS, and its maps would lie where those of the `.fits`
of that name are. The parity tests give the verbs names without an ending, so a new one is held to it. Two read the name for more, and
say so: `image convert` refuses one that does not end as the format asked for does, and `image align` takes one that is not a FITS file's
for the folder its results go into. A name that ends in `.fits.gz` is kept and the file is written compressed, the export of a stored
result included, whose stored file is not (`StepStore.TryCopy`). One that ends in `.fz` is not kept: nothing here writes that
compression. An export first takes away what an earlier file left beside its path (its maps, the sensor's, its manifest), and is refused
where one cannot be removed (`StepStore.TryCopy`).

**What a no-pixel step does with its input's maps.** A step that writes no pixels (the plate solve)
hands on its input with the input's file path and the maps a derived input has (`OperationInput.FromDerivation(name, source, ...)`), so
what comes after it is handed the maps it would be on the input: `[solve, crop auto]` crops as `[crop auto]` does, and
`[crop, solve, denoise]` denoises as `[crop, denoise]` does. Until 2026-12-23 it kept the path alone, which a crop has not.
Its verb agrees: `tianwen solve -o` carries the map sidecars to the file it writes, as a crop of the whole frame does
(`MasterCrop.CarrySidecars`), so `tianwen solve -o` then `image autocrop` finds them too. `-o` cannot name the input
(`--update-fits` is the flag that writes it). Either way a master keeps the cards the stack wrote (frame count, strategy, alignment):
`SolveOperation.WriteSolved` is always told which file the image was read from. Written in place without it, a solved master came back
with none of them (2026-12-23).

## An operation that writes no pixels

A plate solve finds something out about its input and changes no pixel (`OperationOutputKind.Finding`, the plan's
"metadata"; `IFindingOperation`, `FindingOperation<TSettings>`).

- **What the store keeps is the finding**, a small file, under a key of its own (`StepKey.OfFinding(step)`). The step's
  own key names the image the step gives, which has no file in the store; a step's command line writes that image into
  the project's folder, so nothing written by hand is ever taken for the finding.
- **The step after it takes its input with the finding applied** (`Apply`): the pixels of what is before the step, and
  the finding. So such a step needs what is before it whenever it is needed itself, even when its finding is kept.
- **It is not run again while its finding is in the store** (`Kept`), and a refusal keeps nothing.
- **Written as a file it is its verb's file.** `workbench run --export` writes it from the finding the run made or kept
  (`Write`), and finds nothing out a second time.

**The plate solve** (`solve`, `tianwen solve`) is the first. Its finding is the plate solution as a FITS header with no
data (`PlateSolutionFile`): the cards `WCS.WriteToHeader` writes, read back through `WCS.FromHeader`. So the step after
a solve works on the numbers a verb reads off the solved image, to the last digit a card holds.

**The solved image is written from the solution as a header holds it** (`PlateSolutionFile.AsHeld`,
`SolveOperation.WriteSolved`). A card keeps fewer digits than a double, and a long number is written in another form
than a short one, so the solver's answer and the same answer read back from a file would give two files that differ in a
card's text and in no digit. Held once, a solution is written the same way ever after, which is what makes the verb's
file and a step's export one file.

- `tianwen solve` builds `SolveSettings` and calls `SolveOperation.SolveAsync`, and writes the solved image with
  `SolveOperation.WriteSolved`. It gains `-o`: the image with the solution in a file of its own, the input left as it
  is, which is how a project's solve step is done from a terminal (`--update-fits` still writes the input in place).
- **Which solver answered is not in the step's key.** The solvers are tried in order of priority until one answers,
  and every answer is a solution of the same sky; installing another solver must not run again every step after a
  solve. A host with no solver has the operation, and its step says so when it runs.
- A solve that finds nothing is a refusal of the step, kept nowhere and tried again by the next run.

## The operations

`tianwen workbench operations` prints this list from the code: each operation with what it takes and gives beside
its own image, and every setting at its default. An edit names an operation by its id.

| Id | Kept | Verb | The images it takes after its own |
|---|---|---|---|
| `crop` | derived | `image crop`, `image autocrop` | |
| `gradient` | stored | `image flatten` | |
| `linear-fit` | stored | `image linear-fit` | `reference`: the master whose scale it is put on |
| `align` | stored | `image align` | `reference`: the master whose grid it is put on |
| `continuum` | stored | `image continuum` | `continuum`: the broadband master the continuum is read from. A colour camera's line master takes a colour one, and every colour is measured and subtracted with a scale of its own; a mono line takes, of a colour one, the colour its filter's line lies in (read out of a longer filter name too), and is refused where the filter names none (`ContinuumSubtractor.ContinuumChannel`) |
| `add-line` | stored | `image add-line` | `line`: the narrowband master whose emission goes in |
| `luminance` | stored | `image luminance` | `red`, `blue`, and optionally a measure copy of red, green and blue. Its own image is green |
| `lrgb` | stored | `image lrgb` | `luminance`: the luminance whose detail it is given |
| `add-stars` | stored | `image add-stars` | `stars`: the stars a star removal took out |
| `blend` | stored | `image blend` | `comet`: the starless comet, from the stack on the comet. The comet's light above its own sky goes onto the stars where the two plates' `CANVASX0`/`CANVASY0` cards (carried by `ImageMeta.Alignment` through every step, moved by a crop) say it sits on the comet stack's reference frame; the comet is scaled per channel by the stars' sky over its own sky, and only light above one sigma of its own sky noise goes on (full from three sigma); `gain` 1 (#2568). Gradient levels a colour plate's sky across channels, so the ratio is taken against the stars as they stand at Blend, not as the stack left them |
| `remove-giants` | stored | `image remove-giants` | none. Takes the giant stars out by measurement (`GiantStarRemoval`); the first step of `remove-stars` on its own. With a plate solution a giant must be a catalogued star |
| `fill-digs` | stored | `image fill-digs` | `input`: the master the stars were removed from. Its own image is the starless plate |
| `protect-cores` | stored | `image protect-cores` | `input`: the master the stars were removed from. Its own image is the starless plate |
| `scnr` | stored | `image scnr` | none. Its own image is a stars plate whose colour is balanced in its pixels (`WBAPPLD`); any other is refused |
| `resize` | stored | `image resize` | none. One setting says the new size (`scale`, `width`, `height` or `bin`) and the proportions stay. The plate solution is scaled with it (`WCS.ResizedBy`), and the pixel size and a declared scale; DATASEC/BIASSEC follow the grid, the alignment cards are kept (the drift divided by the factor) and the canvas origin is dropped (`Image.MetaForGrid`); a `bin` is `Image.Bin`, a float block mean; a raw mosaic is refused. An exact zero is a value, as on a stars plate, so a stacked master is cropped first |
| `rotate` | stored | `image rotate` | none. A `flip`, then a turn: an `angle` clockwise as the image is shown, or `northUp` off the plate solution. One `PixelGridMap` moves the pixels (`Image.RotatedAsync`), the plate solution with its distortion (`WCS.ReorientedBy`) and the metadata. A flip and a quarter turn are exact; another angle is resampled once with the stacker's kernel, and its corners are empty. North up takes the exact quarter turn where that puts every pixel within half a pixel of its place |
| `saturate` | stored | `image saturate` | none. Colours about each pixel's brightness by `amount`, the sky and the star cores left alone through the viewer's own mask (`Image.FinishMask`), or `everywhere` |
| `separate-lines` | stored | `image separate-lines` | none. What green and blue of a colour camera see of the red line comes out of them, and red's share of oxygen out of red, on the LINEAR picture (`LineLeak`, `Image.WithLinesApart`; `docs/plans/narrowband-colour.md`, ADR-16). It has one setting, `optional` (*Go on with them mixed*): a picture whose lines cannot be told apart is written as it is, and the step says why, where it would stop otherwise. The shares are the camera's curves', in the units of the balance measured from the stars, and never more than the picture shows. It says what it took and takes the frame counts on; it refuses, with the reason, where the balance, the filter or the camera does not say enough, and a picture that says it is done (`LINESEP`) |
| `normalize-lines` | stored | `image normalize-lines` | none. On a stretched picture, oxygen (and sulphur) made as bright as hydrogen by a curve for each line above its sky (`Image.WithLinesEquallyBright`; ADR-17). `strength` 1 is all the way, `hydrogen` says which colour holds the yardstick (red; green in a made-up SHO). At most four times at the sky; a line with less than a tenth of hydrogen's light is left alone. A look, before the palette |
| `palette` | stored | `image palette` | none. A palette for two lines on a stretched picture taken through a hydrogen and oxygen filter (`Image.WithPalette`; `docs/plans/narrowband-colour.md`, ADR-15, ADR-19): red is the hydrogen, and green and blue are mixed of the two. Its one setting says which (`LinePalette`), chosen in the panel from small pictures of the step's input (`PalettePreviews.OfStretched`). It comes after `stretch`, says so of a linear picture and of one whose filter passes more than lines, and takes the wish for a palette (`COLOURS`) off the header |
| `compress-highlights` | stored | `image compress-highlights` | none. Everything above the `knee` comes down softly by `amount` (the enhance's `CompressHighlightsStep`) |
| `reduce-background` | stored | `image reduce-background` | none. The sky keeps `keep` of its brightness; `sky` says how bright it is, else it is measured (the enhance's `BackgroundReduceStep`). These three are made for a stretched image and say so of a linear one (`ToneOperation`) |
| `darken-dust` | stored | `image darken-dust` | none. Dust lanes and dark clouds made darker (`Image.DarkenDust`; `docs/plans/ai-enhancement-next.md`, section 4): a place is dark that has light on all sides of it, up to `widest` pixels wide, so the sky beside a nebula stays as it is. `amount` 1 makes a lane about twice as deep. It works with the stars in the picture, best between `remove-stars` and `add-stars`. Made for a stretched image and says so of a linear one |
| `mix` | stored | `image mix` | `with`: the second image, of the same size, channels and scale. `form` is average, add, subtract, multiply, screen or unscreen, and `amount` how much of it; two images in ADU are put on 0 to 1 by one divisor and the result is written back in ADU |
| `stretch` | stored | `image stretch` | none. Brightens a linear image to look at (each channel's floor off, its median to `background` by the midtones transfer function), on its unit scale with the canvas ring kept; the header says how per channel (`STRETCH`, `STRBKG`, `STRMIN`n, `STRBAL`n), so `Image.MtfUnstretch` undoes it (`StretchOperation.ReadUndo`, #2285). Quick look's last step |
| `white-balance` | stored | `image white-balance` | none. Its own image is a colour master. The balance is the stated one, else its own WB cards' (one they say is in the pixels already is not put in again), else one measured from its stars' known colours (`MasterPreviewRenderer.SolveWhiteBalanceAsync`), after a plate solve of its own where the master has no solution (#2284). A colour camera nobody knows is measured through a typical colour sensor's curves. A fit to stars only, through whatever filter, never a guess from the sky (the enhance's rule). `white` says what it holds to be white, an average spiral galaxy or a star like the Sun (left out, by the filter), and a stated balance is brought to it. Where none can be had the step is refused in words, or with `optional` the colours go on as they are and the log says why, which is how the built-in colour workflow has it |
| `match-psf` | stored, one run for several | `image match-psf` | the other masters of the run |
| `deblur` | stored, one run for several | `image deblur` | the other masters of the run |
| `denoise` | stored, one run for several | `image denoise` | the other masters of the run |
| `denoise-colour` | stored; green and blue as extra results | `image denoise --colour` | `green`, `blue`. Its own image is red |
| `remove-stars` | stored, one run for several; the stars as a second result | `image remove-stars` | the other masters of the run |
| `combine` | stored | `image combine` | `green`, `blue`, and optionally `ha`. Its own image is red |
| `enhance` | stored | `image sharpen` | |
| `solve` | no pixels: the plate solution is stored | `solve` | |
| `planetary-stack` | stored; the sharpened master as an extra result | `planetary stack --auto` | none. Its own image is the capture, a SER file |
| `planetary-compose` | stored; the luminance as an extra result, where there is one | `planetary compose` | the other mono stacks, any number, as a set |
| `planetary-sharpen` | stored | `planetary sharpen --auto` | none. Its own image is a planetary master |
| `stack` | stored; each group's master a result named by the run | `stack` | none. Its own image is a folder of frames |
| `comet-stack` | stored; each group's comet master, star layer and composite results named by the run | `stack --comet-track` | optionally `track`: the comet's track, a file (left out, `rateX` and `rateY` place the comet); then optionally `follows`: an earlier stack's master, its manifest driving the run. Its own image is a folder of frames |

- **An optional image comes last** (`OperationInputRole.Optional`): an edit that names fewer images leaves the last ones
  out. `luminance` takes two, or five with its three measure copies; any other number is refused.
- **Several masters on one grid are read in one place** (`OperationInputs.TryReadMasters`): each as a master, its
  absent ring masked, and a refusal in words when they are not on one grid.
- **Two verbs changed so a step's line can name its file.** `image lrgb` takes `-o`, and `image align -o` takes a FITS
  file where one master is aligned (it still takes a folder for several).
- **The star catalogue of a protected core is `CoreCatalogue`** in Lib: which catalogue is asked, read once, and what is
  said about it. The verbs and the operations call it; what would answer is in the step's key.

## A run several images share

Deblur, denoise, star removal and the blur match put several masters through ONE run, on one scale, so a scale measured
between two of them still holds between their results (`IJointOperation`, `JointOperation<TSettings>`; the description
says `Joint`). Each master gets its own result.

- **Each image's edit names the others.** `inputs` is then the other images of the run, any number of them; none is a
  run of one. An image handed in twice is refused.
- **The run happens once.** The runner sorts the images by key before it hands them over, so every edit list of one run
  asks for the same run whatever order it names the others in. The first list that needs it runs it and every image's
  result goes into the store, each under its own key; the other lists find theirs there (`Kept`).
- **A run that is refused is refused once.** What a step, or the run several images share, came to is kept for the
  length of the call under its key: the other edit lists that ask for it are told the same and nothing runs again, so
  a remover that fails after minutes of work is not paid for once for each master. The next call tries again.
- **So a result must not depend on the order of the images.** That is the operation's promise. `image denoise
  --colour`, where the order of three planes is their colour, is for that reason not the denoise operation but one of
  its own, with fixed inputs (below).
- **A result can have a second result beside it** (`OperationDescription.ExtraResults`): star removal gives the starless
  plate and, as `stars`, the stars it took out. Each extra result is kept in the store under a key of its own, and a
  step is kept only when all of its results are there.
- **Its verb takes `-o` once for each master**, in the masters' order, and `image remove-stars` takes `--stars-output`
  the same way, so a step's command line names every file it writes. Two results named into one file are refused:
  the second would be written over the first.
- **`Joint` is said once in effect.** The description says it for a listing and a window, the type
  (`IJointOperation`) for the runner, and `OperationCatalog` refuses an operation whose two disagree, a shared run
  that names images by role, and extra results on an operation that cannot be told where they go.

## Fixed inputs, several results

`image denoise --colour` puts three mono planes through the denoiser as ONE colour image and hands back three
(`denoise-colour`; `IMultiResultOperation`, `MultiResultOperation<TSettings>`). Which plane is which colour is its
place among the inputs: the edit list's own image is red, and it takes green and blue.

- **Red's plane is the step's own result; green's and blue's are its extra results**, each kept in the store under
  `StepKey.OfResult(step, name)`. An image of the project starts from one with `from` and `result`.
- **The step is kept only when all three are in the store**, as a shared run's is.
- **A catalog refuses an operation that names extra results and is neither kind**: nothing could tell it where they
  go, so its step would never be whole and would run on every run.

```json
{ "name": "red-denoised", "from": "red-starless", "edits": [ { "operation": "denoise-colour", "inputs": [ "green-starless", "blue-starless" ] } ] },
{ "name": "green-denoised", "from": "red-denoised", "result": "green" },
{ "name": "blue-denoised", "from": "red-denoised", "result": "blue" }
```

## A capture as an image's original

A project's image can be a planetary capture (a SER file). Its key is the digest of the file's bytes like any
original's, and its first edit is `planetary-stack`, which reads the capture by its path; any other operation refuses
it as a file that is no FITS image by its name, before any reader is handed it ("<path> is no FITS image, and this
operation takes one", from `OperationInput`).

`planetary-stack` is AUTO (`PlanetaryAuto`): the capture identified, then stacked and sharpened at the measured
defaults. It runs the three routines `planetary stack --auto` and the viewer's Auto view run, in their order and with
nothing between: `PlanetaryIdentification.IdentifyAsync`, `PlanetaryAuto.RunAsync`, `PlanetaryAuto.Write`. The linear
master is the step's result, and the sharpened master its extra result (`sharpened`).

- **Its settings say the capture** (`planet`, `filterNm`, `apertureMm`, `design`) in place of what it is read to be,
  and choose three things of the finished masters (`PlanetaryAutoChoices`, the owner's call of 2026-11-23): `strength`,
  how far past the truth the derived sharpening goes; `luminanceOnly`, a colour master's luminance sharpened once;
  and `colourBalance` with `colourSaturation`, the balance to the planet's own colour or none. None of them changes
  how the capture is stacked, which stays the measured defaults.
- **A changed setting stacks the capture again**, since the step is one run. A strength is tried on
  `planetary-sharpen` (below), which only sharpens. The stack step has the choices all the same, because its
  sharpened master is the one sharpened before the colour balance, which is the pipeline's order.
- **A step never asks what telescope a camera was last said to be on** (`PlanetaryTelescopeMemory`). That is this
  computer's memory, and a step's result follows from its capture and its settings. The verb's
  `--no-telescope-memory` is the same, and a step's command line says it.
- **What a capture says of itself is more than its bytes**: its capture program's settings file beside it, and its
  file's and folders' names. The step's key holds the bytes and the settings, so a capture moved to a folder named for
  another telescope keeps its key. State in the settings what the result must not depend on.
- **The verb names AUTO's two files** with `--master` and `--sharpened`, so a step's line names what it writes.

```json
{ "name": "jupiter", "path": "captures/Jupiter_Red_2024-12-15T12_56_44.ser", "edits": [ { "operation": "planetary-stack", "settings": { "apertureMm": 254, "design": "newtonian" } } ] },
{ "name": "jupiter-sharpened", "from": "jupiter", "result": "sharpened" }
```

## A planetary master sharpened again

`planetary-sharpen` sharpens a master without stacking it again: one a compose joined, one a step cropped, or the
linear master of a stack. It runs two routines in their order and nothing between,
`PlanetaryIdentification.IdentifyMasterAsync` and `PlanetaryAuto.Sharpen`, which is `PlanetaryBestStack.Sharpen` with
the options AUTO stacks with, so a master is sharpened one way whether it has just been stacked or was read from a
file.

- **Its settings are the stack step's** (`PlanetaryIdentitySettings`: `planet`, `filterNm`, `apertureMm`, `design`):
  what is said of the master, in place of what its header says. Like the stack's, the step never asks what telescope
  a camera was last said to be on. It also takes `strength` and `luminanceOnly`, the two of AUTO's choices that are
  about sharpening, and it is where a strength is tried: a changed one sharpens again and stacks nothing. The colour
  balance is not among its settings, since a written master is not balanced again.
- **Where the gains cannot be derived the master is still sharpened**, by the planetary preset, as a stack's is: no
  planet with a rotation model, no instant, no telescope, or a limb that does not fit. The step's words say which,
  and it is no refusal.
- **A colour master is sharpened as it was written**, its colour balance already in it. A stack sharpens before it
  balances; a master read from a file has no unbalanced form to go back to.
- **The verb's `--sharpened <file>` is the step**: with `--auto` it calls the step's routine
  (`PlanetarySharpenOperation.SharpenToAsync`) and writes that one file. Without it `planetary sharpen --auto` is the
  verb's research path, which reads and scores as it goes. The two give the same file where the gains are derived, and
  `WorkbenchPlanetaryTests` holds them to it there. Where they are not, the research path may refuse (exit 1 with "name
  the planet", "no time in its header; give --utc" or "the planet's limb could not be fitted") and the step writes the
  preset-sharpened master.
- **A master with no file has no names to read**: the input a crop hands over is not a file, so no file or folder name
  is taken for the master's (the process's working directory never is), and the step follows from its header and its
  settings alone.

```json
{ "name": "jupiter", "from": "green", "edits": [ { "operation": "planetary-compose", "inputs": [ "red", "blue" ] } ] },
{ "name": "jupiter-sharpened", "from": "jupiter", "edits": [ { "operation": "planetary-sharpen", "settings": { "apertureMm": 254, "design": "newtonian" } } ] }
```

## Any number of images, as a set

`planetary compose` joins every mono stack of a night into one colour master, however many there are
(`planetary-compose`; the description says `AnyNumber`). The edit list's own image is one of the stacks and `inputs`
names the others.

- **The images are a set.** The runner sorts them by key, the edit list's own among them, before it hands them over.
  So the step's key and its result do not depend on which stack's list holds the edit, nor on the order it names the
  others in, and two lists that hold the same edit over the same stacks share one result. An image handed in twice is
  refused. What each image IS is then read off the image, never off its place: a stack's planet, instant and filter
  are in its header or its file's name.
- **A result a step may leave out** (`OperationResultRole.Optional`): the stacks through an IR-pass or an L filter are
  joined as the `luminance`, which is the step's extra result where there is one. The step is whole in the store
  without it: its main result's entry in the index names what it left out (`StepStoreEntry.LeftOut`), so a result it
  gave and the store lost later makes the step run again, where one it left out does not. An image that starts from a
  result the step left out is refused in words, by a status and a run alike, and so is an image one hop past it (its
  refusal carries the reason); an edit of either is `Blocked`.
- **Only a step with results of its own can leave one out** (`MultiResultOperation<TSettings>`, with fixed inputs or a
  set). A run several images share gives every result for every image, and one it does not write is a refusal of the
  step. A catalog refuses an operation that says `AnyNumber` and also names images by their place, or shares its run.
- **It runs the verb's routines** in their order: `PlanetaryComposition.Ingest` for each stack,
  `PlanetaryComposition.Run`, and `PlanetaryComposeOperation.WriteAsync`, which the verb's `compose`, `join` and `lrgb`
  write through too. A file is read as the verb reads it, so a TIFF another stacker wrote is a stack. The verb's
  preview picture is its own, and no step writes one.
- **Its settings are the verb's options**: `planet`, `lrgb`, `viewingWeights`, `bandWeights`, `relight`,
  `ringFeatherInner` with `ringFeatherOuter`, and `colourBalance`. The verb's `--utc` and `--filter` label every stack
  alike, which is for one stack; a step has neither.
- **A stack's file name can be one of its labels** (a WinJUPOS-style name, where its header says nothing), and a name
  is not in a key, as with a capture above: a stack renamed to another filter keeps its key. A stack a compose step
  wrote carries its labels in its header.
- **The verb names the luminance's file** with `--luminance-output`, so a step's line names what it writes.

```json
{ "name": "red", "path": "stacks/2024-12-15-1256_7-R-Jup.tif" },
{ "name": "green", "path": "stacks/2024-12-15-1258_2-G-Jup.tif" },
{ "name": "blue", "path": "stacks/2024-12-15-1259_7-B-Jup.tif" },
{ "name": "ir", "path": "stacks/2024-12-15-1305_7-IR-Jup.tif" },
{ "name": "jupiter", "from": "green", "edits": [ { "operation": "planetary-compose", "inputs": [ "red", "blue", "ir" ] } ] },
{ "name": "jupiter-luminance", "from": "jupiter", "result": "luminance" }
```

## A set of frames as an image's original

A project's image can be a folder: a night's lights with its calibration frames (#2467). Its first edit is the step
that stacks it, which reads the folder by its path; any other operation refuses it as no image, in words.

- **Its key is every frame's place and digest**: each frame's path inside the folder and the digest of its bytes, in
  the order of the places (`FrameDigestIndex.KeyOf`). A frame is a FITS file as the stacker's scan lists them, or the
  sidecar that tells the scan a folder's filter (`.tianwen-meta.json`); any other file is no part of the set. A frame
  renamed is another set, since the scan reads a rejection and a suspicion of cloud off a frame's name.
- **A frame is not read twice to say the same thing** (the owner's call of 2026-11-23). The digests are remembered
  beside the store, in `store/frames.json`, under each file's path, size and last write time, and a frame whose size
  and time have not moved is not read again. The key is still made of content: the same bytes under a new time cost
  one read and change no key.
- **A stamp is not a checksum**, as `FitsHeaderIndex` says of itself, which made the same trade for the same disk.
  Bytes changed in place under an unchanged size and time are served stale. `--verify-frames` on `status` and `run`
  reads every frame and corrects the index (`WorkbenchRunOptions.VerifyFrames`). This is the one place the rule
  "nothing is decided by a date" is narrowed, and only for a set of frames.
- **A status keeps what it read.** It writes no result, and it does write the index: reading a night again to run
  what a status has just described is the cost the index is there to save.
- **The project's folder stays outside the frames.** A folder that holds the project's store is refused, since a
  result would be one of the set it was made from. Nothing is exported among an original's frames either. The capture's own
  `workdir` is the exception for both: neither the scan nor the key reads it.
- **A folder with no frame is no set**: it is refused in words ("holds no frame": an unmounted mount point, a tree of
  junctions, a mistyped folder) and its walk forgets nothing, so the disk coming back is not read again. The index
  drops a frame that is gone from a folder that was walked, and everything under a folder no image names any more.
- **A folder is read once per run**, however many images name it, and a `--verify-frames` reading serves a plain ask of
  the same folder. The walk ends between two frames on cancellation.
- **`--image` does not limit which sets are read**: every image is planned and reported, so every set of frames is
  digested (or taken from the index) whatever image is named. Only what counts as needed narrows.
- **Only an operation with `OperationDescription.TakesFrameSet` takes a folder**; any other is refused one in words by
  a status as by a run. The stack step's leg sets it.
- A status and a run say how many frames were read for their digest and how many the index knew.

The step that stacks a set is `stack` (below, "The stack of a set of frames"); `WorkbenchFrameSetTests` holds the
set and its key with a stand-in.

## Results named by the run

A stack gives a master for each group its scan finds, so what it gives is not known until it has run. An operation
says so with `NamedByRun` (`IRunNamedOperation`, `RunNamedOperation<TSettings>`), and answers a run with its results:
each one's name, its file, and the files that belong beside it.

- **Each result is in the store under `StepKey.OfResult(step, name)`**, as an extra result of any step is, and an
  image of the project starts from one with `from` and `result`.
- **The step keeps the list of the names** under its own key (`<digest>.results.json`, `StepResultsList`). So a status
  knows what a stack gave without stacking, a name the run did not give is refused in words with the names it gave,
  and the step is kept only when its list is there with every result the list names.
- **What belongs beside a result is beside it in the store.** A master's map sidecars and its manifest are found by
  the master's name with another ending, so they are stored under the result's name there with their own endings
  (`<digest>.coverage.fits`), and the store's index names them (`StepStoreEntry.Companions`). A result is there only
  when they all are, each as long as the index says. A crop that starts from a stored master carries them as it does for a master in a folder.
- **The step itself has no image.** An edit after it in the same list, an image that starts from it and names no
  result, an edit that takes it as its other image, and an export of it are each refused in words.
- **Its verb writes into a folder**, so the place its command line names is a folder too, `<operation>-<KEY>` in the
  project's, with its results in it under the names the verb gives them. Its run writes into a folder of its own inside the store, and the store takes
  from it what the run named.
- A file that is no FITS by its name is refused by `OperationInput` in words and never handed to the FITS reader: a
  capture given to an operation that takes an image, or a step's list of results.

```json
{ "name": "night", "path": "D:/Astro/2026-11-20", "edits": [ { "operation": "stack" } ] },
{ "name": "m31-luminance", "from": "night", "result": "M31_L_300s", "edits": [ { "operation": "crop", "settings": { "auto": true } } ] }
```

- **A status names them.** A step of this kind that is kept or ran reports the names of its results in
  `StepReport.Results` (read from the step's list in the store, never by running); every other step reports none.
  `workbench status` prints them on a `masters:` line under the step, and the app lists them, so a person picks a master by name.

`WorkbenchNamedResultsTests` holds the kind with a stand-in; the `stack` operation of this example is the next
section.

### A project from a capture, and one master processed

Two routines in `WorkbenchProjects` (Lib) start and extend a project, and the verbs and the processing app's buttons
call them and print or show what they answer, so the window and the terminal write the same `project.json`.

- **`tianwen workbench new <folder> [--project <elsewhere>]`** (`WorkbenchProjects.NewAsync`) writes a `project.json`
  with one image: named after the capture folder, whose original is that folder, with a calibrate, a grade and a stack at their
  defaults (the calibration frames are found by the scan). By default the project is the capture's own workdir,
  `<folder>/workdir`, which the stack's scan leaves out (`StackingPipeline.WorkdirName`, counted in the scan's notes);
  `--project` puts it in a folder of its own instead. It runs nothing; `workbench run` stacks it. It creates the
  project folder when it is missing. It refuses, in words and with exit code 1: a folder that already holds a
  `project.json`, a capture folder that is not there, a capture folder that is the project's folder, one inside the
  project's step store, and a project folder inside the capture folder other than its own workdir (the one place
  inside it a project may be). Such a project records no workflow, so every step of it is the person's: a later
  `workbench apply` asks for `--replace` (`WorkbenchWorkflows.HandChanges` counts each step). Only a project in the
  workdir holds reassignments of frames (`workbench reassign`); one made with `--project` is refused there.
  **A project in its capture's workdir names the capture `..`**, and a comet's track in it by its name (`WorkbenchProjects.PathFor`),
  so the folder can be moved, renamed or copied with its project. One written before 2026-12-22 named both by their full paths;
  it is read as it stands now (`WorkbenchProjects.AsItStands`) and written so by its next change. A workdir made by hand for frames
  kept elsewhere keeps the path it was given (the folder it lies in holds no frame).
- **`tianwen workbench process <project> <image> <group> [--name]`** (`WorkbenchProjects.AddMasterChainAsync`) adds
  the images of the enhance laid out as its chain of single steps (`EnhanceChain`, the same layout as `workbench
  chain`), the first of them starting from `<image>` with `result` `<group>`: the master of that group that the stack
  made. The master is found through the store (`StepKey.OfResult`). The chain is called `<image>-<group>` made safe
  and unique (`-2`, `-3` when it or its `-starless` or `-stars` image is taken); `--name` names it, and a taken name is
  refused. It writes the project and runs nothing. It refuses: an image that is not there or has no enabled stack
  step, a stack that has not been run, and a group the stack did not give (the groups it gave are named).
- `workbench chain` is the same layout for an image whose one edit is an enhance (`WorkbenchProjects.AddChainAsync`).

## The lights graded before the stack (#2649)

`grade` (`GradeOperation`) is `tianwen stack --grade-only` as a step: the stack's own measure pass over a folder of frames
(scan, group, build the calibration masters, calibrate each light, find its stars, read its sky) and the stack's own
judges over what it measured (the quality gate, `FrameQualityFilter.Filter`, and the cloud judge, `CloudRejection.Rejected`,
with the hand rejects and keeps), and then each group ends: nothing is registered or integrated
(`StackingOptions.MeasureOnly`, `StackingPipeline.JudgeMeasuredAsync`).

- **It writes no pixels.** Its finding (`GradeFinding`) is one JSON file in the store: each group's lights, each with its place in
  the folder, its `FrameMetrics`, its whole `LightGrade`, the gate's reason and the cloud judge's words, and the gate's lines. The
  verb writes the same bytes (`WorkbenchGradeTests`).
- **What it hands on is the folder with the finding** (`OperationInput.GradesPath`, carried to the step worker in
  `StepRequest.InputGrades`). The stack and the comet stack after it take the finding as `StackingOptions.Graded`
  (`GradeFinding.ToVerdicts`: every light's gate reasons and why it was left out, by place, and each group's lines). For a group
  whose every matched light the grade judged, in a group of the same name, the lights it left out go with the fate it gave (quality or cloud), its lines and
  each light's reasons are recorded in the stack's manifest as the stack's own (so Inspect after the stack draws the quality cut
  and its marks), and the stack draws no gate and judges no cloud of its own, so the lights stacked are the ones the grade kept on
  the same numbers. A light kept by hand is stacked all the same. **A group with a light the grade never saw** (the Stack step's
  settings take lights the Grade step's do not: maybe-cloud lights, integrations, another group filter), **or with a light the
  grade judged among another group** (the Stack step groups otherwise: a temperature tolerance, a pier side split, whose verdicts
  are against another group's baselines), **is judged by the stack itself**, with a warning naming how many: never stacked
  unjudged. It judges with the grade's own cut and cloud choice (`GradeFinding.QualityRejectSigma`, `RejectCloud`, carried in
  `GradeVerdicts`), never the Stack step's: the Grade step is where they are set, and the Stack step's panel does not offer its
  own where a Grade step comes before it (`AGroupGradedAsAnotherIsJudgedByTheStackWithTheGradesOwnCut`).
- **Its settings are the stack's that say which lights there are and how they are measured and judged**, each with the stack's
  default and name: the group filters, temperature tolerance, pier side, mosaic, maybe-cloud and integrations, the quality sigma, reject
  cloud, gain match, the centroid debayer, SNR and minimum stars, and the reassignments (`GradeSettings`, `AsStack`). The hand
  rejects and keeps stay the stack's and are no part of the grade's key: a reject never grades again.
- **It reports progress** (`IFindingOperation.FindAsync` with `IProgress<double>`, the stack's `FractionReports` in its grading
  mode: the masters to 0.2, then the measure pass to 1; `TheGradesFractionRisesThroughTheMeasurePass`). With more than one group
  each fills its share of the bar, weighed by its lights (`StackingProgress.RunShareFrom`, told on a group's first tick), so the
  bar goes on moving through every group after the first, in the grading and the stack alike
  (`TheGradesBarGoesOnMovingThroughTheSecondGroup`). The verb's
  `--grade-only` needs `--output` naming the finding's file: its default output is the masters' folder inside the frames folder,
  which is read, never written; a folder named as `--output`, or a parent folder that cannot be made, is refused in words
  (`GradeOnlyNeedsAFileItCanWriteAndSaysWhyNot`).
- **Its masters are the project's** (`OperationInput.MastersFolder`, below): built once, by the Calibrate step before it, and taken.
- Every built-in template and a new project put it before the stack; reassignments are written into it as into the stack.

## The calibration masters made once (#2567)

`calibrate` (`CalibrateOperation`) is `tianwen stack --masters-only` as a step: the stack's own scan and master builders over a folder of
frames (`StackingOptions.MastersOnly`: the run ends once the bias, dark, dark-flat and flat masters are built), and nothing else.

- **A project keeps one masters folder**, `store/masters` (`StepStore.MastersFolderName`). The runner hands every step that takes the
  capture folder its place (`OperationInput.MastersFolder`, carried to a step worker in `StepRequest.InputMasters`), and the Calibrate,
  Grade, Stack and comet-stack steps build into it and read from it (`StackingOptions.MastersFolder`). A master is taken only where it
  states the very frames of its set, what was in them, and for a flat the bias or dark-flat frames taken out of it
  (`MasterFrameBuilder.IsBuiltFrom`; `stacking-render-pipeline.md`, "A master says what it was built from"), so a folder the steps share never
  hands one a master of other frames, and a master lost from it is built again by the next step that needs it. It is not an index entry.
- **Its finding** (`CalibrationFinding`) lists the masters, each with its kind, its file's name in the masters folder and its frame count
  (`StackingPipeline.Masters`). What it hands on is the folder unchanged: the steps after it find the masters there.
- **The verb's** `--masters-only` needs `--output` naming the finding's file, refused as `--grade-only` is, and writes the masters to a
  `masters` folder beside it (`CalibrateOperation.MastersBeside`); the step's finding is the file the verb writes
  (`TheStepsFindingIsTheFileTheVerbWritesWithTheMastersBesideIt`).
- **The masters are built once**: after a Calibrate, the Grade and the Stack each take them, and the log says "cached" for each
  (`TheMastersAreMadeOnceAndTheGradeAndTheStackAfterItTakeThem`).
- Every built-in template and a new project put it first: Calibrate, Grade, Stack. Its one setting is the kinds set by hand, written into
  it as into the stack.

## The stack of a set of frames

`stack` (`StackOperation`) is `tianwen stack` as a step: a folder of a night's lights with its calibration frames is
scanned, grouped, calibrated, registered and integrated, and each group's master is a result of the step under the
group's name (the verb writes it as `master_<group>.fits`), with its map sidecars and its manifest beside it in the
store.

- **Its settings are the 25 options that choose what is stacked and how** (the owner's call of 2026-11-23): which
  frames and groups (`groupFilter`, `groupExclude`, `groupTemperatureTolerance`, `splitByPierSide`, `mosaic`,
  `includeMaybeCloud`, `includeIntegrations`, `qualityRejectSigma`, `rejectCloud`, `requireGainMatch`), how they are
  registered (`centroidDebayer`, which changes nothing since stars are found on the mosaic and stays only because it is in every stored step's key,
  `snrMin`, `minStars`, `quadStars`, `referenceFrame`, `warpInterpolation`, `colourAlign`) and how they are integrated (`strategy`, `stackDebayer`, `rejectLowSigma`, `rejectHighSigma`,
  `hotPixelSigma`, `drizzlePixfrac`, `drizzleMinFrames`, `bayerDrizzle`). Each default is its option's, read off
  `StackingOptions` where the option reads it.
- **The verb builds its options from the same settings** (`StackOperation.OptionsOf`), then adds what only it does: a
  rendition, an enhance, a comet run. An option and its setting cannot come to mean two things:
  `WorkbenchStackTests` replays a step's line, with every setting away from its default, through the verb's real
  option definitions and compares the pipeline's options whole.
- **No plate solve and no picture.** A solve is a step of its own (`solve`), and nothing is rendered: the step's line
  says `--no-plate-solve --output-format none`. Only a mosaic (`mosaic`, `--mosaic`) is solved within the stack, for the plate solution of one of its lights says where
  all of them lie, and its master keeps the canvas's. What a mosaic cannot be stacked with (a split at the meridian, a reference frame, a strategy that works tile by tile) is
  `StackOperation.Refusal`'s, before a light is read ([wcs-reprojection.md](../plans/wcs-reprojection.md), "A mosaic is one stack").
- **A step never asks what this computer remembers.** `tianwen stack` judges cloud against the clear nights the
  viewer recorded on this computer (`LightGradeReferenceStore`); a step judges on the group's own baselines
  (`StackingOptions.ClearNightReferences` off), and its line says `--no-clear-night-references`, the verb's option
  for the same. It is the rule the planetary stack follows with `--no-telescope-memory`. Nor does it choose an
  unstated strategy by this computer's free memory and disk: `StackingOptions.NominalProbe` chooses against a fixed
  nominal host (32 GB, 1 TB SSD) and refuses in words where this computer cannot fit the one chosen, and the line says
  `--nominal-host`, the verb's option for the same.
- **A setting that changes no pixel is refused**, where the verb warns and goes on: a drizzle's two settings where no
  drizzle can run, and `bayerDrizzle` off beside a stated drizzle. A filter that filters nothing is left out, never
  written empty, so each thing is said one way and has one key.
- **A group the stack skipped is no result.** The step says each one with the stack's reason, and an image that
  starts from it is told what the step did give. A set no group of which gave a master is the step's refusal.
- **`referenceFrame` is looked for in a frame's whole path**, as the verb looks, and the set's key holds each frame's
  place inside the folder only: name the frame by its file name.
- The auto-crop the verb writes beside each master is in the folder the run writes into, which the store does not keep: a
  crop is a derived step (`crop` with `auto`). The calibration masters are the project's (`store/masters`, above).

`WorkbenchStackTests` holds the step's master and its maps to the verb's, to the byte.

## A comet's night stacked on the comet

`comet-stack` (`CometStackOperation`, #2489) is `tianwen stack --comet-track` as a step: the frames registered on the
comet, so it integrates sharp and the stars trail, and in the same run the same frames registered on the stars with the
comet taken out (the star layer) and the two put together (the composite). Its image is a folder of frames, as
`stack`'s is; each group gives the comet master under the group's name, the star layer under the name with `_stars`
and the composite with `_composite`, each with its sidecars (the verb's `master_<group>.fits`,
`master_<group>_stars.fits`, `master_<group>_composite.fits`).

- **The comet's track is a file, never a question asked while the step runs** (the owner's call of 2026-11-25). A step's
  key is fixed before it runs and its result is reused under it; JPL Horizons' answer is not fixed (an orbit is
  revised, a run with no network gets none). So the track is an original of the project, read by its bytes like any
  other, and the step takes it as its `track` input: one key always means one ephemeris. `tianwen comet track <frames>
  -o <file>` asks Horizons once, from the frames' own site over the whole night (`CometTrackFetch`), and writes it
  (`CometTrack`). Nothing in the file says when it was fetched, so asking again for an answer that has not changed
  keeps every key.
- **A track is refused for frames it was not asked for** (`CometTrack.RefusalFor`): from another site (diurnal parallax
  moved 10P by 2.7 px across a night) or not covering every frame. The group is skipped with the reason, as any
  group the stack cannot make, and the step says it.
- **Each group is fitted on its own window.** The rate and the comet's place come from the samples that bracket the
  group's frames, one past each end (`CometTrack.Bracketing`), as a live request pads by one step: a file asked for
  the night serves a folder of several groups without fitting each over the whole night.
- **The file is one set of bytes on every computer**: nothing says when it was fetched, and its lines end in LF.
- **The reference frame is plate-solved, and nothing else is.** The track is projected onto the reference frame's
  pixels through its plate solution, so the step needs the star catalogue (it is not served without one); no master
  is solved (`StackingOptions.SolveMaster` off), as no step's master is. The verb had one switch for both, the
  catalogue's presence, so `--no-plate-solve --comet` derived no rate and skipped every group; it now hands the
  catalogue to a comet run and leaves only the masters unsolved.
- **Or a rate** (`rateX`, `rateY`, the verb's `--comet-rate`), with no track. A rate carries no position, so a step
  with one makes no star layer and no composite, and refuses the star layer's settings as changing nothing.
- **Its settings are `stack`'s and the comet run's** (`CometStackSettings` derives from `StackSettings`):
  `starLayer`, `composite`, `maskArcsec`, `rateX`, `rateY`, `removeStars`, `starRemovalMode`, `inheritWhiteBalance`.
  The verb builds its options from the same settings (`CometStackOperation.OptionsOf`), and the step's line is
  `stack`'s line with the comet's options after it (`StackOperation.LineOf`).
- **The comet layer, each frame's stars removed** (`removeStars`, the verb's `--remove-stars`): the stars are taken
  out of every frame after registration and before integration, so the comet master has no star trails. It needs a
  star remover that serves (the step is not served without one), and `starRemovalMode` says how a Bayer frame is
  handed to it, which changes nothing without `removeStars` and is refused there.
- **A run that follows another** (the owner's call of 2026-11-25): the step's second extra image, after the track, is
  an earlier stack's master. Its manifest, which the store keeps beside each master under the result's name, drives
  the run (`--manifest`: the frames, the reference and each frame's star transform), so a starless comet layer shares
  the comet stack's canvas; with `inheritWhiteBalance` its white balance is taken too (`--inherit-wb`), which a
  starless plate cannot solve for itself. One image for both, so a master that is to give the balance must state
  one (WBRED, WBGREEN, WBBLUE): an original the `stack` verb wrote with a picture or with an inherited balance
  (`--inherit-wb`) does, and so does the master of a run that itself inherited one. A master a workbench step wrote
  states no balance of its own, since no stack step renders or solves its master, so a step-made master that inherited
  none is refused in words; it still gives the manifest. The image of an enhance, or of a white balance step, has no
  manifest beside it (the stack writes one for its master's own path), so neither can be followed at all. The inputs are by place, so a run that follows
  names its track first and a bare rate cannot follow; a master named where the track goes, one with no manifest
  beside it, and a balance asked of no master or of one that states none are each refused in words before a frame is
  read. A master given as an original (a file the verb wrote) is keyed by its bytes, and its manifest is taken as it
  stands beside it.
- **What serves it is in its key**: where a star remover serves, the star layer SUBTRACTS the body it took out of the
  comet master and the composite adds it back; where none does, the star layer EXCLUDES a disc around the body and
  there is no composite. Different pixels, so the key says which, and the remover's model. It is asked for a mono
  master and a colour one, as the pipeline asks it of each master, since the frames are not read to plan a step. With
  `removeStars` the key names the remover that takes each frame's stars too.

`WorkbenchCometStackTests` builds a comet's night (the fake camera's field, which plate-solves, with a comet moving
across it, and its track made through the first frame's solution), and holds the step's comet master and star layer
to the verb's, to the byte; the master's header says it was registered on the comet at the track's rate (Heavy, by
its 57 to 69 s on CI). On the same night the comet layer that follows the verb's comet master, each frame's stars
removed by a stand-in remover, is the verb's file to the byte too. On a small night and from a status, it holds that
the key moves with the track's bytes and with what serves the star layer, and that a track from another site reaches
the person as the step's refusal; a following run's line resolves through the verb to the step's options, the
inherited balance included, and each of its refusals is held. `CometTrackTests` holds the file, its refusals, the
bracketing samples, the request, the fetch and the verb.

## An image that starts from another

A project's image is a file, or it starts from another image of the project (`from`): that image as its own edits
leave it. With `result` it starts from an extra result of that image instead, the one the last of its edits gives
under that name. Where that last edit cannot be made (it is refused or blocked, or no operation has its name), the
image has no such result and says so: an earlier edit's is never taken for it.

```json
{ "name": "red", "path": "masters/master_red.fits", "edits": [ { "operation": "crop", "settings": { "auto": true } } ] },
{ "name": "green", "path": "masters/master_green.fits", "edits": [ { "operation": "crop", "settings": { "auto": true } } ] },
{ "name": "red-starless", "from": "red", "edits": [ { "operation": "remove-stars", "inputs": [ "green" ] } ] },
{ "name": "green-starless", "from": "green", "edits": [ { "operation": "remove-stars", "inputs": [ "red" ] } ] },
{ "name": "red-stars", "from": "red-starless", "result": "stars" }
```

This is what lets a run of several images be written down without a circle. `red-starless` and `green-starless` each
name the other's image BEFORE the run (`red`, `green`), and go on from their own. Had `red`'s own list held the star
removal and named `green`, and `green`'s named `red`, each would take the other as its edits leave it, which is after
the run: a circle, and it is refused.

## The enhance as one step

`EnhanceOperation` (`enhance`, #2466) runs the canonical program as ONE stored step. Its settings say which steps of
`LinearEnhanceProgram` are kept and at what strength, and that record turns them into the `SharpenStep` records, which
stay the pipeline's in-memory program ([stacking-workbench.md](../plans/stacking-workbench.md), "An operation"). No
setting can switch on a step no enhancer serves. A value `image sharpen` reads as "not stated" (a pass count below 1, a
strength below 0) is refused as a setting, so no step keeps what its own command line would drop.

## A step's key

`StepKey.OfStep` digests this text with XxHash128 (`ContentDigest`, as the stack manifest does):

```
tianwen-step/1
operation=<id>@<version>
served=<what serves it, or empty>
settings=<canonical settings JSON>
input=<key of the edit list's image as the edits before leave it>
input=<key of each extra input, in order>
```

For a run several images share, the `input=` lines are the images' keys in sorted order, and that digest is the run's
key. One image's result of it is `StepKey.OfMember(run, image)`, and an extra result of a step is
`StepKey.OfResult(step, name)`. The finding of a step that writes no pixels is kept under `StepKey.OfFinding(step)`.
For a step over a set of images the `input=` lines are sorted too, and that digest is the step's own key.

An original file's key is the digest of its bytes (`StepKey.OfFile`), computed on every status and run. Keys are made
from keys, so a stored result is never hashed. Nothing is decided by a file's date: the same bytes under a new date
run nothing, and other bytes under the old date run everything after them (`WorkbenchRunnerTests`). A set of frames is
keyed from its frames' digests, and those are not read again while a frame's size and time stand (above).

The map sidecars beside a master are not part of its key. The stacker writes them with the master, so one does not
change without the other.

## The step store

`<project>/store/`, one `<digest>.fits` a stored step, and `index.json` naming every result with its key, its
operation and its size. The finding of a step that writes no pixels is a file there too, named by the finding's key.
`frames.json` beside them holds the digests of the project's sets of frames (`FrameDigestIndex`); it is no result
and names none. A result can have files that belong beside it, named as it is with their own endings, and a step
whose results are named by its run keeps their list as `<digest>.results.json` (above).

- **A result appears whole or not at all.** A step writes into `store/.staging/<guid>/` and the file is renamed into
  place when the step has succeeded; the index gains its entry after that, under the folder's lock
  (`SharedFile.UpdateJsonAsync`), so two programs on one store are safe.
- **A result is served only while it is whole.** The index keeps the length of the file and of every map beside it, and
  `StepStore.Find` holds them to it: a project copied or synced and cut off part way leaves a short file, which is no result, so
  its step runs again. An entry from before the maps' lengths were kept is held to its maps being there.
- **What a run that was ended left is taken away.** A run holds `<guid>.lock` open beside its staging folder for as long as it
  lives, and the first step of a later run removes every folder whose lock nobody holds, and one from before the locks that was not
  written to for days. A drizzle's folder is gigabytes, and nothing removed it before 2026-12-22.
- **An export takes the maps along** (`StepStore.TryCopy`), and a map an earlier file left at that place is taken away, so what
  finds a map beside a master finds the export's own beside the export.
- **The store holds what its index names.** A file in the folder that the index does not name is never read as a
  result and never removed. A run that ended between the rename and the index leaves such a file, and the next run
  writes over it.
- **It is a cache.** Losing a file costs a run. An index that cannot be read names nothing, so every step runs again.
- Limits, the disk reserve and eviction are W11 (#2238) and work from the index.

## The project file

`project.json`, written by hand today and by the application later. Paths are absolute or relative to the project's
folder. A member the type does not have is refused.

```json
{
  "schemaVersion": 1,
  "images": [
    {
      "name": "green",
      "path": "masters/master_green.fits",
      "edits": [
        { "operation": "crop", "settings": { "auto": true } },
        { "operation": "gradient", "settings": { "backend": "classical", "degree": 2 } }
      ]
    },
    {
      "name": "red",
      "path": "masters/master_red.fits",
      "edits": [
        { "operation": "crop", "settings": { "auto": true } },
        { "operation": "gradient", "settings": { "backend": "classical" }, "enabled": false },
        { "operation": "linear-fit", "inputs": [ "green" ] }
      ]
    }
  ]
}
```

- **`inputs`** names other images of the project, one for each of the operation's extra inputs: each is that image as
  its own edits leave it. Images that take one another in a circle are refused.
- **`enabled: false`** passes an edit over: the edit after it takes what the edit before it made. Switched on again,
  its earlier result is in the store and nothing runs.
- **`digest`, `key` and `output`** are written by a run, so a status can say what changed since. They are never read
  to decide whether to run.

## The runner

`WorkbenchRunner.StatusAsync` and `RunAsync`, the same plan with and without the work:

1. Every image's steps and keys are worked out, each image once. An edit that cannot be planned (an unknown
   operation, settings it refuses, a missing input) is `Refused`, and what is after it is `Blocked`.
2. What is asked for (every image, or `--image`) is marked needed from the end backwards. **A step whose result is in
   the store needs nothing before it**, so an earlier result that is gone is not made again for its sake
   (`NotNeeded`).
3. A run makes each image as far as it could be planned: a stored step that is needed and not in the store runs
   (`Ran`), one that is there is `Kept`, a derived step is `Derived`. A step that writes no pixels is `Ran` or `Kept`
   by its finding.
4. A run records each step's key and result in the project file, and writes it only when something changed.

**What a step hands on decides what may follow it.** A calibrate and a grade of a folder hand on the folder, so a step after
them that takes an image is refused when it is planned ("... is a folder of frames, and 'crop' takes an image"), by a status as by a run.

**A step's log is kept under its key** (`StepStore.LogPathOf`), and that of a run several images share under every image's own, so
each of their steps has it to show.

**Run to a step.** `WorkbenchRunOptions.Through` (the step's place in the named image's edit list, from 0) makes one
image only up to that step. It needs `Image` and cannot be combined with an export; a step out of range or switched
off is refused in words (`WorkbenchReport.Refusal`, exit 1). Marking starts from that step's node instead of the
image's furthest, for a status as for a run, so steps 1 to the target are `WillRun` or `Kept` and the steps after it are
never asked for: `Kept` where their result is in the store, else `NotNeeded`, never `WillRun`. A step refused before
the target stops it as usual: the target is `Blocked` with the reason, and what is before the refusal is made.
`tianwen workbench status|run --to <n>` is the same, n being the step's number as status prints it (from 1).

**Progress.** `WorkbenchRunOptions.Progress` (an `IProgress<WorkbenchProgress>`, reported synchronously on the
thread that does the work; a status reports nothing) is told, for each step a run makes or takes from the store:
`Started` when its work begins, `Fraction` in [0, 1] while it runs where its operation reports one (the
`IProgress<double>?` overload of `IOperation.RunAsync` and `IRunNamedOperation.RunIntoAsync`), and `Ended` with the
step's state (`Ran`, `Kept`, `Refused`, `Blocked`) and message. A step taken from the store is only told ended, as
`Kept`; a step several edit lists reach is told once. The words for a state are `StepStates.Words` (also
`StepReport.Words`), which the command line and the app read.

`tianwen workbench status <project>` prints the plan with every step's command line and writes no result (it keeps
the digests of a set of frames it read). `tianwen workbench run <project> [--image <name>] [--export <file>]` runs it.
Both take `--verify-frames`. `tianwen workbench operations` lists the
operations with their settings at their defaults. Exit 1 is a project that cannot be read, exit 2 a step or an export
that gave no result.

**What an automatic setting resolved to is said, never left to be guessed.** A status and a run print `served by:`
under each step that something outside the operation serves (`StepReport.ServedBy`, the text the key holds): the
enhancer of each role, the gradient corrector, the catalogue. It is said for a kept step as for one that runs. Where
a choice is made on the image and not on the settings, the step's own lines say it as it runs, and its verb says the
same words: the enhance says which enhancer serves each step of its program and the SCNR it ends on
(`EnhanceOperation.ProgramAsync`), and a stack says the strategy that made each master and where it came from, as
"integrated as BayerDrizzle (chosen for the nominal computer)", "(chosen for this computer)" or "(stated)"
(`StackOperation.GroupLine`, `GroupResult.Strategy`).

**Whose models served is one word, and the file says it too.** Where the enhancers say whose they are
(`IEnhancerAvailability.OriginUnder`, which a deferred RC-Astro role answers), a step's line carries `[rc]` (every
such role is RC-Astro's), `[tw]` (every one is TianWen's own) or `[mix]` after its name (`IOperation.ServedTag`,
`EnhancerOrigin.TagOf`); the gradient corrector and anything that does not say count for neither. It is no part of
the key. An enhance result's header carries the same, so the file says it wherever it is copied
(`EnhanceOperation.HeaderOf`, which `image sharpen` writes too): one card for each role a step asked (`ENHDEBLR`,
`ENHGRAD`, `ENHSTARS`, `ENHSTELL`, `ENHDECON`, `ENHDENOI`) with the enhancer's name, cut at the 68 characters a FITS
string card holds; `ENHBY` with the one word; and `ENHTOOL` with the tool that ran RC-Astro's models and its
version ("rc-astro 2.6.11").

## Where a step runs

`StepExecutionSetting` on `WorkbenchRunOptions.Execution` says it, once for the run: `InProcess` (the default, and the only mode
tests and the web host use) or `InWorker`. There is no second implementation: the worker is the hidden verb `tianwen workbench step
<request-file> --memory-budget <bytes>`, which calls `StepExecution.RunAsync`, the routine the runner calls itself, and the runner
stages and commits around it exactly as it does in process. **The store is unchanged**: the same keys, the same files, the same
bytes (`WorkbenchWorkerModeTests`).

- **The worker is contained** (`ContainedProcess`, Node.Lib): background priority, efficiency cores where the OS has them, a CPU
  share that leaves the UI its cores, a memory ceiling above the told budget, and it dies with its parent. What each OS can hold
  differs (Windows holds all four through a job object; Linux and macOS hold priority and the child's lifetime, and a ceiling and
  a share only where cgroups or the OS give one); a limit the OS cannot hold is said in the step's log ("what did not hold"), never
  assumed.
- **The channel is NDJSON on stdout**: the step's structured progress (fraction, detail) and its log lines, one object a line, and
  the process ends with an exit code and a refusal line the runner reads. The runner maps them to the same `WorkbenchProgress` the
  in-process run reports.
- **Stop kills the child.** Cancelling the run's token ends the contained process and nothing it wrote is committed (a result
  appears whole or not at all).
- **A crash or an out-of-memory is the step's refusal**, carrying the worker's last lines, so a run ends `Refused` in words instead
  of taking the app down.
- **The budget is a plan; the ceiling is the backstop.** The worker is told a number of bytes (`MemoryBudget`, "Memory budget",
  `docs/plans/stacking-workbench.md`) and plans its strips and cache to it; the container's ceiling sits above it and only fires
  when the plan was wrong. The budget never changes a pixel and is not in a key.
- **The app chooses once, at start** (`WorkbenchExecutionChoice.Choose`): the worker where `tianwen` (`tianwen.exe`) is beside the
  app's own executable (never found by walking to the solution, never from PATH) and the host can start processes, else
  `InProcess` with the reason logged. The budget is `DefaultBudgetFraction` (one half) of the RAM measured once at start, with
  a floor of 256 MiB.
- **The GPU is not capped.** A worker step opens no Vulkan device (the verb reaches Lib only; the Vulkan renderer is the app's), and
  where an enhancer uses a GPU provider through ONNX Runtime nothing here lowers its priority. Asking for a low global Vulkan queue
  priority would be a change in `SdlVulkan.Renderer` (a sibling), not made here.
- **Not measured yet:** frame times and input latency of the app in-process against in a worker, and the stack's own time, on a
  real folder of 100 or more lights, are the controller's to measure off SE1. No figure is claimed here.

## Adding an operation

1. Its settings: a `sealed record` of settable properties with defaults in `OperationSettings.cs`, and a
   `[JsonSerializable]` line on `OperationSettingsJsonContext`.
2. The class: `Operation<TSettings>` (stored), `DerivedOperation<TSettings>`, `JointOperation<TSettings>` (one run
   for several images), `MultiResultOperation<TSettings>` (several results of one step, with fixed inputs or a set),
   `RunNamedOperation<TSettings>` (results named by the run) or `FindingOperation<TSettings>` (no pixels). It reads
   through `OperationInput`
   (`TryRead`, or `TryReadMaster` where the verb masks the absent ring) and writes with `OperationOutput.Write`, or
   `WriteWithCounts` where every pixel of the result lies where its input's does. It calls the existing routine and adds nothing.
   One that a model serves answers `ServedBy` with nothing where none does, and says in `Description.Needs` what it takes.
3. The verb calls it. Where the verb needs more than the file (a companion picture, a second output), the operation
   offers the work without the files, as `GradientOperation.ExtractAsync` does, and both write with the same writer.
4. A line in `WorkbenchServiceCollectionExtensions.AddWorkbench`, by its type: a factory lambda only where the container
   cannot fill the constructor, with the reason beside it.
5. Its `OperationDescription.Summary`: what it does, in one plain sentence a person reads in the app's step panel (no
   em-dash, no double hyphen). `tianwen workbench operations` prints it, and `WorkbenchRegistrationTests` requires it of
   every operation the catalog holds, and a description of every setting (`EveryOperationDescribesEachOfItsSettings`).
6. A fraction, where the engine has one: override the `RunAsync` (or, for `RunNamedOperation`, `RunIntoAsync`) overload
   that takes an `IProgress<double>?` and report a value in [0, 1]. The overload without it stays the verb's routine
   and calls the one with it with no progress, so a verb and a run reach the same code. An operation that reports none
   keeps the default overload, which is the routine alone. The stack feeds one (`StackOperation.FractionReports`, from the
   pipeline's phases, never going back); the enhance does not yet.
7. Where its defaults alone are refused (a crop's rectangle of no size), `OperationDescription.NewStepSettings`: the settings a step
   added by hand starts with (`WorkbenchWorkflows.AddStepAsync`), so it runs at once. Crop starts with the coverage scan, and every
   template writes its crop the same way; `EveryStepOfEveryTemplateHasSettingsItsOperationTakes` reads every step of every template
   through its operation's `TryReadSettings`.
8. A step in `WorkbenchVerbParityTests`, so its command line and its file are held to the verb's. The enhance's is in
   `WorkbenchEnhanceParityTests`: the step and the verb there share one pipeline of stand-in enhancers. A verb that is
   not a `tianwen image` one has the same test beside it (`WorkbenchSolveTests` for `tianwen solve`,
   `WorkbenchStackTests` for `tianwen stack`).

## Not here yet

Each is a later phase (W2 to W9), and none is assumed by the code above.

- **Operations.** None of W1's is left to wrap: every colour step of #2465 is here, so is the canonical enhance
  (#2466), so are the planetary steps (#2468: by the owner's call of 2026-11-23 the stack, the compose and the
  sharpening, with AUTO's three choices), and so is the stack of a set of frames (#2467).
- **Planetary grading, and a look.** `planetary grade` scores a capture's frames and writes nothing a later step
  reads, so it is a fact about a capture and W9's (#2236), as statistics are. `planetary colour` is a measurement
  against OPAL's maps and not what balances a master; the balance is inside the stack and the compose. A look
  (`planetary look`) is a rendering of the linear master and never a new master, so it goes with how a result is
  shown and exported.
- **What a stack keeps between its runs.** A `stack` step judges cloud without the clear nights a rig keeps; a stack
  re-integrated from its manifest is W5's (#1645).
- **Statistics** (`image stats`, `image sources`, `image channel-offsets`). A measurement changes nothing a later step
  reads, so as an edit of a list it would only give every step after it another key. It is a fact about a step's
  result, which is W9's (#2236): measured when a gate or a panel asks, and kept by the key of the result it measures.
- **Preconditions and how an operation previews**: the facts are W9's (#2236), the preview W12's (#2239).
- **The enhance program's steps as edits of their own.** The enhance is one step today (above). Each of its steps
  shown and switched by itself is W6's (#1646).
- **A percentage from the steps a model serves.** The stack, the comet stack, the calibration and the grade report a
  fraction; every other step says lines only, which the long ones (the enhance, the deblur, the denoise, the star removal) should not.
- **A hand reject or keep is a stack setting** (`reject`, `keep`; `LightHandEdits`, #1644): the key holds them, the stack leaves a
  rejected light out before its gate draws lines (`FrameFate.SkippedHandReject`) and a kept light is never left out by the gate or the
  cloud judge. The stack's manifest records each frame's metrics, guiding, gate reasons and the run's gate lines (optional fields), which
  `LightInspector` reads after a stack. Details: `workbench-app.md`, "Inspecting the lights".

## Moved from CLAUDE.md, 2026-11-30

`CLAUDE.md`'s section "Operations and the workbench" as it stood before it was cut to its rules, word for word.
The sections above say nearly all of it at length; this is the short form a comment or a plan may still cite.

- **A verb's file-to-file work is its operation's routine** (`Operation<TSettings>`): the verb builds the settings and
  calls the operation, and `WorkbenchRunner` reaches the same method. A new operation ships its step in
  `WorkbenchVerbParityTests`, which holds its file to the verb's, to the byte (the enhance's is
  `WorkbenchEnhanceParityTests`; `image sharpen` shares the program with its operation and not the run).
- **Other pixels for the same settings is a new `Version`** of the operation (the enhance's default program is pinned by
  a test); what serves a step (`ServedBy`) is in its key, asked once a plan and under the step's own backend
  (`IEnhancerAvailability.NameUnder`), and an in-house enhancer's name carries its model file.
- **An operation is registered by its type** (`AddWorkbench`): a factory lambda only where the container cannot fill the
  constructor, with the reason beside it. The catalog takes every `IOperation`; never a keyed lookup at run time.
- **A setting is a settable property with its default** (never `init`), in `OperationSettingsJsonContext`, which refuses
  a member the type does not have.
- **Nothing is decided by a file's date**: a step runs when its key (`StepKey`) is not in the `StepStore`. The store
  reads and removes only what its index names. The one narrowing is a set of frames (a folder as an original): its
  key is made of every frame's digest, and `FrameDigestIndex` does not read a frame again while its size and time
  stand; `--verify-frames` reads them all.
- **A step whose results are named by its run** (`IRunNamedOperation`, a stack's masters) keeps the list of them
  under its own key and each result under `StepKey.OfResult`, with the files that belong beside it; it has no image
  of its own, so nothing takes the step itself.
- **A step never asks what this computer remembers** (a camera's last telescope, the viewer's clear nights): its
  result follows from its inputs and its settings. The verb has an option that leaves the memory out
  (`--no-telescope-memory`, `--no-clear-night-references`), and the step's command line says it. **Nor does it ask
  the network**: a comet's ephemeris is a track file (`CometTrack`, written by `tianwen comet track`), an original read
  by its bytes, never Horizons asked mid-step (`comet-stack`, #2489).
- A stored step reads files and writes one; only a derived step (crop) hands its result on, in memory, to the step
  after it. A step that writes no pixels (`IFindingOperation`, the plate solve) keeps its finding in the store under
  `StepKey.OfFinding` and hands on its input with the finding applied; a plate solution kept as a file is
  `PlateSolutionFile`, read through `WCS.FromHeader`.
