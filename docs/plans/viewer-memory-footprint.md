# Viewer memory footprint: the two buffers beside the pixels

**Priority: HIGH.** Opening one large document costs ~2.5 GB, and ~0.5 GB of that never comes back
for the life of the process.

## The measurement

`A02-01-Project Information Drawing Standards-B mkd.tiff` -- an architectural drawing, **13228 x 9354
x 3ch**, 8-bit RGB, Deflate + Predictor 2, 585 strips of 16 rows, 5.7 MB on disk. That is
**123,734,712 px**, and the viewer's working set while it is open is about 2.5 GB.

The number is not a leak. It is what the current pipeline costs, and it decomposes exactly:

| Buffer | Bytes/px | This doc | Lifetime |
|---|---:|---:|---|
| Decoded TIFF raster (`TiffDocument.Pages[0].Pixels`, contig 8-bit RGB) | 3 | 354 MiB | transient, but alive *while* the float planes are filled |
| The float `Image` -- one `float[h,w]` per channel | 12 | 1,416 MiB | while the document is open |
| Host-visible staging buffer (`VkFitsImagePipeline._stagingBuffer`) | 4 | 472 MiB | **process lifetime** |
| Histograms (3 x 2048 floats) | -- | 24 KiB | -- |
| **Peak while loading** | **19** | **2.19 GiB** | |
| Steady state once the raster is collected | 16 | 1.84 GiB | |

Plus device memory: three `R32Sfloat` images, **12 B/px = 1.38 GiB**. On a shared-memory GPU (the
Snapdragon dev box) that comes out of the same physical pool, so the real peak is ~3.57 GiB.

`19 x 123,734,712 = 2,350,959,528` -- 2.19 GiB, or 2.35 GB decimal. Add the 57 MB executable, SDL,
onnxruntime and the font atlas and the observed 2.5 GB is fully accounted for.

Extrapolate with `peak bytes ~= px x (src_bytes_per_px + 4 x channels + 4)`: this doc at 16-bit would
need 3.1 GiB, 16-bit mono would need 10 B/px.

## Why these are three problems, not one

The 12 B/px is the data model. `TianWen.Lib.Imaging` is float throughout, deliberately -- an
astronomical frame genuinely is float, and every stage from calibration to stretch assumes it. The
other two terms are not the data, they are how it gets there.

**M1 is a permanent cost with a transient cause.** `EnsureStagingBuffer` is grow-only: it reallocates
when a bigger upload arrives and is freed **only in the dispose path**. So one 472 MiB channel upload
high-water-marks the buffer, and every subsequent small FITS still carries it. Nothing shrinks it, and
nothing reports it -- a `VkBuffer` is invisible to the GC, so it does not even show as managed
pressure.

**M2 is a peak cost.** The raster and the float planes are both fully resident during conversion,
because `TiffReader.Read` returns a *complete* raster and `DecodeTiffPixels` then walks it. Yet the
reader already decodes **strip by strip** (585 of them here, 16 rows each) -- the whole-raster
intermediate is an API shape, not a requirement of the format.

**M3 is the floor itself, and it is viewer-local rather than a change to `Imaging`.** This is the
important distinction: making `Image` polymorphic over bit depth would touch every consumer of
`GetChannelSpan`, the whole stretch pipeline and the stacker, and is not worth it -- the pipeline is
right to be float. But **the viewer is not the pipeline.** It displays; it does not calibrate,
integrate or deconvolve. For an 8-bit display document it converts 354 MiB of samples into 1,416 MiB
of floats, uploads them, and then asks the GPU to sample them back into normalised floats -- which is
what a `R8Unorm` texture would have done for free.

So M1 changes what the process holds forever, M2 changes how high it spikes, and M3 changes the floor
for the one consumer that does not need the float model. They are independent and land in that order
of increasing cost.

## M1. Release the staging buffer when a burst of uploads ends -- SHIPPED

`tianwen`: `src/TianWen.UI.Shared/VkFitsImagePipeline.cs` plus one call site. Nothing in `Codecs`.

Add `TrimStagingBuffer()` -- destroy the buffer, zero `_stagingSize` -- and call it from the
document-load path after the last channel is uploaded.

**Do NOT free it inside `UploadChannelTexture`.** That is the obvious shape and it is wrong: the live
preview path uploads a channel **per frame**, and a colour sensor's mosaic is one large channel (an
ASI2600 frame is ~104 MB), so freeing after every upload turns a stable allocation into an alloc/free
per frame on the hot path. Only the caller knows a burst has ended, which is why this is an explicit
trim and not a policy inside the upload.

A size cap ("keep <= 32 MiB, release anything larger") was considered and rejected for the same
reason: it cannot tell a document load from a large live frame, so it would churn exactly the path
that needs the buffer retained.

`UploadToImage` is synchronous -- stated at `VkFitsImagePipeline.cs:1027` and already relied on by the
placeholder-upload loop -- so releasing immediately after it returns needs no fence.

**Effect: 472 MiB (4 B/px) off the steady state, and the high-water mark stops following the process
around.** Peak during load is unchanged; the buffer is genuinely in use at that moment.

**MEASURED, A/B on the same document and the same build otherwise: 3948 MB without the trim, 3399 MB
with it -- 549 MB back**, a little more than the 495 MB predicted (the buffer is sized to the padded
memory requirement, not to the pixel bytes). The absolute figures are higher than the 2.5 GB recorded
above because this box has a shared-memory GPU and a Debug build, which is the ~3.57 GiB case the
device-memory note predicts.

**What ships is gated on `ViewerState.SourceGeneration`, not on the upload itself.** That distinction
is the whole implementation: `UploadDocumentTextures` is ALSO the per-frame path for a live camera
feed (`LiveSessionTab`, `GuiderTab`), so trimming on every call would be the alloc/free-per-frame
regression this section warns about one paragraph up. `SourceGeneration` already increments on each
source replacement in `ViewerController` and is untouched by the live path, so it separates "a
document loaded" from "another frame arrived" without adding a flag. Pinned by
`ViewerUploadScratchTrimTests`, whose load-bearing cases are the ones asserting NO trim -- ten live
frames and three re-uploads of one document -- both of which fail against an unconditional trim. The
release itself is pinned on a real device by
`GpuStretchPipelineTests.TrimmingTheStagingBufferReleasesItAndTheNextUploadStillWorks`, which also
covers re-uploading afterwards and a double trim.

## M2. Decode strips straight into the float planes -- SHIPPED (tianwen half pending the pin)

`Codecs`: `src/SharpAstro.Tiff/TiffReader.cs` -- a decode-into entry point beside `Read`, handing the
caller each decoded strip (page index, first row, row count, `ReadOnlySpan<byte>` of samples) instead
of accumulating them. The per-strip decode, the predictor inversion and the endian swap already happen
at that granularity; what changes is where the bytes go.

`tianwen`: `src/TianWen.Lib/Imaging/Image.Import.cs` -- `DecodeTiffPixels` becomes a per-strip
converter writing into the already-allocated `float[h,w]` planes. Existing behaviour stays put:
`MinIsWhite` inversion and CMYK -> RGB are whole-plane passes that run after the last strip, exactly
as now.

**Effect: 354 MiB (3 B/px) off the peak**, scaling with the document rather than being fixed overhead.

**MEASURED DETERMINISTICALLY, and not the way this section first tried.** A working-set A/B said
"1564 MB off the peak" and was noise: the SAME unmodified build then measured 3362 MB steady in one
run and 2143 MB in another, so run-to-run variance exceeds 1200 MB and cannot resolve a 371 MB
change. `GC.GetAllocatedBytesForCurrentThread` around the decode can:
`TiffStreamingDecodeAllocationTests` shows the removed allocation is **exactly one raster** --
3,240,000 B at test size against a 12,960,000 B float-plane output, with the rest accounted for to
within 5 KB. Scaled to the document above that is 371 MB. The test fails when the whole-raster path
is restored, so it measures the change rather than restating it.

**`File.ReadAllBytes` is now the dominant term for uncompressed input**, which the note below
predicted and the test had to encode in its ceiling: for an uncompressed page the file IS
raster-sized, so M2 alone trades one for the other there. Closing it is the memory-mapping item.

**One bug found on the way, in `TiffWriter`.** It stamped the requested compression into the IFD while
its encoder switch fell through to the raw bytes, so asking for LZW wrote unlabelled-as-what-it-is
data: a file whose content and label disagree, which no reader can decode. It surfaced only because
the pixel-equality test above read 50 where it had written 3 -- two test suites had LZW cases passing
over it, since a corrupt file decodes to the same garbage through both readers and an equivalence
assertion then holds while asserting nothing. Fixed in SharpAstro.Tiff 3.11 by refusing what the
writer cannot apply.

Two things this deliberately does not fix:

- ~~**`File.ReadAllBytes` still reads the file whole.**~~ **DONE, and it was not the large change this
  predicted.** `TiffReader` already had a `Read(ReadOnlySpan<byte>)` overload whose own doc recommended
  mapping the file, so no `SharpAstro.Tiff` entry point had to move: `TryReadTiff` maps the file and
  passes the view. It matters exactly where predicted -- an uncompressed TIFF of these dimensions is
  354 MB on disk, so `ReadAllBytes` was handing back a byte[] as large as the raster M2 had just
  removed, trading one term for the other. Measured on the allocation test: the uncompressed case went
  19,444,760 B (raster + file) -> 16,204,608 B (M2, file only) -> **12,965,424 B**, against float
  planes of 12,960,000 B. The decode now allocates its own output plus 5.4 KB. Scaled to this
  document, that is 371 MB of raster plus 371 MB of file gone, leaving only the 1,485 MB of planes.
  The test's ceiling was tightened to exclude the file bytes and was seen to fail against the
  `ReadAllBytes` version, so it measures the mapping rather than assuming it.
- `ExifReader.FromTiff(bytes)` needs the header bytes, so it keeps its current input.

## M3. Let the viewer hold the source bit depth -- DESIGN

M1, M2 and the mapping removed everything that was not the data. What is left is the data model, and
for the reference document it is now the *entire* cost: **1,485 MB of float planes on the CPU and
1,485 MB of `R32Sfloat` device images**, 2,227 MB of the 2,251 MB measured. Nothing else is material.

The premise from the top of this file still holds -- `TianWen.Lib.Imaging` is right to be float, and
making `Image` polymorphic over bit depth is not worth it. **The viewer is not the pipeline.** It
displays; it does not calibrate, integrate or deconvolve. For an 8-bit document it converts 354 MiB
of samples into 1,416 MiB of floats, uploads them, and asks the GPU to sample them back into
normalised floats -- which is what an `R8Unorm` texture does for free.

### What the design turns on, and it is not the shader

The shader is a non-issue: `texture()` on `R8Unorm` / `R16Unorm` returns a float in [0,1] exactly as
`R32Sfloat` does, so `image.frag` and the whole stretch chain are untouched, and those formats have
*wider* linear-filtering support than `R32Sfloat` (which the pipeline already probes for).

What it turns on is **who still needs floats, and whether they need them resident**. Auditing the
consumers of `AstroImageDocument.UnstretchedImage`:

| Consumer | Needs | When |
|---|---|---|
| Most of the viewer chrome | metadata only (`ChannelCount`, `SensorType`, Bayer offsets) | always -- no pixels at all |
| GPU upload (`IPreviewSource.GetChannelData`) | pixels | always -- **but the sampler can normalise, so floats are not required** |
| Stretch stats (median / MAD / histogram) | pixels | once, at load -- computable from integer samples directly, and *cheaper* |
| **Star detection (`FindStarsAsync`)** | an `Image` | **automatically at every load** (`ViewerController.StartStarDetection`) |
| Colour calibration / auto-WB | pixels | on demand |
| Enhance (`SharpenPipeline`) | float end to end | on demand -- and it already round-trips a temp FITS |
| Plate solve | detected centroids, not pixels | on demand |
| Info-panel probe | one pixel | per frame, trivial either way |

**Star detection is the finding that shapes this.** It runs on every document open, not on demand, so
if it needs a float `Image` then the float planes exist anyway and M3 would save only the device half.
That single fact is the difference between a 1,114 MB win and a 2,227 MB one, and it is not visible
from the memory table at all.

### Options -- and the seam is NOT the CPU/GPU boundary

A first cut of this design split M3 at the CPU/GPU boundary (device-only, then CPU) and claimed the
device half "can ship before the CPU half and the CPU half does not redo it". **That was wrong**, and
the reason is worth keeping: to upload 8-bit you need 8-bit samples, and the document currently
converts to float and DISCARDS them. So a device-only change would have to re-quantise floats back to
bytes at upload time -- workable, lossless for an 8-bit source, and deleted again the moment the
document retains its raster. A throwaway mechanism.

The seam that actually works is **what the document HOLDS**, in two steps:

**D3' -- the document retains the source raster and uploads it directly.**

- Costs +3 B/px to hold, saves 9 B/px of device memory: **net -6 B/px**, with no re-quantise step.
  **Measured, not projected** (step 4, `GpuChannelFormatTests`, 2048x1536, driver-reported so
  alignment padding is in): RGB device 37,896,192 B -> 9,437,184 B = **-9.05 B/px**, held +3.00,
  **net -6.05 B/px**; mono **-3.02** device, +1.00 held, **net -2.02 B/px**. Only the DELTA is used,
  never either total, so a channel a case does not upload cancels out.
- No `IPreviewSource` change: the existing float accessor keeps working, because the float planes are
  still there. Only the upload path and the texture format move.
- Shippable alone, and it is exactly the data change D1' builds on rather than something D1' undoes.

**D1' -- stop keeping the float planes resident.** Demote them to a transient of the two passes that
need them at load (stretch stats, star detection), then release. Steady state falls to
**6 B/px** (raster + device) against 24 today; peak becomes 18 B/px.

**D2 -- remove even that transient** by making star detection depth-agnostic, which takes peak to
6 B/px as well. Gated: see the recommendation below.

### Where the work lands, concretely

- `VkFitsImagePipeline.UploadChannelTexture` / `CreateChannelTexture` -- **DONE.** The count above
  said six sites and was wrong: 1098 and 1124 are `CreateHistogramTexture`, whose float bin data
  must STAY `R32Sfloat`, and 443/1040 are its uploads. The channel sites are 263 (upload), 1015 (the
  1x1 placeholder), 1052 (imageCI) and 1085 (viewCI). Format is now per-channel state
  (`_channelFormats`) and **part of the recreate condition, not just the size** -- a texture cannot
  change texel format in place, so an 8-bit file opened after a float one at identical dimensions
  must still reallocate, or the copy reinterprets the new bytes through the old format and draws
  garbage at the right size. `ReadbackChannelFirstFloats` divides by 255 for a UNORM channel so the
  test diagnostic keeps returning [0,1] like the sampler does.
  Measured on an Adreno X1-85 at 256x256: **R8Unorm is 0.246 of R32Sfloat** (196,608 B against
  798,720 B over all three channels, driver-reported so alignment padding is included), via the new
  `ChannelDeviceBytes` -- the `StagingBufferSize` pattern, because a `VkImage` is invisible to both
  the GC and working set. Pinned by `GpuChannelFormatTests`; dropping the format term from the
  recreate condition fails all three.
  - **That test was order-dependent until step 4 caught it, and the failure mode is worth knowing:**
    `ChannelDeviceBytes` sums ALL THREE channels, so uploading only channel 0 measures it against
    whatever the other two happen to hold. It read 0.247 for a long time purely because nothing
    before it had uploaded anything big; adding a 2048x1536 case to the same shared fixture made it
    report **0.969**, i.e. the format change having achieved nothing. A per-channel claim must
    upload every channel, or difference two reads.
- `ImageRendererBase.UploadDocumentTextures` -- **DONE.** Each of the three upload sites (raw Bayer,
  3-channel composite, single-channel view) now tries `TryUploadRetainedRaster` first and falls back
  to the float span. Three things about the shape are load-bearing:
  - **The override IS the capability declaration.** The 8-bit upload is a virtual
    `TryUploadImageTexture(ReadOnlySpan<byte>, ...)` returning **false**, and there is no companion
    "supports 8-bit textures" flag anywhere. Five classes derive from `ImageRendererBase` --
    `VkImageRenderer` plus four offline test doubles -- so a new *abstract* member would have forced a
    stub into all four, each free to get it wrong; the false default keeps them on the float path
    unchanged, which `ViewerByteTextureUploadTests` asserts directly rather than leaving implied. The
    float-only double in that suite declines by NOT overriding the method, which is the shape those
    four suites are actually in -- a double that overrode it and returned false would test something
    else.
  - **Rejected: a `bool SupportsByteChannelTextures` beside the upload, and its natural successor, a
    `[Flags]` enum of supported texel formats.** The bool shipped first and was replaced the same day.
    The diagnosis behind the enum is right -- a bool named for one depth cannot say "8 but not 16", so
    a second format needs a second bool or a rename -- but a capability *set* is the wrong cure: it
    states every format TWICE (advertised, and implemented) and lets a backend claim a depth it never
    wrote, a disagreement nothing except a runtime throw can catch. That throw was in fact the whole
    guard behind the bool. Folding the claim into the method makes the lie unrepresentable and costs
    ONE member per format instead of two. It also buys the caller nothing to give up: a document
    retains exactly one depth (its source container width), so at most one raster lookup can ever
    succeed and there is nothing for a set to help choose between.
  - **The bool was additionally justified by an ordering that does not survive inspection**, which is
    worth recording because it read convincingly: "checked before the raster is looked for, because
    widening the bytes back to floats would be worse than never asking". Nothing widens anything on the
    fallback path -- the floats are already resident, which is the whole premise of D1' -- and the real
    short-circuit for a live source is the `source is not AstroImageDocument` test, which was already
    first. Removing the flag costs a float-only backend one `TryGetSourceRaster`: a field read and two
    bounds checks, per document change, not per frame.
  - **The single-channel site uploads source channel N into texture slot 0**, so the raster lookup
    takes the source index while the upload takes the slot. Passing the slot to both would upload
    channel 0's bytes while claiming to show blue.
  - Reaching the raster via `source is AstroImageDocument` needs no `IPreviewSource` change, and that
    is the interface's own documented pattern for document-only features (a SER frame has no retained
    raster and takes the float path). Safe because `IPreviewSource.GetChannelData` forwards to
    `UnstretchedImage`, the very image the raster hangs off -- and any transform that recomputes pixels
    builds a new `Image`, dropping the raster rather than carrying a stale one.
  - Verified end to end in `tianwen-fits` on a hand-written 8-bit TIFF (deliberately not written by
    `SharpAstro.Tiff`, so the importer meets a third-party layout): all five synthetic stars land at
    their computed screen positions, the diagonal gradient runs the right way (so no transposition or
    row offset), and the reported median matches the generator's expected mean. A cost probe cannot
    see pixels, so this half needed an eye on it.
- `AstroImageDocument` -- holds `UnstretchedImage` (`AstroImageDocument.cs:51`). D3' adds the retained
  raster beside it; D1' is what removes the float planes from that field.
- `Image.BitDepth` already carries the source depth, and `BitDepthEx.CarriesDisplayDataOnly` already
  answers "is this 8-bit" for the pre-stretch rule -- the same predicate selects `R8Unorm`.
- `TiffChannelSink` (`Image.Import.cs`) is where an 8-bit raster could be retained during the
  streaming decode at no extra cost, since the samples pass through it already.

### M3 prerequisite, found by measuring: `BitDepth` was carrying two facts

**`BitDepth` is the SOURCE container width -- and star detection was reading it as a statement about
sample SCALE. So every 8/16-bit document detected zero stars.** Fixed before D3' rather than
alongside it, because D3' leans harder on the container meaning (it picks `R8Unorm` from it) and
would have entrenched the conflation.

The importer normalises integer samples to `[0, 1]` but records the container width, so a 16-bit PNG
arrives as unit-referred samples labelled `Int16`. `Image.IsUnitScaledFloat` required
`BitDepth.Float32`, so that image binned into **two** histogram buckets (`threshold = round(1.0 *
0.91) + 1`), `Background` answered `bg=0 starLevel=1 noise=1.09`, and `FindStarsAsync` took its
"abnormal file" exit. The two rescalers could not paper over it: both early-return `this` when the
peak is already <= 1, so an image that arrives normalised never reaches the code that stamps
`Float32`.

Measured on ONE array of pixels, changing only the declared depth (`DocumentOpenCostProbe`, 6000x4000
with 3,000 planted Gaussian stars):

| declared `BitDepth` | hist threshold | detection level | stars found |
|---|---|---|---|
| `Float32` | 0.910 | 0.303 | **2,532** |
| `Int16` | 2.000 | 3.191 | **0** |
| `Int8` | 2.000 | 3.191 | **0** |

End-to-end through a real file (`UnitReferredImportStarDetectionTests`, 16-bit PNG, 40 planted
stars): **0 before, 38 after.** Nothing reported it -- the star overlay, HFD/FWHM, Boost, Calibrate
and SPCC are all gated on a non-empty star list, so they went quiet. Same symptom the enhance path
already has a note about in CLAUDE.md, different cause.

The fix is `Image.SamplesAreUnitReferred`, set by the two importers, forwarded by the five sites that
copy another image's `BitDepth`. The predicate is a union (`Float32 || flag`) and the peak tolerance
still gates both, so a sample at 255 cannot be talked into unit scale by a flag. The pre-existing
`AnIntegerImageIsNeverUnitScaledFloatHoweverSmallItsPeak` still passes: it constructs without the
flag, which is the ADU case it was written for.

### What the retry loop actually costs, and why `minStars` is not the lever

The theory was that the viewer asking `maxStars: 2000` made the detector rescan the frame up to three
times. **It does not, and the parameter caps nothing.** `maxStars` has exactly one effect: it
supplies the default for `minStars`. And `retries` is decremented *before* the loop condition is
re-tested, so `maxRetries: 2` yields at most **two** passes -- while the `detection_level <= 7 *
noise` guard usually stops it at one (it fires on two of the three real fixtures).

Per-pass, measured on the 3008x3008 RGGB fixture:

| stage | cost |
|---|---|
| `Background` (histogram + iterative noise SD) | 166-175 ms |
| detection pass 1 | 29-82 ms |
| detection pass 2 | 57 ms |

So the retry chain is the cheapest part of a detection, and the pass it precedes costs more than the
pass itself. Lowering `minStars` to 200 on that frame saves ~40 ms and costs **63% of the star list**
(3,014 -> 1,127). Not a trade worth taking; the call site keeps 2000 and the parameter doc now says
plainly that it caps nothing.

### The real cost of a document open, and a retracted measurement

**This section first reported `Statistics` as the dominant traversal at ~14 ns/px. That was a DEBUG
measurement and is withdrawn.** `dotnet test` defaults to Debug and this library's inner loops run
~7x slower there, so the number characterised the test configuration, not the product. Quote the
configuration alongside any timing in this file.

Re-measured in **Release**, 6000x4000x3 (24 MP), planes touched first so page faults are not
charged to whichever stage runs first:

| stage | Release before | Release after | scaled to 124 MP (after) |
|---|---|---|---|
| `Statistics(c)` x3 | 130-177 ms | 120-150 ms | ~0.6-0.8 s |
| `GetStarMaskedMedianAndMADScaledToUnit(c)` x3 | 412-632 ms | **23-70 ms** | ~0.1-0.4 s |
| `Background` (inside `FindStars`) | 18-56 ms | 16-56 ms | ~0.1-0.3 s |
| detection passes | 22-69 ms each | 23-65 ms each | ~0.1-0.3 s each |
| `ScanBackgroundRegion` x2 | 4-26 ms each | 4-44 ms each | negligible |

A document open still performs 10-12 full traversals, but the one that dominated was the
**star-masked median**, and for an algorithmic reason: two full `Array.Sort` calls over ~1.5 M
samples per channel to extract two medians. Selection replaced sorting
(`StatisticsHelper.NthSmallest` over the existing `QuickSelect`), bit-identically, and the pair
dropped ~7x. The histogram loop went 50 -> 32 ms per 24 MP channel via a flat span and a
float-domain clamp; a further 32 -> 8 ms is available by parallelising row bands and is filed
rather than taken, because it reorders the `total_value` summation that feeds the detection
threshold.

The wider point for this plan: **"why is opening a big TIFF slow" is a different question from
"why does it cost 2.2 GB", and this plan had assumed they were the same.** The timing question is
now largely answered and is orthogonal to the memory milestones below.

Of those traversals exactly one -- the decode -- is fused with anything. `Background`'s histogram
and its ~5,000-sample noise grid are both accumulative and could fold into the decode sink for
free; the detection scan cannot, because its threshold is a global property of the whole frame and
the first trigger comparison needs the last strip.

### 2026-09-25: the statistics in one vectorised walk, and no hole census without a hole (#631)

**Measured on win-arm64 (12 cores), Release, tiered compilation off**, on three files the viewer opens
every night:
- a 26 MP 16-bit mono sub;
- a 26 MP 16-bit OSC sub, an RGGB mosaic as another program writes it;
- a 3072 x 3060 x 3 float master.

The whole open is `AstroImageDocument.OpenAsync`: hot is from the page cache, median of 11, and cold is a
copy written with unbuffered I/O, median of 3.

| | mono sub | OSC sub | float master |
|---|---|---|---|
| whole open, hot, before | 204.7 ms | 323.0 ms | 239.6 ms |
| whole open, hot, after | **93.0 ms** | **90.9 ms** | **90.2 ms** |
| whole open, cold, before | 267.5 ms | 375.0 ms | 370.4 ms |
| whole open, cold, after | 122.6 ms | 125.6 ms | 255.1 ms |
| the adopt step alone, before (statistics, histograms, hole fill) | 174 ms | 317 ms | 209 ms |
| the adopt step alone, after | 46.5 ms | 47.3 ms | 48.0 ms |

What changed, and what each part bought:

- **The histogram kernel takes four samples at a time.** `Image.Traverse` walks with `Vector128`; for a
  mosaic colour it takes two loads and keeps the even lanes.
  - Every histogram in the program goes through it, bit for bit: star detection's `Background`, the
    stretch statistics, the previews.
  - One pass over a 24 MP channel went from 29.3 to 18.3 ms in `HistogramCostDecompositionProbe`, and over
    the 26 MP mono sub from 65 to 24 ms.
- **One walk per channel for the stretch statistics AND the histogram a display draws** (`Image.GetStats`,
  `StretchSolver.CollectStats`). A mosaic's whole-plane histogram and its luminance statistic share a walk
  too. The stretch half keeps no running sum: its mean used to be computed and thrown away.
  - Once each pass is vectorised, the fusion is worth less than it looked: 39 ms fused against 45 ms for
    the two vectorised passes.
  - What is left is the scattered increments and the ordered sum, not the read.
- **The channels are walked in parallel,** and a mosaic's three colours alongside its whole plane. Each has
  its own bins and its own sum, so this changes no bit. `StatsPathBenchmarks`, category "document open
  stats": 43.2 to 12.3 ms for a 3008 x 3008 x 3 frame.
- **A frame with no NaN no longer pays the hole fill's classify pass.** `Image.AnyNaN` looks for a NaN
  sixteen samples a step and stops at the first, which took the fill from 45 ms to 2 ms per open. The
  classify pass allocated its bitmaps and read every pixel of every channel to report that there was
  nothing to do.
- **The TIFF and raw open** (`OpenImageFileAsync`) spelled the same statistics out a second time; it now
  takes them from the same `ComputeStretchStatsAsync`.

**The trap found doing it: a float mean cannot show a sum's order.** The running sum is the one ordered,
floating-point part of the walk, so its lanes must be added in walk order.
- A version with two lanes swapped passed every check that compared the public `Mean`. A double summed in
  another order differs only in its last bits, and only where a rounding tie or a change of exponent
  falls; the conversion to float hides even that.
- `HistogramKernelParityTests` therefore compares the DOUBLE, through the internal `Traverse`.
- `TheRunningSumIsTakenInWalkOrder` builds the tie on purpose: a sum of exactly 2^31, then 2^-22 and 2^-21.
  It is the only test that fails with the lanes swapped.

**Left, and why** (both taken in the next section).
- **The mono walk is bounded by its ordered sum:** 23 ms of its 37 on its own. What remains there is the
  #490 question, which this does not change, because parallel bands reorder the sum.
- **A colour image's luminance statistic** is about 30 ms of a master's 48. It builds a Rec. 709 plane
  first, and that loop is the next candidate for four lanes at a time. The care it needs: its running
  minimum must keep the sign of a zero exactly as the scalar loop does.

### 2026-09-25, later: the ordered sum in parallel bands, when it is provably order-free (#490)

**The proof.** A walk's addends are floats. Each is an integer multiple of its own ulp, so all of them are
multiples of g, the smallest ulp among them.
- Every partial sum, in any order and grouping, is then a multiple of g, no larger than the sum of the
  magnitudes.
- Below 2^53 g, every one of those partial sums is exactly a double. No addition rounds, and every order,
  the walk's included, gives the same double.

`Image.TraverseInBands` walks row bands in parallel and tracks the two numbers the bound needs, the smallest
exponent and the total magnitude. It takes the sum from the bands only when the bound holds, and otherwise
takes it again in walk order.

**The evidence #490 asked for** (`ExactSumBoundProbe`, every statistics walk of a document open, as the viewer
opens the file): 541 real FITS files and 2,142 walks from the 10P/Tempel set and three APP composites.
- 2,138 walks (99.8 percent) proved exact. That covers every light, bias, dark, dark-flat and flat frame,
  every master and the composites.
- The four that took walk order were drizzle weight sidecars: values from 0.5 up to a total of 2.8e9,
  2^0.4 to 2^2.4 past the bound.
- **The bound is not decoration.** With it switched off, the band sum differed from the walk-order sum in
  the first walk of every test image carrying tiny values. A reordered sum really does change the double
  on such data, which is what #490 was right to refuse.

**The luminance plane** (`Image.BuildLumaPlane`) is built four pixels a lane, in parallel chunks.
- A pixel's luminance is its own business, so the plane is the loop's, bit for bit.
- The minimum is order-free except for the sign of a zero, because the loop kept the first of equal values.
  So a zero minimum is taken as the first zero in walk order. Without that step, a zero at index 20000
  won the lane reduction over one at index 5.
- The plane's bins are walked in bands: they keep no sum, so they need no bound.

| | before #631 | after #631 | now |
|---|---|---|---|
| whole open (`OpenAsync`, hot), mono sub | 204.7 ms | 93.0 ms | **58.1 ms** |
| whole open, OSC sub | 323.0 ms | 90.9 ms | **71.0 ms** |
| whole open, float master | 239.6 ms | 90.2 ms | **70.0 ms** |
| adopt step, mono / OSC / master | 174 / 317 / 209 ms | 46.5 / 47.3 / 48.0 ms | **19.7 / 27.9 / 18.7 ms** |

Per stage:
- **The mono sub's fused walk:** 38 to 8.7 ms.
- **The master's luminance statistic:** 30 to 4.2 ms.
- **`StatsPathBenchmarks`, "document open stats", 3008 x 3008 x 3:** 44.8 ms for the two collectors, 12.3
  after #631, 6.6 now.

**What is left of an adopt step** is mostly the rescale to [0, 1], about 6 to 8 ms on a 16-bit sub. It is
already vectorised (`TensorPrimitives.Multiply`), so only parallel chunks would move it, and it is a shared
in-place mutator the stacking path uses too.

**Found doing it.** A drizzle `_autocrop.rejection.fits` written on 2026-08-25 does not open in the viewer.
Its header says `DATAMAX = 1` and "rejection-fraction map [0, 1]" over samples that are weights (33 and 67),
so every sample lies past the histogram and there is no MAD. This is not new. What #631 had made worse was
the message, "One or more errors occurred", which `ParallelFor.Run` has put back to the reason.

### The two things that will actually bite

**`IPreviewSource.GetChannelData` returns `ReadOnlySpan<float>`.** That is the API decision, and it
has four implementers (`AstroImageDocument`, `LiveFramePreviewSource`, `SerPreviewSource`,
`LiveStackPreviewSource`). Three of them are live/streaming sources whose frames are genuinely float
already, so a blanket change would cost them a conversion to save nothing. The shape that fits is a
sibling member describing the *native* samples (depth + span) with the float accessor kept for
sources that have floats natively -- not a replacement.

**FITS is the case M3 does NOT pay for, and that is worth stating up front.** A 32-bit float FITS is
already `R32Sfloat`, so there is nothing to narrow. A 16-bit integer FITS carries `BZERO`/`BSCALE` and
is signed, so its raw samples are *not* directly uploadable to `R16Unorm` without applying that
offset -- and applying it is what the float conversion currently does. So the clean win is 8-bit
display documents: TIFF, PNG, JPEG. Which is precisely the document that motivated this plan (a 5.7 MB
architectural drawing costing 2.5 GB), and precisely *not* the astronomical frames the app exists for.

That asymmetry is the honest summary of M3's value: **it makes the viewer good at documents it was
never designed for, and changes nothing for the ones it was.** Worth doing -- opening a big TIFF
should not cost 2.2 GB -- but it should be sized against that, not against the astro path.

### What the interactive toggles actually cost, and what 24 B/px is a figure FOR

The 24 B/px headline is a **3-plane** number, and the plan above reads as though 3-plane meant
"display document". It does not: **a stacked master is 3-plane float32** -- `master_<slug>.fits`, the
`_autocrop`, `_sharpened`, the EXR mirrors, the split-plate TIFFs. That is the entire output of the
stacking pipeline and the largest thing a user opens, and D3' does nothing for it (no 8-bit raster)
nor can D1' as scoped (nothing to rebuild the planes FROM). Per shape, host + device:

| document | host | raster | device | total | D3' moved it? |
|---|---|---|---|---|---|
| 3-plane float32 (master, float TIFF/EXR) | 12 | -- | 12 | **24** | no, nothing to narrow |
| 3-plane 16-bit int | 12 | -- | 12 | **24** | no, the gate is `Int8` |
| 1-plane Bayer float32 (raw sub) | 4 | -- | 4 | **8** | no |
| 1-plane 16-bit mono | 4 | -- | 4 | **8** | no |
| 1-plane float32 mono | 4 | -- | 4 | **8** | no |
| 8-bit RGB | 12 | 3 | 3 | 18 (was 24) | yes, -6 |
| 8-bit mono | 4 | 1 | 1 | 6 (was 8) | yes, -2 |

**The raw sub is already the cheapest thing the viewer holds**, because the mosaic uploads as ONE
texture and the shader demosaics; CPU-debayering it would be 3 planes plus 3 textures, i.e. 24. The
largest memory decision in this viewer was made by not CPU-debayering, and it dwarfs the rest of M3.

**What pins the float planes is not what the plan says.** It claims two load-time passes (stretch
stats, star detection). Reading the code, `UnstretchedImage` has six consumers and three are buttons:

| feature | reads | needs the planes? |
|---|---|---|
| stretch, boost, curves, HDR, WB, luma weighting | `ChannelStatistics`, cached in the ctor | no |
| star overlay, grid, WCS, object overlay | cached `Stars`, WCS | no |
| histogram panel | the same cached stats (raw bins only when `FrameCount > 1`) | no |
| channel select (C), debayer (D) | re-upload one channel | the SAMPLES, not necessarily the planes |
| cursor readout | `image[c, y, x]` for every channel, **per mouse move** | yes |
| Calibrate / SPCC / Enhance | background scan, star-masked medians, whole image | yes, on demand |

So the toggles are nearly free -- they run off cached histograms, not pixels -- and "demote the planes
to a load-time transient, then release" would break Calibrate and Enhance on every document. It also
partly answers D2's gate: star detection is one consumer of several, so making it depth-agnostic
cannot free the planes by itself.

**Two things shipped out of that reading, both independent of D1':**

- **Channel textures are now released when the view stops sampling them**
  (`VkFitsImagePipeline.ReleaseChannelTexturesFrom`, reached through the new
  `ImageRendererBase.ReleaseUnusedChannelTextures` seam). Nothing shrank them before: a channel
  texture is destroyed only when re-uploaded at a different geometry or format, so pressing C on a
  3-plane master held two full-size textures for a view that samples one, and stepping from a master
  to a mono sub in the same folder held them across documents -- invisible to the GC and to working
  set. Measured on a real driver: 3,170,304 B -> 1,056,896 B (0.333) for a 512x512 3-plane image
  dropping to one sampled slot, with channel 0 reading back unchanged. **The count passed is SLOTS
  FILLED, not `ChannelTextureCount`** -- raw Bayer sets that uniform to 3 while uploading one mosaic,
  so passing it would strand two textures on exactly the path that needs one.
- **The cursor readout follows the channel view.** `ChannelView.DisplayedSourceChannel` is now the one
  mapping, shared by the upload and the readout -- they must agree about what is on screen and did
  not. A single-channel view reads one plane instead of all of them and labels it `R:`/`G:`/`B:`;
  reporting three values while the display shows one channel named two channels the user could not
  see. Mono keeps the neutral `Val:`.

**What is left for a master, ranked.** Releasing the two unused PLANES as well (16 -> 8 B/px in a
single-channel view) is possible but makes every C press a strided re-read from disk -- sub-second for
an ASI533 drizzle, seconds for a multi-GB mosaic -- so it needs measuring, not assuming. Beyond that,
the mechanism a master wants already exists: `EnhanceRevertPolicy` (`PlaneResidencyPolicy` since 2027-01-01) decides whether a large image is
worth holding at all (128 MB budget) and resolves to `Reload` when it is not. Generalising that from
the pre-enhance document to the live document's planes would put a master at 12 B/px instead of 24,
with Calibrate/SPCC/Enhance re-reading the file. **The readout is the prerequisite either way**: while
it needs `image[c, y, x]` per mouse move, nothing can release the planes. And note why it must be
release-and-RELOAD rather than D3's retain-and-upload: FITS is big-endian, so a master's on-disk bytes
are neither uploadable nor usable as host planes without a swap. The file can be the source, not the
raster.

### D1' measured, and the answer is not the one the plan expected

D1' was designed and then deliberately gated: "decide D1' against measurements taken with D3' in
place". Those measurements now exist, on a 4096x4096 float32 mono master (64 MB, 16.8 MP), warm,
via `FrameStepCostProbe`:

| operation | warm |
|---|---|
| plane re-read, our writer (DATAMIN/MAX stated, so no min/max traversal) | **14.1 ms** |
| plane re-read, third-party frame (traversal runs) | 25.0 ms |
| `Statistics` x1 | 213.6 ms |
| full `OpenAsync` | 407 ms |

**The reload is cheap: ~0.22 ms/MB.** A channel toggle that re-read one plane would cost ~14-25 ms,
which is imperceptible on a keypress -- so the plan's worry about "every C press a strided re-read"
is answered for anything master-sized. It also confirms the other half of that worry: 0.22 ms/MB
puts a 1 GB mosaic at ~3.5 s, so the policy has to be size-aware rather than unconditional, which is
the shape `EnhanceRevertPolicy` already has (a budget, resolving to Retained or Reload).

Note which number is NOT in the reload path: `Statistics` at 213 ms dwarfs the read, and it is
cached in the document constructor. A reload that only wants pixels skips it. Any future measurement
here must be of the READ, not of `OpenAsync`, or it will overstate the cost by 20x and kill the idea
on false evidence.

**The blocker is smaller than it first looks, and the first reading of it here was wrong.**
`Channel` is `record struct Channel(float[,] Data, ...)`, so a CHANNEL's dimensions do come from its
array -- which reads like "release the planes and every geometry query breaks". It does not:
`Image.Width`, `Height` and `ChannelCount` are **captured into auto-properties at construction**
(`public int Width { get; } = ValidateSameShape(channels)[0].Width;`), not computed per access. So
geometry, metadata, the cached stats and the cached stars all survive the planes being emptied, and
`Image` needs no new home for them.

What is actually left to decide is the **contract of `GetChannelSpan` when the planes are gone**, and
that is a genuine API question rather than a refactor. Three options, none free: return an empty span
(every existing caller silently reads nothing -- the worst kind of wrong), throw (honest, but turns a
memory policy into a crash for any caller that has not been taught about it), or restore lazily inside
the getter (safe for callers, but hides tens of milliseconds of work behind a property read, which is
the shape this codebase already refuses elsewhere). The answer is probably an explicit
`EnsurePlanes()` that callers must reach for, with `GetChannelSpan` throwing -- but that means
auditing every caller, which is the real cost of D1' and was not visible from the memory table.

**Two routes, and they are not equally attractive:**

- **Raster-backed release (cheap, narrow).** Where a source raster covers every channel (D3'), the
  float planes are pure duplication -- the raster holds the same information at 1 B/px and can
  regenerate them in memory with NO disk I/O. That is D1's 6 B/px steady state exactly, and it is why
  D3' was recommended first. It applies only to documents whose source was 8-bit.
- **Reload-backed release (general, needs the restructure).** Works for any re-readable file, at the
  measured 0.22 ms/MB, and covers the float masters that actually matter. Needs the ownership change
  above.

**And the readout is still the prerequisite, for a reason narrower than before.** Earlier work this
cycle made the cursor readout read ONE plane instead of all three, and gated it to the image pane, so
the requirement fell from "all planes resident" to "the displayed plane resident". That is enough for
a single-channel view (12 -> 4 B/px host on a 3-plane master) and NOT enough for the composite view,
which displays all three -- and composite is the common case for a stacked master. Serving a readout
without any plane resident needs a random-access tile cache over the file (read a tile around the
cursor, cache it, so moving within the tile is free), which is a new subsystem and format-limited:
straightforward for uncompressed FITS, not available for `.fz`, TIFF or CR2.

**Recommendation:** take the raster-backed release first -- it is bounded, needs no I/O and no tile
cache, and it lands D1's headline number for the documents it covers. Treat the ownership restructure
as its own change, justified by the reload measurement rather than by the memory table alone, and do
not start it while the readout still needs a resident plane in composite view.

### Recommendation

Ship **D3'** first (retain the raster + upload it directly: self-contained, no `IPreviewSource`
change, net -6 B/px), then decide D1' against measurements taken with it in place. Do not start D2
until star detection has been shown to be the thing holding the floats resident -- that is still an
assumption above, not a measurement, and the whole reason this section exists is that the last two
attempts to reason about this file's memory were both wrong until something deterministic was
measured.

**The `BitDepth` prerequisite above is done and is the order to keep**: it was found by instrumenting
the open path for D3', it inverts what "slow open" meant, and shipping D3' on top of the conflation
would have made a correctness bug harder to see rather than easier.

### What D1' cost once it shipped, and which change the cost belonged to

D1' is in (`Image.TryEvictFloatPlanes`, raster-backed, with `GetChannelSpan` restoring lazily rather
than throwing -- the third option above, chosen because auditing every caller was the cost that made
the honest one expensive). `WarpBenchmarks` prices it on the bilinear resample loops, the only place
in the library that touches a plane per DESTINATION PIXEL: 12.6M samples for a 2048-square colour
pass. The full table lives in that file's header; what belongs here is which change the cost was.

**D1' itself cost nothing.** As shipped it was one predicted-not-taken bool check ahead of the same
field read the pre-D1' code already did, and seven of the eight measured cases land within **1.3%**
of pre-D1'. The **+8.7% to +20.3%** band belongs to the *follow-up* that made residency observable
from two threads by DERIVING it from the plane array instead of keeping a flag beside it -- a second
72-byte `Channel` copy plus a dependent `.Data` load, 12.6M times. That fix is not
negotiable (the tear a flag permits is in the array, so `volatile` would not have bought it), and the
thing that pays for it is `Image.ResidentPlanes()`: resolve residency ONCE per operation, hand the
loop plain `float[,]`, back to parity under AOT.

**The first reading of this got the attribution wrong**, billing the whole band to D1', because it
compared two builds that differed by two changes. It took a four-column ablation to separate them.
That generalises past this plan and is recorded as a rule in
[frame-lifecycle.md](frame-lifecycle.md), which takes its per-frame-never-per-sample budget from
this same measurement: **a before/after pair spanning two commits is a band, not an attribution.**

**Verification must be allocation- and device-memory-based, never working set.** Established the hard
way in M2: run-to-run variance on this document exceeds 1,200 MB, which is larger than anything M3
would deliver. `GC.GetAllocatedBytesForCurrentThread` for the CPU half; the pipeline's own image
sizes (the `StagingBufferSize` pattern) for the device half.

### Do the planes stay evicted after the real load? Measured (D2's gate)

`DocumentResidencyTests` opens an 8-bit RGB TIFF with planted stars through `AstroImageDocument.OpenAsync`
and runs what `ViewerController.StartStarDetection` runs, in order, asserting `Image.PlanesResident` after
each step. The answer was **no, and star detection is what held them**:

- **Before the fix** the constructor's eviction held only until `DetectStarsAsync`. `FindStarsAsync` and the
  star-masked background and median passes read the planes, `Image.Planes` publishes what it rebuilds
  (`RestorePlanesFromRaster` compare-exchanges into the field), and the document sat at 12 B/px
  of planes beside its raster and texture for the rest of its life. The 6 B/px steady state D1' promised
  was never reached through the real load; the earlier proof (a `WeakReference` after the stats pass)
  covered the constructor alone.
- **Fix**: `AstroImageDocument.DetectStarsAsync` evicts once its own readers are done. The document owns it,
  so no host has to remember. It declines for a document with no raster, so a float master is untouched.
- **`LightGrading.Grade` restores nothing**; it needs no eviction of its own.
- **A cursor readout and a channel toggle (`C`) restore nothing either**: the toggle is view state, and the
  readout is served from the retained raster. Pinned, not assumed.

**What this means for D2.** The gate asked whether star detection is what holds the planes resident, and it
is, but only as a transient: with the re-eviction the planes exist for the duration of detection and the
passes behind it, then go. D2 would therefore remove a 18 B/px **peak** that lasts seconds on a background
task, not the steady state, which now holds. D2 stays unstarted: its value is the peak alone, and it costs a
depth-agnostic detector and the parity work that goes with it. Reopen it only if a measured peak, not the
steady state, is what runs a machine out of memory.

### The readout without planes: a tile cache over the file (#368)

The prerequisite named above for a reload-backed release, removed. Nothing evicts a float master yet; this
makes the cursor readout ready for it.

**Every reader of a sample at the cursor, and which need a plane:**

| reader | what it reads | needs a resident plane? |
|---|---|---|
| `ViewerActions.ReadPixel` (via `UpdateCursorInfo` / `UpdateCursorFromScreenPosition`), per mouse move | `IPreviewSource.SampleAt(c, x, y)`, one channel (`ChannelView.DisplayedSourceChannel`) or all | **no longer**: the seam below |
| `ImageRendererBase` upload (around the channel upload) | `GetChannelData(DisplayedSourceChannel ?? 0)`, the whole plane | yes, but on a view change, not per move (a reload-backed release restores for it) |
| `AnnotatedRasterExport` (composite test and the per-pixel sampling) | the image, once per export | yes, on demand |
| `ViewerController` (`DisplayedSourceChannel` at the save and star-split paths) | whole image, on a button | yes, on demand |

So the per-move reader was the one blocker, and it already went through one method, `IPreviewSource.SampleAt`,
which `AstroImageDocument` answered from its 8-bit raster or from `image[c, y, x]`. **That is the seam**; the
interface is unchanged and the live sources (`LiveStackPreviewSource`, `SerPreviewSource`, a camera frame)
are untouched.

**Design.** `FitsReadoutTiles` (`TianWen.Lib/Imaging`) serves one sample from the FILE through a cache of 64 x 64
tiles. `AstroImageDocument.OpenAsync` attaches one to a FITS document (`ReadoutTiles`); `SampleAt` answers from
the raster when there is one, else from a resident plane (free), else from the tile cache, and only when the
tile source declines (gzip, CR2, a TIFF the readout cannot lay out such as CMYK, a TIFF segment over 4 MB, BITPIX 64, a changed file, a position outside the image) from the
restoring indexer, as before.

- **Bit for bit.** A sample is `(float)BSCALE * stored + (float)BZERO` in single precision, multiplied then added
  (a float file with no scaling copied as its bits, which keeps a payload NaN and a negative zero), as
  `FitsReader.ReadPlane` converts it, then multiplied by `1 / UnitScaleDivisor` as `ScaleFloatValuesToUnitInPlace`
  multiplies a plane. The factor is read off the raw image BEFORE the adoption spends it (`OpenFitsAsync`), and the
  source is attached only when no interior hole was filled (`InteriorHolesFilled == 0`: the file still holds the NaN
  the plane no longer does). `FitsReader` has no region read and `BigEndianSamples` is internal to FITS.Lib, so
  the tile decode is a scalar copy of the same expression, pinned against it rather than trusted.
- **Opened per miss, never held.** A document showing a live stack's master must not stop its writer replacing it.
  Length and write time are checked on every miss; a changed file makes the source stale for good and the caller
  falls back to the planes it holds, never quoting a different file's pixels.
- **The tile read is bounded, not asynchronous.** A miss is at most 64 positional reads of at most 256 bytes
  through one handle, and a 16 KB tile; the cache holds 64 tiles (about 1 MB) and empties when full. Asynchronous
  with a "not yet" answer was rejected: the readout would show nothing until a second mouse move, and a redraw
  channel for it would be a new subsystem. If a cold network drive makes a miss visible, it is the next step.
- **Test seam.** `ReadoutPrefersFile` (internal) answers from the file while planes are resident, the only way to
  exercise it before a float master's planes can be released.

**Measured** (allocation-based, never working set; `ReadoutTileTests`): a read inside a cached tile allocates
**0 bytes** over 10,000 reads; a miss allocates its 16 KB tile plus a handle, under 20 KB against a 42 KB
plane for the test's 150 x 70 image and megabytes for a master; every tile of every channel is read exactly once
however often it is visited; and `moving inside a tile reads nothing new` is asserted on the read counter.
Parity is asserted over **every sample** of BITPIX 8, 16, 32 and -32, unscaled, unsigned (BZERO 32768) and
scaled (BZERO -3.25, BSCALE 0.5), mono and three planes, with partial tiles on both axes, against
`image[c, y, x]` after the importer's scaling; and through the document and the host's own pointer path
(`ViewerCursorReadoutTests`, `ViewerE2ETests`) in composite and single-channel views.

**What this does not do.** It does not release a float master's planes: that is still the ownership restructure
(`GetChannelSpan`'s contract) and the policy's generalisation above. And the formats the tile reader
does not serve (gzip, CR2) keep reading the planes and still pin them.

### The reload-backed release: a float master drops its planes after load (#368)

The change the sections above deferred, now that the readout needs no plane. A FITS master whose float footprint is over
`PlaneResidencyPolicy.BudgetBytes` (128 MB, the one budget: `PlaneResidencyPolicy.Decide`, never a second constant)
and that the readout tiles serve (a plain FITS, no interior hole filled) releases its planes at the end of
`AstroImageDocument.DetectStarsAsync`, once its load-time readers are done, and nothing but a file read gives them back.

**The contract, chosen from the three options `GetChannelSpan` was offered.** A file-backed eviction is a SEPARATE state from a
raster-backed one (`Image.TryEvictForReload`, `PlanesNeedReload`; its plane stub is a distinct reference, so the kind is read off
the one array and never kept in a flag beside it). A raster-backed image rebuilds itself in memory on a read, as before. A
file-backed one has nothing to rebuild from, so **a read of it THROWS** (`InvalidOperationException`, from the cold half of the
`Planes` accessor, so the resident hot path is unchanged): never an empty span, and never a disk read hidden in a property
getter, on whichever thread asked. Restoring is explicit and asynchronous, `AstroImageDocument.EnsurePlanesAsync`, which runs
`Image.TryReloadPlanes` through the document's readout source (the same reader and the same scaling to [0, 1] as the open, so the planes are bit-identical)
off the caller's thread behind a gate: six callers read the file once. It refuses a file whose length or write time is not the
one it was opened with, so a master a live stack replaced is never quoted under the old statistics.

**The readout source is per format (#1856).** The document holds an `IReadoutTileSource` (`TianWen.Lib/Imaging`), opened by the one
dispatching `ReadoutTileSources.TryOpen(path, unitScale, out source)`, which answers false for a format no source serves (gzip,
CR2 today). `ReadoutTileSourceBase` holds what every format shares, the bounded 64 x 64 tile cache and the
length/write-time staleness check; a format adds a subclass (`TryReadTile`, and `TryReadImage`, the whole-file read the reload goes
through) and one line in `TryOpen`. `FitsReadoutTiles` is the plain-FITS source, its reload reading through `TryReadFitsFile`.
**`.fz` is served too (#1856).** `FpackReadoutTiles` opens a file whose first image HDU is a `CompressedImageHDU` of BITPIX 8, 16,
32 or -32 with two or three axes (matched on `.fz` alone, FITS.Lib 6.4's `CompressedImageData.TileCount` / `GetTileRectangle` /
`ReadTile<T>`). Open reads headers and the tile geometry only; a miss decodes the stored tiles intersecting the 64 x 64 block (fpack's
default tile is one row, so 64 per block and channel), opening the file for the miss and closing it after, and converts as the full
import does. **The miss opens the file with the 64 KB header read-ahead (`OpenFitsHeader`), never the frame-sized one**: a
`BufferedFile` refills its buffer on every seek, and at 2 MB a block miss cost 111 to 285 ms per channel against 11 to 30 ms at
64 KB (measured). The intersecting tiles are indexed from `TileDimensions` (row-major, x fastest), not found by scanning every
`TileCount` rectangle. The multi-block integer `.fz` fixture is deferred to #1860. Conversion is
(`bscale * stored + bzero`, a float with no scaling as it is, then the `unitScale` multiply). The reload reads the file
back through `TryReadFitsFile`, bit-identical. FITS.Lib cannot write a compressed file, so `FpackReadoutTileTests` pins the readout
against the embedded `tilecompressed.fz` (quantized float, 3 x 24 x 32, one block per channel), not a larger multi-block one.
**TIFF is served and released too (#1853).** `TiffReadoutTiles` opens page 0 of a classic `.tif` / `.tiff` (RGB, MinIsBlack or
MinIsWhite; 8 or 16-bit unsigned, 32-bit float; stripped or tiled, chunky or planar, every codec SharpAstro.Tiff reads) and reads the
strips or tiles under a readout block through its on-demand segment read, converting with the importer's own code. The reload reads
the file back through `TryReadTiff`, bit-identical. `AstroImageDocument.OpenImageFileAsync` attaches it and stamps the file only for a
document that is NOT raster-backed (an 8-bit TIFF keeps the cheaper raster eviction); a TIFF the source declines (CMYK, which the
whole-page read rebuilds as RGB) keeps its planes. **A segment is capped at 4 MB** (`TiffReadoutTiles.MaxSegmentBytes`): a segment is decoded whole for every 64 x 64 block under the readout, and a whole-page Deflate strip measured 4.0 s and 805 MB per new block on a 6000 x 4000 RGB file, so a TIFF with a larger segment is declined and keeps its planes. TianWen's own writers stay under it with bounded strips (`Image.FloatTiffRowsPerStrip`, about 1 MB); older TianWen exports and third-party TIFFs with huge strips keep their planes. **Gzip and CR2 stay plane-backed, deliberately (the owner's decision, #1853):**
neither can be read at an offset (a gzip stream cannot seek; a CR2's raw is one compressed stream).

**Who awaits it** (every reader of `UnstretchedImage` pixels in `UI.Abstractions`, grepped): Calibrate
(`ComputeColorCalibrationAsync`), SPCC (`ComputeSpccColorCalibrationAsync`), Enhance (`EnhanceActions.EnhanceAsync`), export
(`WriteDisplayedRasterAsync`, `AnnotatedRasterExport.WriteAsync`), auto-crop, the planetary look, a planetary master's sharpening
layer, the Auto white balance button, and **the texture upload**, which is the render thread's: `UploadDocumentTextures` starts
the reload on the pool, keeps `NeedsTextureUpdate`, shows "Reading pixels..." and uploads the frame after the planes are back (so
a channel toggle on a released master is a read of the file, off the render thread, then an upload). Left alone because they read
no plane: stretch statistics, the star overlay, the histogram panel (raw bins only for a multi-frame source), `DisplayCarry`'s
shape comparison, `EnhanceChoices` (capabilities from metadata). `LightGrading.Grade` is synchronous, so it runs inside the
detection through `DetectStarsAsync(whileResident:)`, before the release. The lazy planetary stretch is taken just before it, as
it is the one reader the render thread could otherwise reach.

**Pinned by** `ReloadBackedReleaseTests`: over and under budget, an in-memory document (no file, so the budget yields), the loud
failure (indexer, `GetChannelSpan` and `GetChannelData` throw and restore nothing, no reload counted), the readout answering from
the tiles with no reload, every restored sample bit-identical to a resident open, one read for six concurrent callers, a changed
file refused, a displayed PNG byte-identical to a resident document's, Calibrate returning the resident answer, and a channel
toggle through `ViewerE2E` reading the file once and then uploading.

**Settled.** Planes are not released again when an on-demand consumer is done with them: a Calibrate or a toggle
puts a released master back at 12 B/px until an open over the total budget releases it, least recently used first (#1852, PR #1857, the owner's answer of 2026-10-27). A gzip or CR2 master cannot be read at an offset, so it is
never released (#1853 serves TIFF and `.fz`; those two stay by design). 16-bit retention (#748) stays gated behind this.

### A total budget across open documents, a pin, and the release order (#368 follow-up)

The per-document budget above never fires for the common case of many ordinary masters open at once: ten 95 MB masters are each
under 128 MB and together hold a gigabyte. So **`DocumentCache`, the one place that knows every open document, holds a TOTAL
budget** (`DocumentCache.TotalBudgetBytes`, three times `PlaneResidencyPolicy.BudgetBytes`; a number, never an OS memory
signal, so identical input behaves identically). It is checked when a document opens (`DocumentCache.Admit`): the planes
resident across every live document, the new one included, are summed (`AstroImageDocument.ResidentPlaneBytes`), and while the sum
is over, the **least recently used** document the file can give back goes first (`LastUsedTick`, advanced by `Touch()` on every
cache hit and every `EnsurePlanesAsync`), by `AstroImageDocument.TryReleaseForBudget`. The document being opened is never a
candidate. Which documents can be read back is the one rule as before: a plain FITS the readout tiles serve with the file
unchanged (`CanReadBack`); an in-memory frame, a crop, an 8-bit raster-backed document (it rebuilds in memory) and a TIFF, `.fz` or
CR2 are skipped, so a budget the open documents cannot meet is simply exceeded rather than broken.

**`EnsurePlanesAsync` returns a `PlanesPin`**, and every on-demand consumer holds it for as long as it reads (`using var pin`):
Calibrate, SPCC, Enhance, both exports, auto-crop, the planetary look and its master layer, the Auto white balance button, star
detection, and the texture upload (the reload's pin is held across the gap to the render frame and dropped when the upload has
read the planes, `ImageRendererBase.PlaneReader`). A release skips a document with a pin outstanding, and the per-document release
after load skips one too. The pin and the release meet at the document's reload gate: a release only looks while it holds the gate
(and gives up rather than wait), and a pin is counted under the same gate, so a pin taken during a release either lands before it
looks or finds the planes gone and reads them back. The throw on a read of released planes stays as the backstop for a consumer
that forgot to hold one.

A released document keeps its GPU texture and its readout tiles; the next consumer reads the file once (`PlaneReloads`), however
many callers wait. **Pinned by** `ViewerMemoryReleaseTests` (CPU only): opening under the budget releases nothing, the least
recently used goes first, a pinned document is never released (and a double dispose lets go once), the next consumer reads the file
exactly once and gets the same samples, and an in-memory frame or a crop is never released. **Not done, by decision:** releasing again when a
consumer goes idle rather than at an open (the owner's answer on #1852, 2026-10-27). TIFF and `.fz` are released and read back too (#1853, above); CR2 and gzip stay plane-backed.

### A document off the screen holds no planes at all (2027-01-01, #833)

The owner: *"paramount is that we dont keep too many copies of the same image data around"*. The two budgets above are for pictures on show or
about to be. The original behind an enhance is neither, and it was held for the button that turns Enhance off, up to 128 MB.

- **`AstroImageDocument.LetPlanesGo` gives the planes back whatever the picture's size**, by the raster where one is kept, else by the file. The
  viewer calls it for what an enhance replaced and for a comparison's left half once the card has it
  ([before-after-slider.md](before-after-slider.md#policy-pixels-only-while-somebody-compares)). A pin still wins: the planes then go when the last one
  does. They go on a thread of the pool, because the planetary stretch is taken from them first, two percentiles over every pixel.
- **Every document opened from a file can be read back now** (`_reloadStamp`, `ReadAgain`): off the screen no readout needs tiles, so a drizzled
  master with filled holes, a CR2 or a PNG is read by the routine that opened it, and the holes are filled the same way again. On the screen the
  rule stays as it was: only what the readout tiles serve (`CanReadBack`), and a change of channel keeps what it read (#1852).
- **A document met again is read before it is swapped in**, in the load's own task: until its upload the picture before it was drawn by the new one's
  statistics for a moment. One whose file was written anew meanwhile is a miss of the cache (`HasLostItsPixels`), not a document that can never be shown.
- **An enhance's starless plate is not held**: it is the picture less its stars (`StarSplit.StarlessPlane`), one rounding away from the plate the
  recombine added.

Pinned by `ReloadBackedReleaseTests.ADocumentOffTheScreenGivesItsPlanesBackAndGetsTheSameOnesAgain` (each kind of file, sample for sample) and
`ViewerBeforeAfterTests` (the copies counted).

## Phasing

| Phase | Items | Rationale |
|-------|-------|-----------|
| A | **DONE** -- M1 | Self-contained, one repo, no API design. Fixes the cost that persists across documents -- the one a user experiences as "it got slow after I opened that file". |
| B | **DONE** -- M2 in `Codecs` (3.11) | A new public API on `SharpAstro.Tiff` plus a release. Second, so A has shipped by the time the pin moves. |
| C | **CODE DONE**, pin held until 3.11 publishes -- M2 in `tianwen` | Follows B's release; the codec family floats per minor, so the pin edit is one line. |
| D | **D3' DONE** (measured -6.05 B/px RGB, -2.02 mono); **D1' SHIPPED for raster-backed documents** (an 8-bit document releases its float planes after the stats pass: 18 -> 6 B/px, proven reclaimable by a WeakReference); **reload-backed release SHIPPED for plain FITS masters over the 128 MB budget** (`PlaneResidencyPolicy.Decide`; planes released after load, read back through `AstroImageDocument.EnsurePlanesAsync`, a read of a released image throws; remainder #1852; `.fz` and TIFF masters too, #1853), D2 designed -- M3 above | D3' shipped first as recommended: device-only, no API change. D1' demotes the float planes to a transient and is the next decision, to be taken against measurements with D3' in place. **Measured through the real load: star detection DID leave the planes resident, and `DetectStarsAsync` now re-evicts, so the 6 B/px steady state holds** (`DocumentResidencyTests`; the cursor readout, channel toggle and `LightGrading.Grade` restore nothing). D2 (depth-agnostic star detection) would now only lower a transient peak, so it stays unstarted unless a measured peak asks for it. 16-bit retention is gated behind D1' too: the same arithmetic gives net 0 while the float planes stay resident. |

## Verification

**Measure, do not reason.** All three are invisible to a functional test -- the picture is identical
either way, which is exactly why none of this was noticed.

- **M1** -- DONE. The A/B above (same document, trim on vs off) is the measurement: 549 MB. Done that
  way rather than "open, close, open a small FITS" because with the trim in place the buffer is
  already gone by the end of the first load, so the small-FITS step has nothing left to reveal; the
  comparison has to be against a build without the trim. Headless assertions as planned, via the now
  public `StagingBufferSize`.
- **M2**: peak working set during the load of the same file, before and after; expect ~354 MiB lower.
  A unit test asserts the shape rather than the bytes: the decode-into path must produce a
  byte-identical `Image` to `Read`-then-convert for a predictor file, a `MinIsWhite` file and a CMYK
  file -- the three cases that post-process whole planes.
- **M3**: NOT a working-set comparison -- M2 established that run-to-run variance on this document
  exceeds 1,200 MB, which is larger than anything M3 delivers. `GC.GetAllocatedBytesForCurrentThread`
  for the CPU half, the pipeline's own image sizes (the `StagingBufferSize` pattern) for the device
  half. Plus a pixel-identity check that an 8-bit document renders byte-identically through the
  `R8Unorm` path and the float path. If it does not, the sampler normalisation and
  `Image.StretchValue`'s normalisation have diverged, which is a real bug and not a tolerance to
  widen.
