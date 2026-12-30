using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.RcAstro
{
    /// <summary>
    /// Shared base for the RC-Astro CLI-backed <see cref="IImageEnhancer"/>
    /// implementations. Handles the FITS round-trip (write the input plate -&gt;
    /// invoke the product -&gt; read the output plate) and temp-file lifecycle;
    /// concrete subclasses only declare the product key and its CLI flags.
    /// </summary>
    /// <remarks>
    /// All tiling, normalisation, PSF estimation and demosaicing happen inside
    /// the rc-astro binary, so these wrappers carry none of that logic (unlike
    /// the ONNX enhancers). Pipeline plates are linear Float32 in [0, 1];
    /// <see cref="Image.WriteToFitsFile(string, Astrometry.WCS?)"/> emits
    /// BITPIX=-32 verbatim and RC-Astro normalises internally and returns
    /// [0, 1] 32F, so no rescaling is needed on read-back.
    /// <para>The CLI turns a plate over when its <c>ROWORDER</c> card says <c>BOTTOM-UP</c> or is missing, and always answers
    /// <c>TOP-DOWN</c> (2.6.9, all three products). So the plate is always handed over as <c>TOP-DOWN</c>, its planes as they lie in
    /// memory, the result gets the photo's own order back, and an answer that came back upside down all the same is refused
    /// (<see cref="RcAstroRowAgreement"/>, #2820).</para>
    /// </remarks>
    public abstract class RcAstroEnhancerBase(IRcAstroCli cli, ILogger? logger)
    {
        /// <summary>
        /// The product and how it is run here, with the model version a run uses where the CLI says it
        /// (<see cref="IRcAstroCli.ModelVersion"/>): "RC-Astro NoiseXTerminator (nxt) ML3.1". A workbench step is keyed
        /// by the name of what serves it, so a newer model is another step and its result is made again; the CLI's
        /// own version is not in the name. Without a version (an older CLI, a stand-in) it is the product alone.
        /// </summary>
        public string Name => cli.ModelVersion(ProductKey) is { Length: > 0 } version ? $"{ProductName} ML{version}" : ProductName;

        /// <summary>The product and how it is run here, without its model version: "RC-Astro NoiseXTerminator (nxt)".</summary>
        protected abstract string ProductName { get; }

        /// <summary>RC-Astro product subcommand key: "bxt" / "sxt" / "nxt".</summary>
        protected abstract string ProductKey { get; }

        /// <summary>
        /// Product-specific CLI flags appended after the shared
        /// input/-o/--depth/--overwrite/--json arguments. Return an
        /// empty list to run the product on its defaults. <paramref name="tuning"/>
        /// carries optional per-product strength overrides (null fields = the
        /// enhancer's own defaults, i.e. today's behaviour).
        /// </summary>
        protected abstract IReadOnlyList<string> BuildArgs(Image input, EnhanceTuning? tuning);

        /// <inheritdoc cref="IImageEnhancer.EnhanceAsync(Image, CancellationToken)"/>
        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
            => EnhanceAsync(input, EnhanceOptions.Default, null, cancellationToken);

        /// <inheritdoc cref="IImageEnhancer.EnhanceAsync(Image, EnhanceOptions, IProgress{float}, CancellationToken)"/>
        public async Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? stepProgress = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);

            var workDir = Path.Combine(Path.GetTempPath(), "TianWen", "RcAstro");
            Directory.CreateDirectory(workDir);
            var stem = Guid.NewGuid().ToString("N");
            var inputPath = Path.Combine(workDir, $"{stem}-in.fits");
            var outputPath = Path.Combine(workDir, $"{stem}-out.fits");

            try
            {
                // [0, 1] is guaranteed HERE, not assumed of the caller and not delegated to the
                // vendor. This used to write the plate verbatim on the remark that "pipeline plates
                // are linear Float32 in [0, 1]", which is a claim about every caller rather than a
                // property of the bytes -- and the bake has already shipped masters that break it
                // (a Float16Staged master is written on its subs' ADU scale, which is what made
                // `image render` produce near-black pictures until it rescaled too).
                //
                // It matters because RC-Astro normalises INTERNALLY by its own data-dependent rule.
                // Hand it an ADU plate and it still returns a plausible picture, normalised against a
                // range we did not choose and cannot see -- so the failure is not an error, it is a
                // different answer wearing the same name. Image.UnitScaleDivisor is this codebase's
                // single source of truth for the question, so the scale is ours.
                //
                // ScaleFloatValuesToUnit returns the image UNTOUCHED when it is already unit-referred,
                // so the common path writes the same bytes it always did and allocates nothing. The
                // transient it makes on the other path is never released here on purpose: it owns no
                // pooled buffer, and deriving "may I release this?" from a ReferenceEquals is the
                // ownership antipattern this codebase names explicitly. `input` stays the caller's.
                //
                // A unit-referred plate can still leave [0, 1]: an aligned master rings below zero at its
                // border (Lanczos-3, -0.02 of the peak on LDN 1622) and a sharpened one peaks above 1. RC-Astro
                // then rescales the range it was handed onto [0, 1] and returns its output on THAT scale: a
                // starless red came back with its sky at 0.031 where the plate's was 0.009. So a plate outside
                // the range is mapped into it here and the output mapped back; one inside keeps its bytes.
                var unit = input.ScaleFloatValuesToUnit();
                var (low, span) = RangeMap(unit);
                var mapped = span == 1.0 && low == 0.0 ? unit : unit.Affine(1.0 / span, -low / span);
                // TOP-DOWN whatever the photo's own card says: it is the one order the CLI hands back as it came.
                mapped.WithRowOrder(RowOrder.TopDown).WriteToFitsFile(inputPath);

                var progress = new Progress<RcAstroProgress>(p =>
                {
                    logger?.LogDebug("RC-Astro {Product}: {Done:F1}% ({Mp:F1} MP/s, eta {Eta:F0}s)",
                        ProductKey, p.PercentDone, p.MegapixelsPerSecond, p.EtaSeconds);
                    stepProgress?.Report((float)(p.PercentDone / 100.0));
                });

                var sw = Stopwatch.StartNew();
                var result = await cli.RunAsync(ProductKey, inputPath, outputPath, BuildArgs(input, options.Tuning), progress, cancellationToken)
                    .ConfigureAwait(false);

                if (!Image.TryReadFitsFile(outputPath, out var enhanced))
                {
                    throw new RcAstroCliException(
                        $"RC-Astro '{ProductKey}' did not produce a readable FITS output at {outputPath}.");
                }

                var (channels, width, height) = enhanced.Shape;
                logger?.LogInformation("RC-Astro {Product} completed on {Device} in {Ms}ms ({W}x{H}x{C})",
                    ProductKey, result.Device ?? "?", sw.ElapsedMilliseconds, width, height, channels);

                // Against the plate it was made from, not the mapped one, which steps up and down at the same places: a second picture would lie in memory for as long as the program runs.
                var agreement = RcAstroRowAgreement.Read(input, enhanced);
                if (agreement.IsUpsideDown)
                {
                    enhanced.Release();
                    throw new RcAstroCliException(
                        $"RC-Astro '{ProductKey}' gave its result back upside down, so it was not used: its grain follows the photo's in {agreement.AsWritten:P0} "
                        + $"of the pixels read as it stands and in {agreement.Flipped:P0} with its rows turned over.");
                }

                var rowOrder = input.ImageMeta.RowOrder;
                if (span == 1.0 && low == 0.0)
                {
                    return enhanced.WithRowOrder(rowOrder);
                }
                logger?.LogDebug("RC-Astro {Product}: plate outside [0, 1] mapped in from [{Low}, {High}] and back",
                    ProductKey, low, low + span);
                var back = enhanced.Affine(span, low, enhanced.ImageMeta with { RowOrder = rowOrder });
                enhanced.Release();
                return back;
            }
            finally
            {
                TryDelete(inputPath);
                TryDelete(outputPath);
            }
        }

        /// <summary>
        /// The map taking <paramref name="plate"/> into <c>[0, 1]</c> as <c>(v - Low) / Span</c>: the identity (0, 1) when
        /// every finite value is already inside, else the range from the lower of 0 and the minimum to the higher of 1
        /// and the maximum, so a plate is never stretched, only shifted and shrunk.
        /// </summary>
        internal static (double Low, double Span) RangeMap(Image plate)
        {
            var min = double.PositiveInfinity;
            var max = double.NegativeInfinity;
            for (var c = 0; c < plate.ChannelCount; c++)
            {
                foreach (var v in plate.GetChannelSpan(c))
                {
                    if (float.IsFinite(v))
                    {
                        min = Math.Min(min, v);
                        max = Math.Max(max, v);
                    }
                }
            }
            if (!double.IsFinite(min) || (min >= 0 && max <= 1))
            {
                return (0.0, 1.0);
            }
            var low = Math.Min(0.0, min);
            return (low, Math.Max(1.0, max) - low);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort temp cleanup; a leftover temp file is harmless and
                // must never mask the real result or exception.
            }
        }
    }
}
