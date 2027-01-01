# Before/After Split Slider (viewer A/B comparison)

**Status: P0-P3 DONE** (design captured and implemented 2026-08-18; idea: user, after
asking what the viewer's Enhance button actually does and finding it swaps the image with no way back.
P3 and the left half's own stretch, balance and layout: 2027-01-01, after the owner found that the comparison
"has some issues [...] especially after doing enhance steps").

A draggable vertical divider across the image: left of it the "before" rendition, right of it the
"after", with the same pan/zoom so features line up. The request was "for all modes really", and
the constraint the user set is the one that shapes the whole design: *"only though if that doesn't
cost like crapton of memory"*, alongside the standing preference for avoiding CPU copies.

## The name covers two features with completely different costs

| | what differs | extra pixels | examples |
|---|---|---|---|
| **Uniform A/B** | the `StretchUniforms` only | **none** | stretch mode, WB (auto + manual), bg-neutralisation, curves, HDR knee, luma weighting, debayer algorithm, normalize |
| **Pixel A/B** | the sampled textures | one texture set | AI enhance, wavelet re-sharpen, RAW vs STACK |

Uniform A/B is free -- the same three textures sampled twice with two uniform blocks. It covers
most of what "all modes" means and should ship whatever is decided about the expensive half.

Pixel A/B needs a second set of channel textures, and that is the part with a memory story.

## Mechanism: two scissored draws, not a shader branch

`VkDynamicState.Scissor` is **already** a dynamic state on both viewer pipelines, and
`RecordImageDraw` already binds set 0 (the `StretchUBO`) and set 1 (the three `sampler2D`s) as
separate descriptor sets before pushing the projection and drawing. So a split is:

```
scissor = contentRect INTERSECT left-of-divider ; bind (uboA, samplersA) ; draw quad
scissor = contentRect INTERSECT right-of-divider; bind (uboB, samplersB) ; draw quad
restore scissor
```

**This needs no GLSL change and therefore no SPIR-V re-bake**, which is worth protecting: the
shaders are pre-baked, committed, and a forgotten re-bake is caught only by warning TWSH0001. One
mechanism serves both features -- uniform A/B binds the *same* sampler set for both halves, pixel
A/B binds the same UBO for both. They compose: comparing a different stretch of a different plate
is the same two draws.

Cost in Vulkan objects: the descriptor pool grows from `maxSets = 4` to 6, uniform-buffer
descriptors 2 to 3, combined-image-sampler descriptors 6 to 9. One extra ~416-byte UBO slot. Nothing
that shows up in a memory graph.

**Two things the implementation settled that this section had guessed at:**

- **The clip is DIR.Lib's, never a raw scissor, and that put the split in the base class.** `PushClip`
  reaches `vkCmdSetScissor` on the current command buffer immediately (`VkRenderer.ApplyClip`), and the
  clip stack already owns intersect-with-parent plus the restore. So `VkFitsImagePipeline` touches no
  scissor at all and the whole split lives in `ImageRendererBase` -- surface-agnostic, and therefore
  testable on the offline `RgbaImageRenderer` rather than only through a GPU readback.
- **Two UBO slots are mandatory, not a tidiness choice.** The two draws are recorded into ONE command
  buffer and the GPU reads a UBO at EXECUTE time, so write-A / draw / write-B / draw would hand both
  halves the values written last. The failure is silent and looks exactly like the comparison doing
  nothing. The stretch UBO therefore holds two slots strided to `minUniformBufferOffsetAlignment`.

## The "before" is a document without its pixels

What an enhance replaced is held as its `AstroImageDocument` (`SplitCompareController.BeforeDocument`): its statistics, its
colour balance, its plate solution, its star list, a few megabytes. Its pixels are on the card while somebody compares, and
otherwise only in its file.

**The first design held the textures and nothing else, and that was wrong.** It said that the before half needs no statistics and no
stretch solve, since those belong to the document on show. They do not. The left half drawn by the other picture's settings is not
the picture that was there (found by drawing each case, 2027-01-01; the owner had seen it in the released viewer):

| What was done | What the left half showed |
|---|---|
| Enhance, with a balance measured on the stars | the original in the camera's own colours, green: an enhance puts the balance INTO its pixels, so the result has none left to multiply by |
| Enhance with no balance | the original by the stretch solved for the enhanced picture: too dark or too bright |
| Enhance a single raw frame | the mosaic read as three finished colours: red on black |
| another channel chosen since | the channels that were on show when the enhance ran |
| little memory free | the enhanced picture, on both halves, with nothing to say so |

So each half is drawn as the viewer shows that picture by itself, under the dials as they stand:

- **Its own stretch.** `ImageRendererBase.PrepareBeforeStretch` solves it from the before's own statistics. A dial still moves both
  halves, since both are solved with it. One dial writes into the document, the levelling of the sky's colour: switched off, it is taken
  out of both (`LeaveBackgroundAsItIs`), where the left half had kept its own from the time it was on show.
- **One balance for both.** A balance measured, or brought to another white, after the enhance is the original's too: same stars,
  same filter (`AstroImageDocument.TakeBalanceOf`, also when Enhance is turned off). Where the result holds its balance in the pixels,
  the original keeps its own, and the calibration switch, which does nothing to such a result, leaves both halves balanced.
- **Its own layout.** What the textures hold, how many there are and where a mosaic's pattern begins are said per half
  (`TextureLayout`, `TexturesOf`), and the layout is worked out at each draw, so the Demosaic dial moves both halves as well.
- **Its own grid and size.** An enhanced crop is placed in the whole frame by `SourceCrop`, and the plate solution's grid follows.

## Policy: pixels only while somebody compares

The owner, 2027-01-01: *"paramount is that we dont keep too many copies of the same image data around"*. Counted in whole pictures
(three colours of floats, 108.6 MB at 3008 x 3008):

| | in memory | on the card | together |
|---|---|---|---|
| a picture on show | 1 | 1 | 2 |
| enhanced with the stars taken apart, until 2027-01-01 | 4: original, result, starless, stars | 3: starless, stars, before | 7 |
| the same now | 2: result, stars | 2: starless, stars | **4** |
| the same now, while comparing | 2 | 3: starless, stars, before | **5** |

On a computer whose graphics chip shares the memory the two columns are one. `ViewerBeforeAfterTests.APictureIsHeldNoMoreOftenThanItIsShown`
counts them.

1. **The split is off: the card holds no before.** It used to keep one from the enhance on for a press that may never come.
2. **A press reads the original from its file**, off the render thread (`EnsurePlanesAsync`), uploads it, and lets the planes go
   again. Until the card has it no divider is drawn. This is the reload-on-press the first design had planned as a fallback; it is
   the only way now, so there is no second behaviour to get wrong. A file read a moment ago mostly comes from the system's own file
   cache, which is memory nobody else wants at that moment.
3. **An enhance that lands while the split is on moves the textures aside**: they are on the card already, so nothing is read and
   nothing is copied (the finding below).
4. **The card is asked, not guessed about.** No rule about free memory decides whether somebody sees what they asked for. Where the
   card refuses, or the file is gone or was written anew, the split goes off and the status line says why, and the next press tries
   again (`BeforeRefusal`). The planetary comparisons keep their check (`ShouldSkipBeforePixelCache`): there the second picture is
   built at video rate.
5. **The starless plate is not held either.** An enhance's recombine is a sum, so the starless plate is the picture less its stars,
   made a colour at a time as it is uploaded (`StarSplit.StarlessPlane`).
6. **Turning Enhance off reads the original again**, by the same route, and the enhanced picture stays until it is there. It used to
   be held for that button up to 128 MB.

What a document made in memory alone had would be gone, so it keeps its planes: nothing could give them back.

## The finding that makes the move free

`UploadChannelTexture` reuses the existing texture when the dimensions match and copies the new
pixels over it. An enhance therefore **overwrites the before pixels in place** -- meaning that at
the moment `TryApplyPendingEnhance` runs, the before pixels are *already resident on the GPU*.

Keeping them is not a copy. It is declining to overwrite: move the three handles aside into a
before-slot and let the enhanced upload allocate a fresh set. **No readback, no copy, no CPU
touch, no extra upload, no extra latency.** The only cost is the deferred free.

**What `GC.GetGCMemoryInfo` cannot see.** A `VkImage` is not GC-managed memory, nothing reclaims it under pressure, and it is
absent from `MemoryLoadBytes`. So a before-set makes the runtime *under*-estimate how tight things are, and the document cache
goes on keeping documents alive at exactly the moment GPU memory is scarce. The hold is paired with `GC.AddMemoryPressure(bytes)` and the
free with `RemoveMemoryPressure`.

## Opening another document is invalidation, not pressure

Two different reasons for the before to go away, and conflating them is what produces a stale
comparison:

| | still the before of what is displayed? | recovery | the split |
|---|---|---|---|
| **Refused by the card** | yes | the next press asks again | goes off, stays on offer |
| **Invalidated by a document change** | no | nothing to restore | must turn OFF |

The second is a correctness case before it is a memory one. A before-set from image A drawn beside
image B is not a comparison, it is two unrelated pictures with a line between them -- and where the
dimensions differ, a wrongly-scaled one.

**Do not enumerate the paths that change what is displayed.** They are: file open, file-list click,
sequence arrow, drag-drop, SER open, live frame arrival, the RAW-vs-STACK toggle, and the enhance
apply itself. `ViewerController` already sets `state.ShowStacked = false` in two of them and gets
away with it; a third flag copied to those same two places is exactly how a stale before survives
into a frame.

Instead, **the before-slot carries the identity of the document it is the before OF**, and the draw
checks it: mismatch means free the set and drop `SplitFraction` to null. The stale case stops being
something to remember and becomes something that cannot be represented.

**The pair dies together.** A change of document drops the before and turns the split off, which also settles the round
trip (open B, come back to A): A may well still be alive behind `DocumentCache`'s weak reference,
but its *after* was never persisted -- reopening A yields
A-from-disk, which IS the before. So there is nothing to compare and the split is correctly off,
rather than half-restored against a plate that no longer exists.

**The free is deferred to the render thread, never done where the swap is noticed.** A `VkImage` may still be
referenced by an in-flight command buffer. There is a precedent to follow exactly rather than
reinvent: `StashForDispose` queues replaced sources and `ReleaseCompletedTasks` disposes them
post-frame on the UI thread behind a `StillInUse` guard. The before-set joins that drain.

And it is a pressure case too. At the moment of adoption the process can
be holding the outgoing document's CPU floats (the weak-ref cache may not have let go), the incoming
document's, the live texture set and, where somebody was comparing, a before set: about 400 MB for a 3840x2160x3 frame. If the
dimensions differ, `UploadChannelTexture` destroys and recreates rather than overwriting, so the new
set is allocated while the old is still live. Dropping the before at adoption takes 99.5 MB off
precisely the peak that matters.

## The workbench compares pictures of other kinds and sizes

*Before / after* in `tianwen-edit` is the same split over two files, a step's input and its result (`WorkbenchViewDriver`): the input is opened, the
split is turned on, and the result's upload then moves the input's textures aside. That counts on the input having been uploaded, which a file from
the cache was not where it came on show in the middle of a frame (`../architecture/viewer-gpu-lifetime.md`): the left half was then the result as well. Two things happen there that no enhance does:

- **A linear input beside a stretched output.** Each half is then shown as the viewer opens that picture by itself
  (`ViewerActions.StretchModeOnOpen`): the input with its automatic stretch, the output as it is. Under the output's setting, none, the
  input was black.
- **Another size without a crop.** A resized picture is the same field, so both halves take the same place. A turned one has another shape:
  each keeps its own, at one scale about one middle. It was pulled into the other's shape.

What the card refuses is said in the step's panel (`WorkbenchActions.ComparisonRefusal`). `WorkbenchE2ETests` holds each half against the step's own
Input and Output views.

## Phasing

Tracked by #833.

| Phase | What | Status |
|-------|------|--------|
| P0 | **DONE. Split-draw mechanism.** `VkFitsImagePipeline.RecordSplitImageDraw(...)`: grow the descriptor pool, allocate a second UBO set + a second sampler set, set/restore scissor around two draws. `ViewerState.SplitFraction` (0-1, `null` = off). | DONE |
| P1 | **DONE. Uniform A/B.** "Pin current view" snapshots the live `StretchUniforms` into the B slot; the divider then compares pinned-vs-live across every uniform-driven control. Zero pixel cost, so no policy needed. Divider drag + keyboard toggle in `ImageRendererBase` (the existing `PixelWidgetBase` track-slider drag model, registered as its own hit band with a resize cursor). | DONE |
| P2 | **DONE. Enhance A/B by handle transfer.** `TryApplyPendingEnhance` moves the current texture handles into the before-slot instead of letting the upload overwrite them, and the enhanced image uploads into a fresh set. The cheap keep. | DONE |
| P3 | **DONE (2027-01-01). The memory policy**, above: the original's pixels are read on the press and let go when the split goes off, for every kind of file the viewer opens; the left half has its own stretch, balance, layout and grid. `GC.AddMemoryPressure` while held and the catch on allocation failure were there since 2026-08-18. | DONE |
| P2a | **DONE. Invalidation, which lands with P2 and not after it.** The before-slot's document-identity token, the draw-time check that drops `SplitFraction`, and the free routed through `ReleaseCompletedTasks`. Without it P2 can draw two unrelated images side by side, and a document open whose dimensions differ leaks the before set on every open. | DONE |
| P4 | **Halve it (optional).** `R16_SFLOAT` for the before textures: ~50 MB instead of 99.5 MB. It is a comparison view, not a master, so precision loss is tolerable in principle -- but an aggressive stretch has enormous gain in the shadows, so this needs a look for banding before it is adopted. Measure, do not assume. Worth less since P3: the set exists only while somebody compares. | NOT STARTED |
| P5 | **More consumers (deferred).** The GUI's viewer tab and the Live Session preview host the same renderer, so they inherit P1 for free once the divider is in `ImageRendererBase`. RAW-vs-STACK (`ShowStacked`, `K`) is a natural pixel-A/B consumer and currently costs a full re-upload per toggle. | NOT STARTED |

## The split is a control, not state plus handlers

The first implementation put five fields on `ViewerState` (`SplitFraction`, `IsDraggingSplit`,
`SplitCompare`, `PinnedRendition`, `PinRenditionRequested`) and a press / move / release branch in the
press dispatcher. It did not work, and the way it failed is the argument for the shape that replaced it.

**The viewer has TWO press dispatchers.** The embedded host routes presses through `HandleInput`;
`tianwen-fits`'s `Program.cs` has its own, because opening a toolbar dropdown and running a DI-backed
action are host concerns. Everything after that branch was a verbatim copy. The split's press branch went
into one of them, so the divider drew, stated a resize cursor, and could not be dragged in the standalone
viewer -- with nothing to connect the two copies and nothing to notice.

`SplitCompareController` owns the position, the drag, the mode, the pinned rendition and the document
from before with the generation it belongs to. Consequences worth keeping:

- **The press needs no branch anywhere.** The divider registers its region with an `onClick` that arms
  the control's own drag, from the same rect it just painted -- so "draw == hit" becomes "draw == drag".
- **Motion and release are ONE routed line**, in the one method both hosts already forward to.
- **`ViewerState` gains nothing.** The only field left is `SourceGeneration`, which is about the source
  rather than the split.
- **It is testable without a host**: press the region through `HitTestAndDispatch`, then drive
  `HandleInput` -- which is exactly what `TheDividerArmsItsOwnDragSoNoHostNeedsAPressBranch` does.
- **The labels name every dial that a pinned half keeps for itself** (`DisplayControls`). A new display setting goes into it as well as into
  `DisplayRendition`, or two halves that differ by it read "Live (same)", as they did for the finish, the sky's level, the white and the
  stars' dials until 2027-01-01. `EveryDialThatAPinnedHalfKeepsIsNamed` holds its list against all display settings there are.
- **A pin keeps dials, never a map of the pixels.** The pinned half shows the picture on show, so its dust lanes are those of that picture under
  the pinned stretch (`ImageRendererBase.Dust.cs`, handed to the pin by `HoldPinnedDust`), not the map the rendition was captured with: that one
  drew the last picture's lanes over the next.

The four older drag flags beside it (`IsResizingFileList`, `WhiteBalanceDragChannel`, `WaveletDragBand`,
`IsScrubbing`) are the same shape and are the remaining conversions; the file-list divider additionally
needs a `dividerOnClick` on `Layout.Builder.Split`, since DIR.Lib paints that one.

## The button says when it cannot compare (#1883)

A planetary view has no pre-enhance pixels, no crop and no pin, so A | B used to be a press that drew nothing.
`SplitCompareController.AvailabilityOf(mode, hasBeforePixels, hasCrop)` is the ONE availability rule per mode
(`BeforePixels` needs a picture from before, `CropExtent` a crop, `PinnedSettings` a pin or a pending pin) and answers
available or a plain-language reason. The button asks it with `HasBefore`, since a press fetches the pixels; the divider with whether the
card has them for the channels on show. `ResolveDividerX` (is a divider drawn) and `ButtonState` (what a press
would do: `ModeOnPress` picks by `Toggle`'s own precedence) both read it, so the divider and the button cannot
disagree. When nothing differs, the button is drawn in the toolbar's disabled look with the reason as its
declared tooltip, and stays pressable, since a press still pins; the reason says to move a dial after pinning,
enhance or crop. Pinned by `ViewerSplitTests` at DPI 1 and 1.5. The planetary modes themselves (sharpened vs
unsharpened, raw vs stack, Live vs Full) are the rest of #1883.

## A planetary stack compares the sharpening: Unsharpened | Sharpened (#1883)

On a planetary stack view, Live or Full (a `LiveStackPreviewSource`, which is what implements `IUnsharpenedPreview`), the sharpening is the
enhance, and the question A | B answers is what it did. `SplitCompare.Unsharpened` is the mode `Toggle` picks there, ahead of retained
before-pixels and pinned settings, whenever sharpening is on (`SplitCompareController.StackCompares`). Its left half is the master as
stacked, its right the sharpened one on show, **both under the live display settings**, so the Enhance dials move only the right half's
pixels. Labels: "Unsharpened" and "Sharpened".

- **It reuses the before slots, and only those.** The unsharpened master goes into them through `TryUploadBeforeImageChannel`
  (`VkFitsImagePipeline.TryUploadBeforeChannel`), from `PrepareFrame` and nowhere else. A same-size master is overwritten in place as a
  live upload is; a different size gets a new texture and the old one goes through `VulkanContext.DeferDestroy`. A set the pipeline
  did not upload (an enhance's retained pixels) is released first, never written over (its format may be 8-bit).
- **It is uploaded once per master, never per dial move.** `IUnsharpenedPreview.UnsharpenedGeneration` moves only when the stack
  publishes a new master; `SetSharpen` re-sharpens off the cached raw master and leaves the unsharpened document, and its generation,
  alone. The widget keys its upload on (source, generation, channel view), so a Live to Full switch, which may count generations
  alike, still uploads.
- **It is built only while wanted.** `WantUnsharpened(true)` is said each frame the split is on in this mode; with it off, or the
  view off the stack, the stack lets its copy go and the before slots are released. Its scale is the sharpened master's divisor
  (`ScaleToFullScaleInPlace(display.UnitScaleDivisor)`), so the halves differ by the sharpening and not by a peak the sharpening moved.
- **It says when it compares nothing** (the section above): sharpening off is a dim button with the reason as its tooltip, and the
  view leaving the stack (Raw) turns the split off, as a stale before is dropped.
- **Known limit:** the unsharpened master is the stack as it came, before the colour alignment and the limb drawing that belong to the
  sharpened view (`PlanetaryLiveLimb`), so a colour master's halves can differ by those as well as by the wavelets.

## A planetary stack compares what stacking bought: Raw | Stack (#1883)

`SplitCompare.RawVsStack`: the left half is the capture's frame at the playhead, the right the stack, both under the live display
settings. It needs the stack's frames in hand, so only a stack over a capture's own SER offers it (`IRawFramePreview.CanShowRaw`: a
`StackedMasters`, never a node's masters nor a master opened as a file, whose dim option says so). A press picks it by itself only
where the sharpening is off and there is nothing else to compare; with sharpening on, Unsharpened stays the default.

- **The disk is placed by the stack's own registration, never a centre of mass.** `PlanetaryRawFrame.LoadPlacedAsync` loads the frame,
  demosaics it as a master is (`PlanetaryMaster.MergeAndDemosaicAsync`, so a split-CFA frame lands on the master's full grid), and
  registers it onto the stack's master with `GlobalAligner` (`FromReference` over the master, `Estimate` of the frame): the call
  `RollingWindowStacker` makes for every frame it folds, tile size and correlation choice included. The frame is sampled at
  `(x + Dx, y + Dy)`, so it is DRAWN `(-Dx, -Dy)` from the stack's origin (`IRawFramePreview.RawOffset`). A frame whose size is not
  the master's is not placed (no common grid), and the option dims with the frames-not-in-hand reason.
- **One draw path.** The comparison quad is the live quad with its origin moved by `SplitCompareController.ComparisonOffset`
  times the scale; the left half is then bounded to the live quad as the crop case is. Same size, same scale, only the origin moves.
- **Built once per (frame, stack), only while wanted.** `LiveStackPreviewSource.WantRaw` loads off the render thread in a task of its
  own (apart from the stack task, which it never preempts), keyed on (playhead, stacks published); a frame that cannot be placed is
  asked again only when the playhead or the stack moves. `RawGeneration` moves per published frame, and the widget re-uploads into the
  before slots on a new generation only. The frame is put on the scale the display master is shown on (`Built.DisplayDivisor`).
  Disposal waits for this task as it does for the stack's, since both read the stream.
- **The choice** is a `Layout.Builder.ButtonGroup` under the labels, declared only while the split is on over a stack view
  (`RenderPlanetaryChoice`): "Sharpening" (Unsharpened | Sharpened) and "Raw | Stack". An option that cannot compare is dimmed with its
  `AvailabilityOf` reason, the rule the divider and the A | B button read. The choice is the controller's `Mode`, per viewer, never saved.
- **Known limits:** the raw frame is demosaiced on the CPU as a master is (MHC), where the viewer's Raw view runs the GPU demosaic of
  the chosen algorithm, so the two can differ in fine colour; and the stack on show lags the playhead by one stack, so while the
  playhead plays the frame is registered against the master that is on show, not the one being built.

## Invariants (set now, before code exists)

- **The before is a document without its pixels.** Never hold a second picture's planes for a comparison: they are on the card while
  it is shown and in the file always (`LetPlanesGo`). Every panel reads the displayed document.
- **Each half is the picture as the viewer shows it by itself.** Statistics, balance, layout and grid are that half's own; only the dials are
  shared. A stand-in that draws the picture on show for both halves proves nothing (`CardStandIn` draws what was uploaded).
- **No shader edits.** If a step appears to need one, the design has drifted off the scissored-draw
  mechanism -- reconsider before re-baking SPIR-V.
- **Intersect the scissor, never replace it.** The image draw shares a command buffer with chrome
  that may already be clipping; the split rect is `existing INTERSECT half`, and the previous
  scissor is restored after the second draw.
- **The split is display state only.** It never writes a file and never changes what save/export
  emits. Same rule as the masked finishing boost being a render stage.
- **Never block the render thread on a reload.** The press path hands the read to the pool and looks at its end in `PrepareFrame`
  (`PlaneReader`), not an await on the loop and not a lock.
- **Losing the before is always safe.** It must degrade to a split that is off with the reason in words, never to a
  broken or half-drawn view, nor to one picture under two names.
- **The split's state lives on its control, never on `ViewerState`.** A flag there buys a branch in
  every press dispatcher, and there are two.
- **A before belongs to exactly one document, and the draw proves it.** Identity is checked where
  the comparison is drawn, not maintained by clearing a flag on each path that swaps the image.
- **GPU objects are freed on the render thread's post-frame drain**, never at the point the swap was
  noticed -- that point is a thread-pool continuation, and the handles may still be referenced by an
  in-flight command buffer.
- **Peak matters as much as steady state.** On a UMA box the GPU allocation competes with the same
  pool as the CPU decode. That is why an enhance that lands on an open split moves the handles, and why the planes a press reads go as
  soon as the card has them.

## Open questions (decide at the phase, not now)

- **Does P4's half-float band?** Deep shadows under a hard MTF are where it would show. Render the
  same frame both ways and diff, rather than reasoning about it.
- **Does `ShowStacked` become a slider or stay a toggle?** It is the one existing pixel pair, and
  folding it in would remove a re-upload per press -- but it changes a shipped keybinding's
  behaviour, so it is a P5 decision, not a P2 one.

## Related

- [rc-astro-enhancers.md](rc-astro-enhancers.md) -- the enhance path whose one-way swap prompted this.
- [multi-source-previewer.md](multi-source-previewer.md) -- the viewer this lands in, and the
  `IPreviewSource` model the live sources use.
- [gpu-stretch-tests.md](gpu-stretch-tests.md) -- the GPU readback harness P0's test should join.
- [layout-driven-ui.md](layout-driven-ui.md) -- the divider is an interactive control, so it keeps
  its own arranged rect under that plan's DoD.

## A capture's two stacks compare: Live | Full (#1883)

`SplitCompare.LiveVsFull`: the Live rolling stack against the Full stack (the Auto view's, #1877's names). Whichever is on show is the right
half, the other the left, so from the Live view the labels read "Full | Live" and from the Full view "Live | Full". Both are sharpened by
the same routine with the dials on show (`SetSharpen`, handed to the other layer by `ViewerController.TickPeers`; never a second
sharpening path), under the live display settings.

### The three planetary comparisons and how each is chosen

| Comparison | Left | Right | Offered when | Chosen |
|---|---|---|---|---|
| Sharpening (`Unsharpened`) | master as stacked | sharpened master | a stack is on show with sharpening on | the default of a press |
| Raw \| Stack (`RawVsStack`) | the frame at the playhead | the stack | the stack is over a capture's own frames | the row, or a press where nothing else compares |
| Live \| Full (`LiveVsFull`) | the other stack | the stack on show | the other stack exists | the row only |

The row is a `Layout.Builder.ButtonGroup` under the half labels (`RenderPlanetaryChoice`), declared only while the split is on over a stack
view. An option that cannot compare is dimmed with its `AvailabilityOf` reason, the one rule the divider and the A | B button read; Live | Full
says to build the Full stack (Auto, Shift+K) or open the capture where its Full master sits beside it.

- **"Exists" means built this session, or beside the SER.** The Auto view's layer counts once built; otherwise
  `PlanetaryAuto.OutputPaths(dir, name).Master` beside the SER counts, probed once per capture off the render thread (never a `File.Exists`
  per frame). Choosing the option with only the file in hand reads that master as a layer of its own (`FixedMaster`, off the render thread,
  held beside the Auto view's and dropped with the capture); the divider waits for it as it waits for any second image.
- **The disks coincide by the same placement rule as Raw | Stack**: `PlanetaryRawFrame.RegisterOnto` (`GlobalAligner` of the other
  master's disk onto this one's, the registration a stack gives a frame), never a centre of mass. It reads the two linear masters, which
  need not be the same size (a Full master is cropped to where 0.95 of its frames reached), so the left quad is drawn at its own size, its
  origin moved by `ComparisonOffset`, and bounded to the live quad.
- **Built once per change.** `LiveStackPreviewSource.WantPeer` registers off the render thread, keyed on (this stack's stacks published,
  the other's); `PeerGeneration` moves when the other layer publishes (a new stack, or a re-sharpen as a dial moves) and the widget
  re-uploads into the before slots on a new generation only. Nothing is placed, held or driven while the comparison is not chosen.
- **Known limits:** the two masters are each shown on their own display scale, so a Live and a Full master that differ in peak level are
  not matched in brightness beyond what the shared stretch does; the Full master read from its file is the linear master, so its sharpening
  uses the dials on show and not the derivation its run made.
