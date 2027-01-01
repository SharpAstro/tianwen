# Image Pipeline & Buffer Lifecycle

> Image pipeline + buffer-lifecycle deep-dive (moved out of the top-level README). See also the stretch-pipeline notes in CLAUDE.md.

The image pipeline manages `float[,]` pixel data from camera capture through star detection, FITS writing, and GPU display, with zero-copy buffer reuse and GPU-side debayer/stretch to minimize allocations.

## Types

| Type | Kind | Purpose |
|------|------|---------|
| `float[,]` | Raw array | Pixel data in H×W layout. The actual memory being managed. |
| `Channel` | `readonly record struct` | Typed view over a `float[,]` with `Filter`, `MinValue`, `MaxValue`, `Index`, and an optional internal `Buffer` (the ref-counted owner travels WITH the channel). Zero overhead. Returned by `ICameraDriver.ImageData`. `MinValue`/`MaxValue` are rescanned from the actual pixel data on every capture; they are the observed extent of *this* frame, not the sensor's fixed ADC capacity. |
| `ChannelBuffer` | `sealed class` (internal) | Ref-counted owner of a `float[,]`. When refcount reaches zero, `onRelease` fires → camera recycles the buffer. |
| `Image` | `partial class` | Wraps `ImmutableArray<Channel>` + `ImageMeta` (primary ctor; a legacy `float[][,]` overload stamps image-wide min/max on every channel). Image-wide `MaxValue`/`MinValue` are the derived extrema across channels; per-channel values via `GetChannel`. The ctor harvests each channel's `Buffer`; call `Release()` when done. Used by star detection, FITS write, plate solve. |
| `ImageMeta.SensorFullScaleAdu` | `float?` | The saturation level of the pixel data, in the SAME units as the data; distinct from `Image.MaxValue` above. Populated from `ICameraDriver.MaxADU` at the `GetImageAsync` choke point (live captures) or a FITS `SATURATE` card (read AND written, round-trips). The vendor SDK hands TianWen NATIVE-scale values (16383 for the 14-bit ASI533MC Pro) and TianWen does not left-shift on capture, so `DALCameraDriver.MaxADU` reports the native ADC full-scale (`AdcResolution`); N.I.N.A. files span the full 16-bit container only because N.I.N.A. multiplies on recording. `Image.UnitScaleDivisor` (single source of truth, shared by `ScaleFloatValuesToUnit(InPlace)` + TIFF export) prefers this over `MaxValue` (clamped to never go below the observed peak), so an under-exposed live capture lands below 1.0 instead of always stretching its own peak to exactly 1.0; rescales with the pixels through every rescale (`Image.RescaleMeta`). Null → observed-peak fallback. |

## Data Flow (Live Session)

One copy in the entire live path: `memcpy` into the Vulkan staging buffer. Everything else is reference passing or zero-copy spans. No CPU debayer, no CPU normalization, no scratch arrays.

```mermaid
flowchart TD
    subgraph Camera["Camera Driver"]
        Free["_freeBuffers\n(ConcurrentBag&lt;float[,]&gt;)"]
        Render["Render(dest)\nraw ADU 0–65535"]
        CB["ChannelBuffer\n(refcount=1)"]
    end

    subgraph Session["Session.ImagingLoopAsync"]
        GIA["GetImageAsync()\n→ Image wraps float[,]"]
        LAST["_lastCapturedImages[i]\n(same Image ref)"]
        STARS["FindStarsAsync(ch:0)\nzero-copy span"]
        QUEUE["imageWriteQueue\n(for FITS write)"]
    end

    subgraph UI["UI Thread (each frame)"]
        POLL["LiveSessionState.PollSession()\nref copy"]
        QIMG["viewer.QueueImage(image)\nvolatile ref"]
        SPAN["GetChannelSpan(0)\nzero-copy span"]
    end

    subgraph GPU["Vulkan GPU"]
        STAGE["CopyToStaging()\n⚡ THE ONE COPY"]
        DMA["vkCmdCopyBufferToImage\n→ R32F texture"]
        DEBAYER["debayerBilinear()\nBayer → RGB per-pixel"]
        STRETCH["stretchChannel()\nnormalize + MTF stretch"]
        SCREEN["→ Framebuffer → Screen"]
    end

    subgraph FITS["FITS Write"]
        WRITE["WriteFitsFileAsync()\nreads same float[,]"]
        REL["image.Release()\nrefcount → 0"]
    end

    Free -->|"reuse or alloc"| Render
    Render --> CB
    CB -->|"ownership transfer"| GIA
    GIA -->|"same ref"| LAST
    GIA -->|"same ref"| QUEUE
    LAST --> STARS
    LAST -->|"Image ref"| POLL
    POLL --> QIMG
    QIMG --> SPAN
    SPAN -->|"ReadOnlySpan&lt;float&gt;"| STAGE
    STAGE --> DMA
    DMA --> DEBAYER
    DEBAYER --> STRETCH
    STRETCH --> SCREEN
    QUEUE --> WRITE
    WRITE --> REL
    REL -->|"onRelease → recycle"| Free

    style STAGE fill:#ff6,stroke:#333,color:#000
    style DEBAYER fill:#4af,stroke:#333,color:#000
    style Free fill:#4a4,stroke:#333,color:#fff
    style REL fill:#4a4,stroke:#333,color:#fff
```

## Buffer Lifecycle

1. **First exposure**: `_freeBuffers` is empty → `Render()` allocates a fresh `float[,]`.
2. **`StopExposureCore`**: Wraps the array in `ChannelBuffer(array, onRelease: bag.Add)` and stores it ON the `Channel` (`Channel.Buffer` init-prop) in `ImageData`; the buffer travels with its channel from here on.
3. **`GetImageAsync`**: The single typed hand-off; `new Image([channel], bitDepth, pedestal, meta)`; the `Image` constructor harvests the channel's `Buffer` ref (no `AddRef`, no attach-after-construct), then `ReleaseImageData()` clears camera state. Consequence for callers: `ImageData` reads null after `GetImageAsync`, if you need the raw `Channel`, read it *before* the call (this ordering trap cost a red sim test; see `AlpacaSimulatorTests.Camera_ExposesAndDownloadsViaImageBytes`). `FakeCameraDriver` deliberately keeps its `ImageData` but strips the (transferred) `Buffer` from it, so a second `GetImageAsync` re-wraps without double-harvesting the ref.
4. **Consumers**: Star detection, FITS write, and GPU upload all read the same `float[,]` via zero-copy spans. No debayer, no normalization on CPU.
5. **`image.Release()`**: Decrements `ChannelBuffer` refcount to zero → `onRelease` fires → `float[,]` goes into `_freeBuffers`.
6. **Next exposure**: `StopExposureCore` grabs a buffer from `_freeBuffers` via `TryTake()` and passes it as `dest` to `Render()` → **zero allocation**.

## How a plane is READ, and why the storage type is not the lever (2026-09-15)

The planes are `float[,]` and stay `float[,]`: `Channel.Data`, `ChannelBuffer`, `Image.FromChannel`
and `AlpacaImageBytes.DecodeChannel` are public with that type, four camera drivers recycle it
through their free-buffer bags, and FITS.Lib hands it back. The question whether to migrate them to
a flat `float[]` came up after the `BitMatrix` rework (which did exactly that for `ulong[,]`), and
was answered by measurement rather than by analogy.

**The microbenchmark** (3024 x 3025 plane, best of 9, one plane, three access shapes in three
spellings; the AOT columns are what ships). **Measured on both boxes, and the second is not a
re-run of the first**: the harness was re-derived from this description on the desktop rather than
copied, and every spelling of a shape walks the same pixels in the same order, so their checksums
agree exactly. A mismatch there would mean the variants were not comparable.

| shape / spelling | arm64 JIT | arm64 AOT | x64 JIT | x64 AOT |
|---|---|---|---|---|
| stream, `float[,]` `[y, x]` | 8.07 | 8.10 | 8.75 | 8.50 |
| stream, `float[]` `y * w + x` | 8.07 | 8.14 | 8.59 | 8.21 |
| stream, row slices of a span over the `float[,]` | 8.12 | 8.09 | 8.22 | 7.96 |
| 3x3 stencil, `float[,]` `[y, x]` | 28.14 | 28.68 | 33.49 | 27.48 |
| 3x3 stencil, `float[]` `y * w + x` | 19.19 | 19.35 | 25.50 | 18.20 |
| 3x3 stencil, row slices of a span over the `float[,]` | 16.53 | **11.75** | 19.83 | **13.05** |
| bilinear gather, `float[,]` `[y, x]` | 18.79 | 17.46 | 21.77 | 19.48 |
| bilinear gather, `float[]` `y * w + x` | 17.02 | 15.43 | 15.15 | 12.37 |
| bilinear gather, flat span over the `float[,]` | 16.43 | 14.72 | 13.66 | 11.32 |

arm64 is the Surface (win-arm64, 2026-09-15); x64 is the desktop (win-x64, 16 cores, 2026-09-15).
**Neither box is uniformly faster** under AOT: the desktop wins both gather rows that use a span or a
flat array (14.72 to 11.32, 15.43 to 12.37) and loses the stencil's span row (11.75 to 13.05). So the
absolute times are not a ranking of the two machines, and the thing that actually differs between
them is how much the SPELLING costs on each, which is the next bullet.

Three things follow, and they are the rules:

- **The storage type is not the lever, on either box.** A span over the EXISTING `float[,]`, sliced
  per row, beats a native flat `float[]` on the stencil under AOT (11.8 against 19.4 ms on arm64,
  13.1 against 18.2 on x64), because a bounded slice is what lets the compiler drop the per-element
  checks, where `y * w + x` on a 1D array still checks every load. It wins the gather on both too.
  Migrating `Channel.Data` would have made the loops slower than the idiom already in
  `Image.Arithmetic` / `Masks` / `Resize` / `Stretch`, at the price of a package break.
- **The `[y, x]` spelling is the cost and AOT widens it; HOW MUCH is per architecture, so quote the
  multiplier with a box attached.** A multi-dimensional index is a multiply and two bounds
  checks the compiler cannot lift. On a neighbourhood loop that is 2.4x on arm64 and 2.1x on x64, the
  one figure that travels. On a gather it does NOT travel: 15 percent on arm64 against **72 percent**
  on x64, nearly five times the penalty on the box that is not the Surface. A stream is unaffected on
  both (it is bound by the dependent add, not the address). AOT widens the gap on each: on x64 the
  stencil goes 1.69x under JIT to 2.11x under AOT.
- **Take the view once per operation, exactly as residency is resolved once.** `Image.ResidentPlanes`
  exists because a per-sample residency check cost +8.7 to +20.3 percent; a per-sample
  `MemoryMarshal.CreateReadOnlySpan(ref plane[0, 0], plane.Length)` is the same mistake one level
  down. `SubpixelValue` and `Lanczos3Value` therefore have span-plus-width overloads, the `float[,]`
  ones are wrappers for a caller sampling a handful of positions, and the warp loops take the view
  once per ROW (a span cannot be captured by the `Parallel.For` lambda; once per row is 1 / width of
  the per-sample cost). The row is the natural unit for a stencil too: MHC reads its five source rows
  as spans and runs the same kernels unclamped over the interior, with the clamped path kept for the
  two-pixel border.

**What it bought, measured with `PlaneAccessBenchmarks`, `DebayerBenchmarks` and `WarpBenchmarks`
before and after, same box, same day** (the baseline from a worktree at the benchmark commit, so the
edits could not leak into it):

| benchmark (win-arm64, JIT, Release) | size | before | after |
|---|---|---|---|
| `Lanczos3Value`, every pixel, single-threaded | 1024 sq | 164.0 ms | 120.8 ms |
| `Lanczos3Value` | 2048 sq | 518.7 ms | 470.2 ms |
| `GetLumaStretchStatsAsync` | 1024 sq | 8.36 ms | 4.01 ms |
| `GetLumaStretchStatsAsync` | 2048 sq | 26.7 ms | 14.2 ms |
| `SplitBayerChannels` + `MergeBayerChannels` | 1024 sq | 3.79 ms | 1.93 ms |
| `SplitBayerChannels` + `MergeBayerChannels` | 2048 sq | 12.3 ms | 9.73 ms |
| `Accumulate_Mono` (CONTROL: sampler through the `float[,]` wrapper) | 1024 / 2048 sq | 9.11 / 36.5 ms | 8.89 / 35.4 ms |
| `Accumulate_Color` (CONTROL) | 1024 / 2048 sq | 25.3 / 110.4 ms | 23.8 / 102.8 ms |
| MHC debayer, `Parallel.For`, real 3008 sq frame | 3008 sq | 27 to 85 ms (four runs) | 6.0 to 16 ms (three runs) |
| BilinearMono debayer (2x2 fold), same | 3008 sq | 3.0 to 10 ms | 3.5 to 4.2 ms |
| VNG debayer (CONTROL, untouched), same | 3008 sq | 73 to 141 ms | 41 to 74 ms |

Read the two halves differently. The single-threaded rows are default-job BenchmarkDotNet (15 or more
iterations) and the controls moved by 2 to 7 percent, within the spread `WarpBenchmarks` records, so the
changed rows are attributable: the luma statistic HALVED, and that is the per-sample residency check
removed (it went through the `Planes` accessor three times per pixel), not the index; Lanczos3 gained
26 percent at 1024 and 9 at 2048 ON ARM64 (see the x64 table below, where it is 6 and 5), so at the
larger plane the 36-tap gather is partly memory-bound and the address arithmetic was never all of it;
the CFA split/merge gained 49 and 21 percent the same way.

**The same three rows on the desktop (2026-09-15), from a worktree at the same benchmark commit**,
with `UseLocalSiblings` resolving true on both sides so only TianWen's own imaging code differed, and
with the baseline verified to carry no span overload and to still read `Planes[c].Data[y, x]` three
times per pixel:

| benchmark (win-x64, JIT, Release) | size | before | after | x64 gain | arm64 gain |
|---|---|---|---|---|---|
| `Lanczos3Value`, every pixel, single-threaded | 1024 sq | 232.3 ms | 218.2 ms | 6% | 26% |
| `Lanczos3Value` | 2048 sq | 922.5 ms | 877.9 ms | 5% | 9% |
| `GetLumaStretchStatsAsync` | 1024 sq | 10.96 ms | 5.67 ms | 48% | 52% |
| `GetLumaStretchStatsAsync` | 2048 sq | 42.78 ms | 22.74 ms | 47% | 47% |
| `SplitBayerChannels` + `MergeBayerChannels` | 1024 sq | 3.34 ms | 1.58 ms | 53% | 49% |
| `SplitBayerChannels` + `MergeBayerChannels` | 2048 sq | 13.50 ms | 7.32 ms | 46% | 21% |

Two of the three carry over and one does not. **The luma statistic halves on both boxes** (47 to 48
percent here, 47 to 52 there), which is the strongest support for the attribution above: it is the
per-sample residency check, and a residency check costs much the same anywhere because it is a branch
rather than an addressing mode. The CFA split and merge carries over too, and beats its arm64 figure
at 2048. **Lanczos3 is the row that does not travel**, 6 percent here against 26 at 1024. The gain is
real and outside the error bars (232.3 +/- 2.4 to 218.2 +/- 1.2), simply small. **Do not quote the 26
percent as the gain this change buys.**

**Why it is small here was measured rather than reasoned about, and the first answer written down was
wrong.** That answer was "the 36-tap gather is memory-bound on this box", which a bigger L1 and L2
argue against before any measurement does, and which the numbers refute outright. A decomposition of
the kernel into four variants (the shipped shape with `[sy, sx]`, the shipped shape with row spans,
the same with the weights hoisted out, and the twelve weights on their own) says:

| share of the Lanczos3 loop, x64 | 1024 sq (4 MB) | 2048 sq (16 MB) |
|---|---|---|
| the addressing, which is what this commit changed | 5.7% | 5.4% |
| the weight math, which nothing changed | 71.7% | 71.8% |

**Both shares are flat across a four-fold change in working set**, which is the opposite of what a
cache effect looks like, and the weights-only variant prices the same 72 percent on its own rather
than by subtracting two other measurements. So on x64 the loop is dominated by the twelve
`MathF.Sin` calls per destination pixel, and the addressing was only ever about a twentieth of it.
The Surface's own fall from 26 percent at 1024 to 9 at 2048 IS size-dependent and is still consistent
with a cache effect there; this box's flat 5 to 6 percent is a different situation with the same
symptom, and reading one as the other is what produced the wrong sentence.

**The 72 percent was reducible, and the lever was algebra rather than a table (SHIPPED,
`Image.Lanczos3Weights`).** The six taps of one axis sit at `t_i = f + 2 - i` for one fraction `f`, so
their sines are not six independent values: `sin(PI*t_i)` is `(-1)^i sin(PI*f)`, and `sin(PI*t_i/3)`
is one angle addition away from `sin` and `cos` of `PI*f/3`, whose per-tap coefficients are constants.
One axis therefore needs a `Math.Sin` and a `Math.SinCos` where the direct form made six `MathF.Sin`
calls. No approximation and no lookup table, so this is the same kernel rather than a cheaper one.

| `PlaneAccessBenchmarks.Lanczos3`, x64, JIT, Release | before | after |
|---|---|---|
| 1024 sq | 218.2 ms | **122.4 ms** (1.78x) |
| 2048 sq | 877.9 ms | **488.1 ms** (1.80x) |

Two things worth reading off that. It is **larger than the whole `[y, x]` pass bought on this box**,
by a factor of about twelve, which is what a decomposition is for: the 5 percent was measured and
optimised first because it was visible, and the 72 percent was not looked at until the shares were
priced. And it puts x64 at 122.4 ms where arm64's post-pass figure was 120.8, so a row that was 1.8x
apart between the two boxes is now level, which is itself a check that the win is the arithmetic and
not something local.

**It is also ten times NEARER the window than the form it replaced**, worst weight error 3.0e-8
against 2.9e-7 over 10,001 fractions, because it evaluates from the fraction instead of from a
float-rounded tap offset. `Lanczos3WeightTests` pins that as a DIRECTION (`TheIdentityIsNearer...`)
rather than a bound, so if a later edit turns the speed into a trade the test says so.

**Two traps found while proving it, both of which made the working version look wrong when it was not.**
The reduction has to be done in the tap offset's own arithmetic: `double t = f + 2 - i` with `f` a
float and int literals is FLOAT arithmetic that widens afterwards, so `fl(f + 2)` rounds by up to
half an ulp of 3, and a numerator taken from the exact fraction against a denominator taken from the
rounded offset reads as a 2.4e-3 weight error at the tap nearest the sample. The OLD kernel was immune
to this precisely because it used one rounded offset in both halves, where the error cancels, which is
also why it beat a careless "more exact" rewrite. And the comparison that settles it is against a
DOUBLE reference, never against the old form: judged against the old form a correct identity and a
wrong one are indistinguishable, since a disagreement does not say which side moved. The first two
diagnoses written down were both wrong for exactly that reason, and a reference settled it in one run.
That is why `Lanczos3WeightTests` compares against a reference it computes itself and keeps
`Image.Lanczos3` only as the definition to judge, not as the expected value.

**Not re-measured on x64**: the two `Accumulate_*` controls and all three debayer rows. The controls
are worth having and would make the x64 rows attributable the way the arm64 ones are; the debayer
rows are a `Parallel.For` whose UNTOUCHED control swung by a factor of two between runs of the same
binary, and a 16-core box will not make that quieter.

The debayer rows are a `Parallel.For` across every core judged by a `[ShortRunJob]`, and the
UNTOUCHED control swung by a factor of two between runs of the same binary (VNG 73 to 141 ms; AHD, also
untouched, read 338, 871 and 409 ms). Nothing finer than an order of magnitude can be read off them,
which is why they are ranges and not means. Two things can: **MHC is an order of magnitude faster**
(its worst after-reading, 16 ms, is under its best before-reading, 27 ms, and the typical pairing is
64 to 6 ms), which is what removing thirty clamped `float[,]` reads per pixel should buy; and **the 2x2
mono fold did not measurably change**, exactly as the stream row of the microbenchmark predicted for a
loop that touches each element about once. The fold's span spelling is kept for uniformity, not as a
win, and a future reader should not cite it as one. A parallel debayer wants the default job and a
quiet box before any single-digit-percent claim, the same rule `WarpBenchmarks` already states.

Loops still spelled `[y, x]` after this pass, by site count: `Stacking/CometModel.cs` (26),
`Stacking/ChunkedTwoPassStrategy.cs` (20), `Planetary/FrameSharpnessMap.cs` (10),
`Calibration/BadPixelAccumulator.cs` (7), plus the planetary `Accumulate*Into` kernels' STORE side
(`channelAccum[c][y, x] +=`, left as the control that shows whether the sampler or the store is the
cost). Convert one per measured commit; the import decoders (`Image.Import.cs`) are I/O-bound and not
worth touching.

## The AHD demosaic in tiles, and the Lanczos-3 warp many pixels at a time (2026-12-31)

A stack that is not drizzled (a mono camera, colour photos that hardly moved or fewer than 5 of them, one layer of a comet) turns every colour photo into a picture by AHD (since 2027-01-01 by held MHC unless AHD is asked for, `stacking.md` section Q) and lays every photo on the
stack's grid by Lanczos-3. Both went one value at a time: the demosaic through seven planes of the frame's size that it filled one after another, the warp with twelve
sines for each pixel of each plane. `AhdTiles` and `LanczosRow` take the same steps for as many pixels at once as the processor has lanes.

3008 x 3008 px on the arm64 laptop, built here; in brackets the processor's time of all cores:

| | Before | Now |
|---|---|---|
| AHD | 358 ms (3,453) | 27 ms (188) |
| The warp of three planes, turned by 0.2 degrees | 368 ms (3,406) | 83 ms (422) |
| The same, turned by half a turn | 381 ms (3,500) | 54 ms (344) |
| The same by `Lanczos3Rooted` | 2,010 ms (6,984) | 684 ms (3,594) |

**The demosaic's three savings**, none of which changes a value:

- Only a photosite without green is voted on. One of green gets its red and blue from the same neighbours whichever way was asked, so both answers are one, and two of
  them never tell the ways apart either. That leaves 18 comparisons for two pixels of 48.
- Two photosites ask each other the same thing, so what they are to each other is worked out once and counted for both.
- A row is kept as two halves, the photosites with green and those without, so all that stand side by side in a register are treated alike.

A tile of 96 rows and 512 columns keeps the few rows round the one it is at, some hundred kilobytes that stay near the processor.

**The warp's weights are looked up, and they are the very ones.** A place is a float, so past pixel 256 what it lies past a whole pixel is a multiple of 1/32768: there are
no more answers than that. Neighbours in the row read neighbours in the photo, so one load serves four of them. A pixel that reads one without data, or that lies near
the photo's edge, is left to `Image.Lanczos3Value`, one by one.

### A loop over pixels uses no fused multiply-add

`MathF.FusedMultiplyAdd` and `Vector.FusedMultiplyAdd` are one instruction only where a program may count on AVX2. A build made here finds out at run time that it may. A
released x64 program is made for processors without it too, and calls a function for **each value**, which no timing of a build shows. On an i7-10700 that cost a seventh of the AHD
(one photo by the whole program: 10.5 to 10.9 s of processor, and 9.1 to 9.3 where the program is made for AVX2). Under a laptop's x64 emulation it cost nearly all of it: 13.9 ns a call where
a product and a sum take 0.29, so 1800 x 1800 px took 1,234 ms in a released program and 129 ms in a build. Written as a product and a sum it is as fast in either.

1800 x 1800 px, made ahead of time for any x64 processor and run by the laptop's x64 emulation:

| | Before | Now |
|---|---|---|
| AHD | 1,234 ms | 12 ms |
| VNG | 51 ms | 12 ms |
| The warp of three planes, turned by 0.2 degrees | 145 ms | 42 ms |
| The same, turned by half a turn | 148 ms | 34 ms |
| The same by `Lanczos3Rooted` | 965 ms | 414 ms |
| The same, bilinear | 328 ms | 21 ms |

`Vector.MultiplyAddEstimate` is the one to use where the last digit may differ by processor. What is left in a loop over pixels is the stretch's curve
(`Image.MidtonesTransferFunction`, two for each value).

### What the pictures show of it

- **AHD:** the luma that decides between two ways is a plain sum now, so some ties fall the other way: 469 of a real photo's 9 million pixels differ, typically by a ninth
  of its noise. `DebayerRegressionTests` has a new fingerprint for that reason.
- **Beside photosites without data** red and blue go by the neighbours that have some. With one photosite in 300 without data, red lost 32,754 of 1,080,000 pixels and
  loses 17,330 now, as many as green; round ten droplets 6,087 and 5,533.
- **The warp:** nothing. Every kernel gives the same value to the bit.

A stack that is not drizzled is another in its last digits for the first, so the step versions of the stacks and the bake's recipe went up by one.

**Pinned by** `AhdTilesTests` against `AhdByTheBook`, the same steps one value at a time, at every Bayer phase, for twelve sizes and several parts of each, with and without holes;
`LanczosRowTests` against `Image.Lanczos3Value`; `DebayerRegressionTests` for a real photo's fingerprint.

## GPU Debayer & Stretch

The fragment shader handles all image processing in a single pass per pixel:

1. **Bayer demosaic** (`imgSource=RawBayer`): one of five branches selected by `stretchBlend.z`
   (`ImageRendererBase.GpuDebayerMode`), all `texelFetch` on the raw mosaic texture with a
   configurable Bayer pattern offset -- `0` bilinear colour, `1` MHC, `2` the raw mosaic as grey,
   `3` monochrome (the 2×2 quad average), `4` VNG.

   **Below 100% the colour branches demosaic at the screen's resolution, not the mosaic's.** One
   demosaic sample per screen pixel subsamples the CFA-period noise texture every interpolating
   demosaic leaves behind, and that beats against the screen grid at `1/(zoom - 0.5)` -- a square
   lattice near fit zoom, a fine mesh around 55%. `stretchBlend.w` carries mosaic texels per screen
   pixel; at 2 and above the shader draws the pattern-aligned 2×2 **superpixel** (one R, two G, one B:
   a half-res colour image with no interpolation in it, what N.I.N.A. and PixInsight previews show),
   between 1 and 2 it averages the 2×2 texel box around the fragment (`debayerForZoom`). Display
   only: the save path is CPU-debayered at full resolution and never sees this.

   **Every demosaic the viewer OFFERS has a branch here, and that is a rule rather than a
   coincidence.** The save path CPU-debayers (`DisplayRasterExport` -> `Image.DebayerAsync`) while
   the screen shows the shader's output, so an algorithm with no branch is one where the file is not
   what the user was looking at. `debayerMhc` and `debayerVng` are transcriptions of
   `Image.DebayerMHCAsync` / `Image.DebayerVNGAsync` down to the epsilons; `GpuVngDebayerParityTests`
   renders a synthetic mosaic through both and holds them to zero bytes differing by more than the
   8-bit quantisation floor. AHD is the one algorithm with no branch, which is exactly why
   `ViewerActions.DebayerAlgorithms` does not offer it (it stays in `DebayerAlgorithm` for the batch
   paths, and `GpuDebayerMode` still answers MHC for a viewer state persisted before it was
   withdrawn).

   **MHC held (mode 5, `DebayerAlgorithm.MHCHeld`, #2787)** is MHC with each filled-in value kept between the lowest and highest of the
   same-colour photosites beside it, the top end 15 percent of their range higher (`Image.HeldBetween`, `heldBetween` in the shader).
   MHC's correction overshoots beside a small bright star: a checkerboard of dark pixels round it, 12 percent of its peak deep on a
   real IMX533 frame, 0.3 percent held. On that frame the light of the stars above 200 sigma was kept at 0.97 / 0.99 / 0.97 of the
   truth (red, green, blue) as a **stack average** over the places a star falls on the mosaic (a dithered stack); it is not a per-star
   bound, and not a bound for small stars: the drizzled masters of #2787 (binned to about 1.3 px, a 16-frame average) kept 0.98 / 1.02
   / 0.95 on Lobster and 0.92 / 1.02 / 0.99 on Rim. One small star (1.7 px FWHM, `DebayerMhcHeldTests`) on one still takes a
   position-dependent colour cast: centred on a red photosite its red, green and blue light read about 1.46 / 0.89 / 0.44 of the truth
   (0.44 / 0.89 / 1.46 on a blue one), and the mean over those places has green about 6 percent high (the synthetic 1.7 px star of
   `DebayerMhcHeldTests`). Wider stars clip less. Every demosaic here tints a small star, and held is no exception: measured against a
   known answer (941 stars of a drizzled master laid back on a mosaic, 8 single frames; the error is that of red over green against the
   known one), the MEDIAN of the sharper half of the stars (about 1.1 to 1.4 px wide, depending on how the width is read) is off by no
   more than 33 percent with AHD, 45 with MHC, 53 with VNG and 58 held. Plain averaging is 46, so MHC is no better than averaging here,
   and held has the largest error of the list, above the viewer's default VNG. It is offered for the dark ring, not the colour. The
   figures come from the reply on PR #2788, not from a tool in the tree. Holding the colour difference (value minus the same-site
   green) instead of the raw value might remove the cast; it is not tried. It is a choice for stills beside MHC, with that cast as its
   price; a SER stream and `PlanetaryMaster` keep MHC, since what the hold does to a planet's limb and fine detail is not measured.

   **VNG's direction thresholds have a floor of 0.01 of FULL SCALE.** The shader's copy is the plain number, which is right because
   its texture is always `[0, 1]`; the CPU's (`Image.VngNoiseFloor`) is multiplied by the frame's own `UnitScaleDivisor`, so a
   calibrated frame in ADU, which is what the stacker and a dataset bake hand it, picks the directions the same frame on `[0, 1]` does.
   Until #2785 it was the plain 0.01 there too: nothing against 100 to 250 ADU of noise, so the noise picked the directions, and a
   stack's red and blue were 19 percent noisier a pixel and 6 percent over 8 by 8 pixels. Pinned by `VngFrameScaleTests`.

   **Every gradient compares two samples of the SAME colour, and that is what makes it a gradient.**
   A gradient has to be zero on a flat field whatever the sky's colour is doing, or the threshold that
   selects on it is selecting on colour. All four VNG helpers had colour differences instead
   (`|2g - v - c|` is `2*(green - centre)` when flat), and worse, that quantity is an affine function
   of the value it selects (`val = c + signed_grad / 2`) -- so "keep the smallest gradient" literally
   meant "keep the value nearest the centre pixel's own level". Measured on a 120 s SV605CC sub
   (GRBG, L-Quad; sky R 1472, G 2680, B 2888 ADU): **green interpolated at a blue site read 2779
   against a true 2680**, while at a red site it was right -- blue sits near green so the four
   gradients came out small and comparable and the 1.5x threshold really selected, red sits 1200 ADU
   below so every direction cleared it and the average came out unbiased. Blue sites occupy alternate
   rows AND alternate columns, so the bias landed as a **two-pixel alternation on both axes: 6.4
   display levels against 12 of pixel noise, i.e. fine stripes over the whole background at 1:1**,
   thirty times what MHC and AHD show on the same frame. Fixed 2026-09-14 by giving each direction the
   centre's OWN colour two away (`|v - c|`) plus the green pair across the axis (`|gN - gS|`), both
   zero when flat; the same rule fixes the horizontal / vertical helpers (gradient on the green two
   away rather than on `|neighbour - centre|`) and the diagonal one (the diagonal two away carries the
   centre's colour; the one away does not). On the real frame the alternation fell to 0.16 / 0.01
   levels -- below MHC and AHD -- the star ring dip stayed at 0.00% (the property VNG is the viewer's
   default for) and the colour fringe around real stars *improved*, 18.40% to 16.60% mean.

   **Nothing in the suite could see it, which is the part worth keeping.** A demosaic was checked
   against its own pinned hash (a bias is stable, so the hash was green) and against the GPU
   (`GpuVngDebayerParityTests`, which mirrors the same mistake on both sides, so it was green too).
   `VngFlatFieldBiasTests` is the missing kind of test: a FLAT field, where each channel has exactly
   one right answer and a bias has nowhere to hide, asserted for all three colour algorithms so it
   cannot be satisfied by the behaviour it is meant to catch.
2. **Normalization**: `raw × normFactor` where `normFactor = 1/MaxValue`
3. **MTF stretch**: pedestal subtraction → shadow clip → midtone transfer function
4. **Curves boost** and **HDR compression** (optional)
5. **WCS grid overlay** (optional, in FITS viewer)

For mono cameras (`imgSource=RawMono`), step 1 is skipped. For pre-debayered RGB files (`imgSource=ProcessedChannels`), all 3 channel textures are sampled individually.

## A Canon raw file is cropped on import

`Image.TryReadCanonRaw` (`Image.Import.cs`) reshapes only `CanonRawFile.ActiveArea` out of the decoded
raster, because the raster is bigger than the photograph on every Canon body: shielded photosites down
the left and across the top, a partly-shielded transition, and a few spare columns and rows at the far
edges.

| body | decoded | imported |
|---|---|---|
| 5D Mark IV | 6888x4546 | 6720x4480 at (156, 58) |
| EOS M50 | 6288x4056 | 6000x4000 at (276, 48) |
| EOS R5 | 5248x3510 | 5088x3392 at (144, 108) |
| CR2 (6D) | 5568x3708 | 5472x3648 at (84, 50) |

Uncropped, that margin was a flat black L on any stretched render and ~3% of the frame sitting at the
black level inside every statistic computed over it -- including the subsampled median/MAD the stretch
solves from. The rules that go with it are in the repo `CLAUDE.md` ("A Canon raw is cropped to its
active area on import"): FC.SDK.Raw deliberately does not crop the mosaic, the CFA pattern comes from
the active area rather than the raster, and `MaxValue` is measured over the kept pixels.

**What the discarded margin is worth keeping for.** Its left columns are optical black: same
amplifier, ADC, gain and timing as the picture, zero photons. Measured on a 5D Mark IV frame over
`x < 144` (655k px, per CFA cell) the level is 2047.9 to 2048.3 against the hardcoded
`blackLevel = 2048` FC.SDK.Raw subtracts, and the spread is 15.6 to 17.9 ADU of pure read noise with
no sky shot noise in it -- which nothing measured from the active area can give. Three caveats before
anyone builds on it, all measured: the TOP strip is not clean (its `G(r)` reads 2027 with three times
the noise, and R and G(b) reach 3287 and 4411, so use columns); Canon's `BlackMaskLeftBorder` fields
read 0 on every file inspected, so the usable window must be found by measurement; and the masked
region is NARROWER than the discarded margin (black stops at column 143, the active area starts at
156). It is a bias and read-noise reference, **not** a dark: dark current is per-pixel and structured,
and a strip at one edge cannot predict a hot pixel in the middle. Tracked in FC.SDK.Raw's `TODO.md`.

## FITS Viewer Path

The FITS viewer (`AstroImageDocument`) normalizes the raw image to [0,1] in-place and computes histogram-based stretch statistics on CPU. For RGGB images, CPU debayer is skipped; the raw mosaic is uploaded and the GPU shader debayers. Per-channel stats are computed from the Bayer sub-channel pixels.

## Guide Camera

The guide camera follows the same `ChannelBuffer` lifecycle. `CaptureGuideFrameAsync` calls `GetImageAsync` → gets an `Image` with transferred `ChannelBuffer`. `GuideLoop.RunAsync` releases the old frame before each new capture. The double-buffer mechanism ensures the camera never overwrites pixel data still being read by the viewer.

## Driver Coverage (audit 2026-07-06; gaps closed same day)

The zero-alloc recycle loop above is the *design*; per-driver state:

| Driver | `ChannelBuffer` | Recycle (`_freeBuffers`) | Notes |
|--------|:---------------:|:------------------------:|-------|
| DAL (ZWO / QHY) | ✅ | ✅ | The reference implementation (`DALCameraDriver.cs`) |
| Fake | ✅ | ✅ | Single-shot mirrors DAL; the VIDEO stream renders each frame into a `PlaneRecycler` plane, with the renderers' own working planes rented from `Array2DPool` (2026-09-24) |
| Alpaca | ✅ | ✅ | `AlpacaImageBytes.DecodeChannel(payload, recycled)` decodes into a recycled buffer on shape match (drops it on ROI/bin change); `onRelease` returns it to the bag. The payload itself is streamed into a rented buffer (`ImageBytesPayload`, disposed after the decode) rather than buffered by HttpClient and copied out. (Was a no-op release, fresh LOH alloc per frame, until the 2026-07-06 audit.) |
| ASCOM | ✅ | ✅ | `ImageData` reads the COM `ImageArray` **once per exposure** through `ReadImageArray(recycled)`: in-proc, `SafeArrayMarshal.ToImageChannel` widens the SAFEARRAY straight into the recycled plane (a `[W, H]` SAFEARRAY is already row-major `H x W`, so no transpose); the JSON-RPC host keeps `FromWxHImageData`. Cleared by `ReleaseImageData` + `StartExposureAsync` (mirrors Alpaca). (Was a computed property, full COM re-marshal on every read, no-op release, until the audit. The "reads null after `GetImageAsync`" contract in step 3 now holds for ASCOM too.) |
| Canon | ✅ | ✅ | Stills: the active-area plane comes from a `PlaneRecycler` (`TryReadCanonRaw` with a plane provider) and travels with its buffer. Live View: each EVF JPEG decodes into `PlaneRecycler` planes. Not recycled: FC.SDK.Raw's own decode buffers and `PreprocessMosaic`'s flat array, which are that library's. (This row read "deliberate, recycling has little to win" while the plane WAS the decode output; the active-area crop made it a copy, a third of each sub's garbage.) |

Consumer-side copies that are **by design** (do not "fix"):

- `LiveCameraFrameStream.Push` deep-copies each pushed frame into a ring-owned image (normalising ADU → `[0,1]`). Required: the camera recycles its buffer immediately. The ring's planes recycle through its own free list, but only once no LEASE holds them: `LoadAsync` hands out a lease on the slot's image, so a loaded frame keeps its pixels when its slot is overwritten and its planes return when the last holder releases (`AFrameStillLoadedKeepsItsPixelsWhenItsSlotIsOverwritten`). Handing out the bare shared reference, as it once did, is what would make recycling unsafe.
- `LiveFramePreviewSource.AcceptFrame` copies into persistent owned buffers (reused across frames unless geometry changes) while normalising to `[0,1]`; the copy IS the normalisation pass, and it decouples the viewer from the camera recycle.
- `Image.Arithmetic` / `Image.Masks` identity paths return `CopyChannelData()`; result independence is part of the contract.
- `RollingWindowStacker.BuildMasterAsync`'s mono/RGB normalise destination; `PlanetaryMaster.NormalizeInto` wraps the destination into the returned master (`MergeAndDemosaicAsync` passes mono/RGB through), so it must own fresh arrays per publish; only the split-CFA sub-planes (consumed by merge+demosaic) reuse the persistent `_sumScratch`. Pinned by `Published_mono_master_stays_valid_after_the_next_publish`.

## The two "full scale" numbers, and why conflating them is the bug (from CLAUDE.md, 2026-08-22)

`Channel.MaxValue` / `Image.MaxValue` is the peak pixel **actually OBSERVED in that specific frame**
(rescanned per capture by `DALCameraDriver.DownloadImage`, ASCOM's `Channel.FromWxHImageData`,
Alpaca's `AlpacaImageBytes.DecodeChannel`); it intentionally varies frame to frame with scene
brightness, seeing and hot pixels. It is **NOT** the sensor's saturation level. That fixed value
travels separately as the optional `ImageMeta.SensorFullScaleAdu`, populated (a) at the
`ICameraDriver.GetImageAsync` choke point from `ICameraDriver.MaxADU` for live captures, and (b) from
a FITS `SATURATE` card on read (the astrometry.net / SExtractor / PixInsight convention; TianWen
writes it back out, so it round-trips, but **neither N.I.N.A. nor SharpCap emits it**, verified
empirically). Null when neither source applies (most file imports, calibration masters, stacking
output).

Two "full scale" numbers exist:

1. **The FITS/BITPIX *container* width** (`BitDepth`, `BitDepthEx.UnsignedFullScale` = 65535 for
   Int16). This is the right divisor for **N.I.N.A.-recorded files**, because *N.I.N.A. multiplies the
   native ADC output on recording*: its ASI533 lights span [0, 65532] with 100% of values divisible by
   4, and that combing is N.I.N.A.'s recording-time scaling, **NOT** SDK behaviour. Never infer the
   SDK's delivered scale from third-party capture files.
2. **The native ADC resolution** (`AdcResolution`, 2^14-1 = 16383 for the ASI533MC Pro) -- the scale
   the vendor SDK actually hands TianWen, which does **NOT** left-shift on capture. So
   `DALCameraDriver.MaxADU` / `SensorFullScaleAdu` report the native value for live TianWen captures.

**A native ADC depth (10/12/14-bit) is never a valid `BitDepth` member**; routing it through
`BitDepthEx.FromValue` silently falls back to the container width, which was the original bug.

`Image.ModelInputDivisor` (public) is the ONE divisor a model's input gets, in training and at inference (#2736):
`UnitScaleDivisor` where a sample stands above 1.0 (the sensor's full scale when the frame declares one, else its peak; a
drizzled or flat-divided master peaking at 1.05 is divided by that peak, as the exporter always did), else 1 (the frame as it came). `ScaleFloatValuesIntoModelRange` decides through
it, and every training exporter's `ToUnitRange` takes its divisor from it, so a frame with a `SATURATE` card is divided by
its sensor's full scale in training as at inference. No exporter keeps a private copy of the rule. The one other member is
`Image.ModelInputDivisorWithin(area)`, the same divisor with the peak read over the well-covered area, asked only under
`StretchWellCovered` (the owner's rule of 2026-12-07; a training-only option, off at inference unless a contract says so). `TrainingAndInferenceUnitRangeTests` compares the two paths bit for bit.

`Image.UnitScaleDivisor` is the single source of truth for [0,1] normalisation: `SensorFullScaleAdu`
when known (clamped to never go below the observed peak, so a hot pixel above nominal full-scale
cannot map above 1.0), else `MaxValue`. Used by `ScaleFloatValuesToUnit(InPlace)` AND the TIFF export;
a private `1/MaxValue` in any normalisation path diverges the moment `SensorFullScaleAdu` is present
(`TiffRoundTripTests` is the regression guard, and the `PlateSolveTestFile` fixture genuinely carries
`SATURATE = 255`). `SensorFullScaleAdu` rescales with the pixels through every rescale
(`Image.RescaleMeta`, like `Pedestal`), so after normalisation it reads 1.0 and a written SATURATE
stays unit-consistent with the stored data; the post-scale `MaxValue` stamp is `MaxValue * invMax`,
never a hardcoded `1.0f`, so an under-exposed live frame correctly lands below 1.0. A source without
`SensorFullScaleAdu` falls back to the prior observed-peak behaviour unchanged.

## Unit-referred or ADU: the file says, and the peak is only the fallback (#2504, 2026-11-26)

Whether an image's samples are on a unit scale (1.0 its full scale) or in ADU is asked in one place,
`Image.IsUnitReferred`: the image's metadata says so (`ImageMeta.UnitReferred`, the FITS card `UNITREF = T`, ours), or
else its peak does (`Image.HasUnitScalePeak`, a peak at or under 2.0). Every consumer that divides by the peak for ADU
data, bins a histogram, lifts a star's flux to ADU for its signal to noise, or picks a stretch's `NormFactor` asks
`IsUnitReferred`; the stretch solver is handed the image's answer (`imageUnitReferred`) beside its peak.

**Why the peak alone was not enough.** A deblur keeps a sharpened star's light: the single deblur step hands
BlurXTerminator each plane at a quarter of its ceiling (`NarrowbandCombination.DefaultDeblurHeadroom`) and puts the
result back on the input's scale. On 10P/Tempel 2 BlurX lifted the brightest star about 3.5 times, so a master peaking at
0.855 came back peaking at 2.995. Judged by its peak that file was ADU: its histogram binned it at face value, its
background read 0, `FindStarsAsync` returned no stars (the step printed `FWHM 1.83 px -> NaN`), and in a chain every step
after it divided the frame by 2.995 (the gradient step's sky read 0.00227 for 0.00681).

**Who declares it.** The deblur, the one routine that can lift a highlight past 2.0, says it of its result:
`NarrowbandCombination.DeblurAsync` sets `UnitReferred` on a result whose input was unit-referred, in memory, so the
combine, which composes the deblurred planes before anything is written, gets it as well as a written file. It is the
one deblur: the enhance pipeline's `DeblurStep` runs it too (#2533), so the viewer and `image sharpen` get a lifted result
that says its scale, as `image deblur` and the combine do. Every step after it reads the card into `ImageMeta` and
carries its input's metadata onto its result, so the chain says it to its end. The single denoise and star removal run
through the same one-scale routine and declare nothing new, so a file nothing lifted says nothing and keeps its bytes;
its peak decides. (Declaring at every read was
tried first and dropped: the older verbs read their file themselves, so a step's file and its verb's differed by the
card.) A rescale clears it (`ImageMeta.Rescale` with a factor other than one): after one, 1.0 is no longer the full
scale, and the peak decides again. A stack's masters are not declared; they are written on `[0, 1]`
(`ScaleFloatValuesToUnitCeiling`) and their peak says it.

**A dataset's drizzled master declares it too (2027-01-01, #2787).** Its frames are not normalised, so the drizzle
divides them by the first one's full scale, or by that frame's peak where it states none, and it is kept as it comes
out: 66 of the 201 masters of the survey of 2026-12-14 (`docs/plans/star-remover-training.md`, "One [0, 1] rule") peak
between 1 and 2. Nothing holds a peak under 2: where the first frame is hazy and has no saturated star, the frames
that follow stand more than twice as high, and such a master was taken for counts, so no star was found in it and its star
profiles were left out of the report. It came to light in the first small drizzled set of the tests, whose drawn stars
are higher than their frames say; none of the 34 drizzled masters of the October 2026 bake whose headers were read peaks above 2. The strategy knows what it divided by, so `IntegratedMaster.Labelled` says it for both drizzles.

**A model still takes `[0, 1]`.** GraXpert's background model and TianWen's ONNX denoiser, deconvolvers and star
remover refuse a peak above 1.5. A declared image above 1.0 reaches one divided by its peak (`Image.ModelRangeDivisor`):
the gradient step divides it into the model and multiplies the result back, so it writes on its input's scale; the
enhance pipeline takes it in divided, once, at `SharpenPipeline.ProcessAsync` (`ScaleFloatValuesIntoModelRange`), so
every route gets it (the enhance step, `image sharpen`, the viewer, the node's enhance endpoint), as such a file was
before #2504, and the result (`SharpenResult`) is on `[0, 1]`: the writers of a linear result (the enhance step,
`image sharpen` and its plates, the node's endpoint) multiply it back by `SharpenResult.ModelRangeDivisor`
(`Image.BackOnTheScaleOfAnEnhanceOf`), so the files are on the input's scale (#2804). `deblur` and `combine` went to
version 2 with this. Inside the pipeline a
deblur that lifts a star declares its result in turn, and every model after it (the gradient, the star remover, the
denoiser) takes that frame through `Image.ThroughModelRangeAsync` or the one-scale routine and hands it back on the frame's
scale (#2533), so an enhance with a deblur can end above 1.0, labelled with the peak it holds.

**`HasUnitScalePeak` is not a lie, and is still asked where the question is the peak.** It says whether the peak is at
or under 2.0, and a declared image peaking at 2.995 answers false. The TIFF export asks it on purpose: a float TIFF holds
`[0, 1]`, so a declared image whose stars stand above it is divided into the container there, as before.

**Not `SATURATE`.** That card says where saturation is, and a lifted star above 1.0 is not saturated; a reader that
leaves out stars above `SATURATE` (`Image.ChannelOffsets`) would leave out exactly the stars a deblur kept. The 10P
masters carry no `SATURATE` either.

**For HDR.** Keeping a star above 1.0 is what an HDR rendition needs: `Image.RenderHdrLinearRgb` takes the signal before
the stretch, unbounded, so a core keeps its multiple of white (`docs/plans/hdr-display.md`). A clipped core is a plateau
nothing restores. `UNITREF` means what scene-referred HDR formats mean by 1.0: reference white, highlights above it.

Tests: `UnitReferredCardTests`.

## One header parse, and where a frame's pixel scale comes from (2026-08-25)

**`ParseImageMetaFromHeader` is the ONLY place a FITS header becomes an `ImageMeta`, and both read
paths call it.** `Image.TryReadFitsFile` (pixels) and `Image.TryReadFitsHeader` (headers only, which
is what the calibration scan walks) used to be separate copies of the same ~35-card parse, ending in
two argument-for-argument identical `new ImageMeta(...)` blocks. The shared helper already existed --
its own comment says it was extracted "so the header-only path uses the same logic" -- and the pixel
path simply never called it.

The copies had drifted, and the drift was carrying three dead locals and two real defects:

| local | what it did |
|---|---|
| `pixelScale` | parsed by the pixel path and **discarded**; the header path never parsed it at all, so a declared `PIXSCALE` was unreachable however you opened the file |
| `maybeExposure` | parsed and **discarded in both**: the fallback list read `{ EXPTIME, EXPTIME, 0 }`, so `EXPOSURE` was dead everywhere and a frame carrying only that card read as a **zero-second exposure** |
| `equinox` | parsed, never used |

The zero-second exposure is the one with teeth: `ExposureDuration` is part of `MasterGroupKey`, so it
decides which dark calibrates what. **A card added to one read path is a bug in the other**, which is
why `FitsPixelScaleTests.TheTwoReadPathsAgreeOnEveryMetadataField` compares the WHOLE `ImageMeta`
record rather than the fields anyone happened to suspect: a future divergence fails there without
somebody remembering to extend an assertion.

**`ImageMeta.DeclaredPixelScale` beats `FOCALLEN`, because `FOCALLEN` is only ever a hint.** It holds
whatever was typed into a capture profile and nothing validates it -- on the 10P/Tempel 2 set it read
205 mm for a 202.5 mm rig, a 1.2% error the solver had to work against and detected on its own,
recovering 202.4 mm from the stars alone. So `Image.GetImageDim` prefers a scale the FILE states
(`PIXSCALE`, else `SCALE`) and falls back to deriving one from pixel size x binning x focal length;
with neither it returns `null` rather than guess. A declared scale is either repeating the same guess
(no worse) or reporting a solved one (much better).

**The two scales are in different conventions and must not be substituted for one another.**
`DeclaredPixelScale` is the ACTUAL image scale, so it already includes binning; `DerivedPixelScale` is
per unbinned photosite. `DerivedImageScale` is the bridge: pixel size x `BinX` x focal length, the
quantity a `PIXSCALE` card states, and the one both `GetImageDim`'s fallback and the writer's
`PIXSCALE` are computed from. Collapsing the declared and per-photosite scales into one property would
silently double-count binning on a binned frame.

**`ImageMeta.PixelSizeX` is the unbinned PHOTOSITE; the `XPIXSZ` card INCLUDES binning.** That is
MaxIm DL's definition, followed by N.I.N.A. and by SharpCap, whose card reads `XPIXSZ = 5.8 / microns,
includes binning if any` on a 2.9 um Uranus-C at bin 2. So `ParseImageMetaFromHeader` divides the card
by `XBINNING` and the writer multiplies back, and nothing else converts. Until 2026-09-23 TianWen got
this wrong in BOTH directions, and the two errors did not cancel: it wrote the photosite into the card
(so its own bin-2 frames read at half pitch in any other tool), read the card as the photosite (so a
SharpCap or N.I.N.A. bin-2 frame with no `PIXSCALE` derived twice its real scale), and stamped
`PIXSCALE` per photosite while reading `PIXSCALE` as the binned scale that wins over everything (so its
OWN bin-2 lights read back at half their scale, into the plate-solve hint). A bin-1 fixture sees none of
it; `FitsPixelScaleTests` pins all three on a bin-2 frame, including a foreign one whose `XPIXSZ` is set
by hand, because a fixture built with our writer passes a reader that is wrong the same way. The 103
bin-2 calibration frames TianWen had written were retagged (`_provenance/CORRECTIONS.md`, 2026-09-23).

## A light carries the guiding quality of its own exposure

`ImageMeta.Guiding` (`GuidingStats`) is written as `GUIDERMS` / `GUIRMSRA` / `GUIRMSDE` / `GUIDEPK` /
`GUIDEN`, all arcsec. **The RMS cards are taken about zero, the position the guider was holding, and are
not PHD2's RMS**, which is a standard deviation about the samples' own mean: for the same samples `GUIDERMS`
is never under PHD2's figure, and is over it by whatever steady offset the exposure had (#1414). "Never under" holds
because PHD2's figure is the POPULATION deviation, divided by the count (`GetPopulationSigma` in its `graph.cpp` and
`guiding_stats.cpp`, #2362); against a sample deviation, divided by one less, it would not. The session keeps one `ExposureGuideTally` per OTA, opened when that OTA's exposure
starts and fed every guide correction (#2100). It reduces the corrections over
`[ExposureStartTime, +ExposureDuration]`. It never reads the 300-sample telemetry ring, which belongs to the
graph, and it is never a rolling session average: that answers "how is the rig doing tonight", a different
question, and is actively misleading stamped on a sub taken during the other hour. Three rules: settling/dither samples inside the window are INCLUDED (a live guiding
display excludes them because a dither is a commanded move, but if the guider had not settled while
the shutter was open the sub IS smeared, and filtering makes the worst frames report the cleanest
numbers); null is not zero, so an unguided rig writes NO cards rather than `GUIDERMS = 0`, which would
claim perfect guiding; and `GUIDEPK` earns its keep because RMS hides the single gust that trails one
sub, which is the defect it is worst at describing. Nothing else in the wild writes these cards; a
survey of the reference archive found zero guiding keywords across N.I.N.A.- and SharpCap-authored
lights, so they are ours. The session stamps `ICameraDriver.GuideStats` just before `GetImageAsync`,
since the statistic is only complete once the shutter closes and that call is the one place an
`ImageMeta` is built. Pinned by `GuideStatisticsTests` + an end-to-end `SessionImagingTests` case.

## Rules in full (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps one line per rule for the five image sections below; this is their full text as it stood, moved verbatim, with the measurement behind each rule.

### Image pipeline and buffer lifecycle

Camera → `ChannelBuffer` → `Image` → consumer → `image.Release()` → camera recycles. Ownership
vocabulary (own/borrow/consume), the four conventions and the DEBUG leak leg:
`docs/plans/frame-lifecycle.md`. Driver coverage matrix, full-scale numbers and the header parse:
`docs/architecture/image-pipeline.md`. Rules that bite:

- **Who owns a frame is stated ONCE, in the `<remarks>` on `Image`.** Never derive "may I release
  this?" from a `ReferenceEquals`: the answer is always in hand one branch earlier, else make the
  producer CONSUME its input.
- Never hold an `Image` from `GetImageAsync` longer than needed; it pins the camera buffer.
- **A preview of a frame someone else owns LEASES it for the copy**: `AstroImageDocument.FromLiveFrameAsync`
  (the TUI; lease, copy, adopt the copy) or `LiveFramePreviewSource.AcceptFrame` (the GUI's live and guider
  panes; lease, normalise into its own planes). **Never `AdoptImageAsync`**, which consumes its input: the
  TUI once rescaled the session's own sub to [0, 1] in place while it waited for its FITS write. **And never
  a bare read, on the render thread either**: the owner releases from ITS thread, and the GUI's unleased
  read threw mid-autofocus in the P0a live check. A frame released before the lease is skipped, not shown.
- **A demosaic the viewer OFFERS must have its own branch in `image.frag`**, or a Save's CPU debayer
  silently writes a different picture from the one on screen. `DebayerAlgorithm.Auto` resolves via
  `ResolveAuto` before `GpuDebayerMode`, which THROWS on an unresolved Auto rather than falling
  through to MHC; VNG's thresholds have a floor of 0.01 of full scale, so the GPU must be fed a `[0, 1]`
  mosaic (the CPU scales its floor to the frame, #2785). Pinned by `GpuVngDebayerParityTests`.
- **Every gradient in a demosaic must compare two samples of the SAME colour, or a flat field gets a
  colour-dependent bias invisible to a self- or GPU-parity test** (VNG's mixed colour differences put
  a 6.4-level, two-pixel-alternating stripe over every flat background, thirty times what MHC/AHD
  show). Pinned by `VngFlatFieldBiasTests`, the one test that asserts on a FLAT field. **And a tap past the
  frame's edge must read its OWN colour: mirror about the edge sample, never repeat it** (#1258; the CPU MHC's
  `AtMirrored`, SER.Lib's `SerImaging.At`, the shader's `rawAt`): a repeated edge sample is the neighbouring colour,
  and wherever the colours' levels differ (a planetary sky with a pedestal) the outer two rows and columns read
  wrong, blue's edge row 13 % low on a Uranus-C master. Pinned by a mosaic whose colours are each FLAT at their
  own level (`DebayerMhcTests`, `GpuVngDebayerParityTests`, both over every pattern phase at odd and even sizes), which a
  one-level flat field passes either way.
- `Array2DPool` is scratch only; camera buffers use `ChannelBuffer`. A buffer nobody released is
  findable in DEBUG (`ChannelBufferLeakTracker`); the recycle loop is complete for DAL/Fake/Alpaca/
  ASCOM/Canon, a streaming driver's multi-plane frames going through `PlaneRecycler`; FC.SDK.Raw's own
  decode buffers are that library's to recycle. **A full pool budget makes room by evicting the oldest
  arrays of other shapes, and its policy is tested on an `Array2DPoolCore` of its own, never through the
  shared pool**, whose Gen2 trim empties it above 90 % memory load and so makes any fill-the-budget
  test measure the machine (it emptied a 256 MiB fill halfway on a loaded box, and never ran on CI).
- **A driver's frame is in ADU counts that agree with its `BitDepth` and `MaxADU`** (`ICameraDriver.GetImageAsync` wraps
  it by them): the Canon driver's unit-referred floats under Int16 and 16383 were divided by 16383 by the unit normalisation
  whenever the peak passed 1, and written to FITS as 0, 1 and 2 (#1101); its frame is now ADU, clipped at the body's white point
  (`CanonWhitePoint`), **with the black level kept in** as any camera's offset is: black-subtracted, a dark's noise below zero
  was written to the 16-bit file as 0 (medians of 0).
- **`Image.MaxValue` is the peak pixel OBSERVED, not saturation** (`ImageMeta.SensorFullScaleAdu` is
  the fixed value). Two "full scale" numbers must not be conflated: the BITPIX container width vs the
  native ADC resolution; never route a native ADC depth through `BitDepthEx.FromValue` (falls back
  to the container width). `Image.UnitScaleDivisor` is the single source of truth for [0,1]
  normalisation; a private `1/MaxValue` diverges the moment `SensorFullScaleAdu` is present.

### The image is not necessarily in HDU 0

`Fits.ReadFirstImageHdu()` / `ReadFirstImageHduHeaderOnly()` (`FitsHduExtensions`) walk to the
first HDU that carries an image, and **every reader of an image file uses them**:
`Image.TryReadFitsFile`, `Image.TryReadFitsHeader`, `MasterCache.ReadFingerprint`,
`IntegrationFitsWriter.IsTianWenMaster`. A bare `ReadHDU()` on the read path is a regression.

- **A plain file's pixels come through FITS.Lib's `FitsReader`, and the first image is the first
  one holding a SAMPLE.** `TryReadFitsFile(path)` reads a plain FITS file through
  `TryReadThroughFitsReader` (2 MB positional reads straight into the float planes: a pooled 26 MP
  read went from 39.5 ms and 54 MB to 10.5 ms and 56 KB) and falls back to the HDU reader for `.gz`,
  `.fz` and anything the reader declines. **Not a memory mapping**: measured, a mapping read the same
  sub cold SLOWER than the old reader (105.6 against 90.4 ms). The two paths are pinned bit for bit by
  `FitsReadPathParityTests`, whose reader side must be `TryReadThroughFitsReader` itself: through the
  public entry, a file the reader quietly declined compares the HDU reader with itself. An image HDU
  with an axis of length zero holds no sample (FITS.Lib's placeholder primary before a table,
  `BasicHDU.DummyHDU`: NAXIS = 1, NAXIS1 = 0), so the walk, the header-only walk and the reader all
  pass over it. `docs/plans/frame-path-allocations.md` P5.

- **A file is OPENED through `Image.OpenFits`, never by constructing a `BufferedFile` beside a
  `.gz` test.** Handed FITS.Lib's own `BufferedFile`, a gzipped file reads back as an EMPTY HDU list
  rather than throwing, so every reader answered "unreadable" for one, silently, until the first
  compressed sidecar was written (2026-09-21). The opener uses a plain `FileStream` for a compressed
  file. **And a gzip stream cannot seek**, but since FITS.Lib 7.1 `ReadFirstImageHduHeaderOnly` does
  not throw over one: it skips the data block by reading past it (`BufferedDataStream.Seek`, non-seekable
  branch). The cost is that every pixel byte of a `.fits.gz` is still inflated and thrown away; only the
  array allocation is saved. A header-only scan over gzipped files is therefore a full decode of each, where
  a plain file costs one 64 KB read, and `FitsHeaderIndex` never caches a gzipped header.

- **A tile-compressed (`.fz`) image can never be in HDU 0.** It is a binary table, which is only
  legal as an extension, so an fpack file always opens with an empty primary (`NAXIS = 0`) and
  carries the pixels in HDU 1. FITS.Lib 5.0 surfaces that extension as an `ImageHDU` with the
  header translated back to the image's own `BITPIX`/`NAXIS`/`NAXISn`, so nothing downstream
  knows the difference, but a reader that stops at HDU 0 finds `Axes == null` and rejects the
  file. Ordinary multi-extension FITS from other capture software has the same shape by choice,
  and was equally unreadable before the walk.
- **`WCS.FromFits` deliberately keeps its single `ReadHDU`.** A plate solver's `.wcs` output is a
  header with `NAXIS = 0` and no data at all; walking past it to find an image would find none
  and return null, which silently breaks plate solving. Reading that first header IS the point
  there.
- **`.fz` is matched on `.fz` alone**, in `Image.Import.cs`, `AstroImageDocument`
  (`SupportedExtensions` + `FileDialogFilters` + the `OpenAsync` dispatch),
  `FitsFolderFrameSource.FitsExtensions` and `FileAssociationRegistrar`.
  `Path.GetExtension("x.fit.fz")` returns `.fz`, so a `.fit.fz` entry would be dead code.

### A FITS header becomes an `ImageMeta` in exactly ONE place: the guiding cards

- **A light carries the guiding quality of ITS OWN exposure** (`ImageMeta.Guiding`;
  `GUIDERMS`/`GUIRMSRA`/`GUIRMSDE`/`GUIDEPK`/`GUIDEN`, arcsec, ours alone): the per-exposure `ExposureGuideTally`
  (#2100: every correction of the exposure, not the Guider tab's 300-sample ring; `GuideStatistics.OverExposure` shares its arithmetic)
  reduces the corrections over the exposure window, **never a rolling session average**; **a sample is
  one guide CORRECTION** (`IGuider.GuideCorrectionEvent`, stamped with the guide frame's time, every driver
  raises it), **never a poll of `GetStatsAsync`** (#821), so `GUIDEN` counts guide frames; null is
  not zero (an unguided rig writes NO cards, an unmeasured correction appends nothing); `GUIDEPK` catches the single gust RMS hides. Stamped via
  `ICameraDriver.GuideStats` just before `GetImageAsync`. Pinned by `GuideStatisticsTests` +
  `SessionImagingTests`.

### Image mutability: almost-immutable with in-place escape hatches

`Image` is logically immutable (no public setter, `GetChannelSpan -> ReadOnlySpan<float>`). Full
design, ownership vocabulary and ALL measurements below: `docs/plans/frame-lifecycle.md`,
`docs/plans/viewer-memory-footprint.md`, `docs/architecture/image-pipeline.md` § How a plane is READ.
Five things deliberately mutate `data[c]` or its planes in place, and any new mutating public API
follows the same `Adopt*` naming, never a neutral `CreateFrom*`: `ScaleFloatValuesToUnitInPlace`,
`Normalizer.ApplyCfaInPlace`, `Calibrator.Apply` (the one deliberate exception to "ownership transfer
is visible in the name", pinned by `CalibratorOwnershipTests`; the bias, the dark and the flat go over the light together, a row at a
time, in its own planes where those are the pool's (`Image.IsPooled`), else into new ones, and the greens and what lay on the sensor
work on in the same picture, while the masters are never written, `GreenBalanceTests`, `PooledFramesTests`), `AstroImageDocument.AdoptImageAsync`,
and plane RESIDENCY (`TryEvictFloatPlanes`/`Image.ResidentPlanes()`), the one that is NOT opt-in,
costs +8.7% to +20.3% on bilinear resample loops if resolved per-sample instead of once per operation,
and is pinned by `ImagePlaneResidencyConcurrencyTests`. A step that borrows a frame may write into it where it puts every value
back before anybody else reads one: `BadPixelDetection.Hide` lets the known defects read as their neighbours while the stars are
looked for. It reads them through an `Image` of its own over the same planes, since an `Image` remembers its star list and its
colours' levels.

**Eviction is NOT release**: `Release()` spends ownership, `TryEvictFloatPlanes` is reversible and
the image stays usable, and the two words being one apart is the likely way to write an inverted
guard. **Every read must go through the `Planes` accessor**: `GetChannelArray`, the subpixel sampler
and `ScaleFloatValuesToUnitInPlace` all once read the evicted 0x0 stub directly, so a FITS write of an
evicted image emitted nothing and the in-place rescale threw on `plane[0, 0]`.

**A plane is `float[,]` and stays one; what changes is how a LOOP reads it**: span-per-row beats
both a naive `[y,x]` index and a flat `float[]`, worth 2-3x on hot loops under AOT, but the multiplier
is per-MACHINE (arm64 and x64 disagree by up to 12x on which optimisation dominates): never quote one
without naming the box it came off. Full tables, the `Lanczos3Weights` angle-addition rewrite (1.78 to
1.80x, computed in double, judged against a double reference) and the double-vs-float tap-offset trap:
`docs/architecture/image-pipeline.md`.

**Every histogram goes through ONE vectorised kernel, `Image.Traverse`, bit for bit, and its running
sum is ORDERED.**
- Lanes are added in walk order.
- A change to it is checked against the scalar walk by `HistogramKernelParityTests`. That test compares
  the DOUBLE sum, because the float `Mean` hides almost any order change: a lane swap passed every check
  on the mean.
- A document open takes its stretch statistics and display histograms in one walk per channel
  (`Image.GetStats` / `StretchSolver.CollectStats`), with the channels in parallel.

**Parallel row bands reorder that sum, so they go through `Image.TraverseInBands` and nowhere else** (#490).
- It takes the sum from the bands only when it PROVES no order could change it: every addend is a
  multiple of the smallest ulp g among them, and a total magnitude below 2^53 g makes every partial sum
  exact. Otherwise it takes the sum again in walk order.
- The document open uses it (`GetStats`, the luminance statistic). `Statistics` / `Histogram` keep the
  single walk, because star detection runs them inside stacking that is already parallel.
- Real frames pass the bound 99.8 percent of the time; only drizzle weight sidecars failed it.
  `ExactSumBoundProbe` re-measures that.
- A parallel site rethrows a body's own exception (`ParallelFor.Run`), because the viewer shows it as the
  reason a file did not open. Measurements: `docs/plans/viewer-memory-footprint.md` (#631, #490).

**Test fixtures must not share `Image` instances across tests.** `SharedTestData` caches the extracted
temp file path, not an `Image`: two parallel collections sharing one cached `Image` through
`AdoptImageAsync` produced a "1 ms / 0 stars" `FindStarsAsync` flake.

### A Canon raw is cropped to its active area on import

**The decoded raster is not the photograph.** Every Canon body records shielded photosites down the
left edge and across the top (the camera's own black reference), a narrow partly-shielded transition
after them, and a few spare columns and rows at the far edges. `Image.TryReadCanonRaw` crops to
`CanonRawFile.ActiveArea` (FC.SDK.Raw 3.1+), so `Image` is the picture: 6720x4480 from a 5D Mark IV's
6888x4546, 5088x3392 from an R5's 5248x3510. Uncropped it reached a stretched display as a flat black
L and put ~3% of the frame, pinned at the black level, into every statistic taken over it.

- **FC.SDK.Raw does not crop `BayerMosaic` and must not start**: its CR3 decoder is byte-exact
  against LibRaw's uncropped `unprocessed_raw`, the only reason to trust it. The crop is metadata;
  applying it is ours. The overscan therefore stays reachable through `CanonRaw.Open` for anything
  that wants a per-frame bias or read-noise reference; it is simply not carried on `Image`.
- **Ask `ActiveArea.CfaPattern`, never `CanonRawFile.CfaPattern`, after cropping.** An odd offset
  re-phases the CFA, and the uncropped answer would hand the Bayer pipeline a frame with red and blue
  exchanged: a plausible picture in the wrong colours, not an error. Every body measured offsets
  evenly, so today they agree.
- **Measure MaxValue over the pixels you keep.** It used to scan the whole mosaic, so a margin pixel
  could set the peak the stretch pipeline divides by.
- **A dimension assertion is not enough in a test.** A crop from the wrong corner is still a
  photograph; `Cr3ImportTests.Cr3_CropsFromTheDeclaredOrigin` pins the offset, and has to SEARCH for a
  pixel where cropped and uncropped reads differ because the R5 fixture is almost all zero after black
  subtraction and every fixed block matched on both sides.

**Canon is the only sensor that is CROPPED.** A DAL camera (QHY first) now reads its effective and
overscan areas and RECORDS them, as `ImageMeta.DataSection` / `BiasSection` written to the IRAF
`DATASEC` / `BIASSEC` cards (and read back, `TRIMSEC` as `DATASEC`'s synonym only when it is absent),
but keeps the whole raster. Those sections are 1-based and inclusive, the same trap as CRPIX, so
`FitsSection` is the ONE place the convention is converted. Design, phasing and the measurements:
`docs/plans/sensor-active-area.md`.

**A stack's master states a third section, `ImageMeta.StackSection` (`STACKSEC`): the rectangle every frame reaches** (#2952). It is a
card of its own because a master inherits its frames' `DATASEC`, which is the sensor's. A crop, a turn and a resize move it, and a warp and a
picture made of several stacks drop it. The master's crop goes by it: `docs/architecture/stacking-render-pipeline.md`, "What every frame
reaches is stated in the master".

## Moved from CLAUDE.md, 2026-11-15

The text `CLAUDE.md` carried until 2026-11-15, where this document did not already hold it; `CLAUDE.md` keeps one line
per rule and points here.

### Image Mutability: Almost-Immutable with In-Place Escape Hatches (from CLAUDE.md)

- **A file-backed eviction is its own state and a read of it THROWS** (#368; `TryEvictForReload`, `PlanesNeedReload`): a
  float master over `PlaneResidencyPolicy`'s budget drops its planes after load, and every pixel consumer awaits
  `AstroImageDocument.EnsurePlanesAsync` off the render thread first, never a disk read in a getter. A new reader of
  `UnstretchedImage` pixels owes that await; `docs/plans/viewer-memory-footprint.md`, "The reload-backed release".
- **A plane is `float[,]` and stays one; what changes is how a LOOP reads it** (span-per-row), and a speed-up is
  per-MACHINE: never quote one without naming the box.

## Moved from CLAUDE.md, 2026-11-30

The embedded-data rule of `CLAUDE.md`'s "Images and files" as it stood until 2026-11-30, word for word. No document
of `docs/architecture` held it; `CLAUDE.md` keeps the short form.

- **An embedded data file is asked of `DataFiles.Source` by NAME** (`IDataFileSource`, #2161), never
  `GetManifestResourceStream`: a trimmed consumer switches a group off (`TianWen.Lib.EmbeddedData.<group>`) and its host
  supplies the file instead. A reader awaits `OpenAsync`; one that cannot wait takes `OpenIfAtHand` and owes a load
  step its host awaits first. A file nobody has is named, or done without. `DataFileSourceTests`.
