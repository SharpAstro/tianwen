using System;

namespace TianWen.Lib.Imaging.Degradation
{
    /// <summary>
    /// The noise of a stack of demosaiced colour frames, made the way the stack made it (#1241): white noise on an RGGB
    /// mosaic, the stacker's own VNG demosaic, a shift by the stacker's own Lanczos-3 kernel, and the average of several.
    /// </summary>
    /// <remarks>
    /// <see cref="NoiseField.Warped"/> draws each channel alone and alike. A demosaiced master is neither: red and blue have a
    /// photosite in four where green has two, so more of them is filled in and their grain is smoother, and the demosaic
    /// picks its directions by one colour for another, so the channels share a little of it. Read on empty sky of five
    /// masters, a pixel against its neighbour is 0.47, 0.36 and 0.47 in red, green and blue (medians; 0.40 to 0.52, 0.28 to
    /// 0.40 and 0.40 to 0.48 from one master to the next); this reads 0.46, 0.35 and 0.47 with no number fitted, and
    /// <see cref="NoiseField.Warped"/> at 0.5 reads 0.43 in all three. A Bayer drizzle is never demosaiced, so its noise is
    /// not this.
    /// <para>All of these are read one way: in squares of 16 px, each colour less its own plane there and over its own
    /// scatter, the median of the squares. Read over a whole field at once this gives more (about 0.50, 0.37 and 0.50), which
    /// no photo's sloping sky can be read as, so the two are not to be compared.</para>
    /// <para><b>The demosaic is the one those masters had, not today's.</b> Until #2785 VNG's noise floor was nothing on a frame in ADU, so
    /// the sky's noise picked the directions it averaged; with the floor every direction is taken and the grain is smoother.
    /// A bake's ledger says which a session had (<see cref="Dataset.DatasetSessionLedger.VngFloorOnFrameScaleRecipe"/>).</para>
    /// </remarks>
    public static class SensorNoise
    {
        // Two pixels of demosaic edge, three of the kernel's reach and two of shift, with one to spare.
        private const int Margin = 8;

        // No floor under VNG's thresholds: the noise picks the directions, as it did in the masters this copies (#2785).
        private const float NoNoiseFloor = 0f;

        /// <summary>One field per colour (red, green, blue), each of mean 0 and variance 1, <paramref name="size"/> square.</summary>
        /// <param name="size">The fields' side, in pixels.</param>
        /// <param name="realisations">The frames averaged.</param>
        /// <param name="rng">The stream everything is drawn from.</param>
        /// <param name="sigmas">The noise of a red, a green and a blue photosite, in any one unit: only their ratios count.</param>
        public static float[][] Fields(int size, int realisations, Random rng, ReadOnlySpan<double> sigmas)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(realisations);
            if (sigmas.Length != 3)
            {
                throw new ArgumentException($"a colour sensor has a noise for red, green and blue, got {sigmas.Length}", nameof(sigmas));
            }
            var largest = 0.0;
            foreach (var sigma in sigmas)
            {
                if (!double.IsFinite(sigma) || sigma <= 0.0)
                {
                    throw new ArgumentException($"a photosite's noise must be finite and above zero, got {sigma}", nameof(sigmas));
                }
                largest = Math.Max(largest, sigma);
            }
            var (red, green, blue) = (sigmas[0] / largest, sigmas[1] / largest, sigmas[2] / largest);

            var cut = size + (2 * Margin);
            float[][,] sum = [new float[size, size], new float[size, size], new float[size, size]];
            var weight = new float[size, size];
            for (var r = 0; r < realisations; r++)
            {
                var mosaic = new float[cut, cut];
                for (var y = 0; y < cut; y++)
                {
                    for (var x = 0; x < cut; x++)
                    {
                        // RGGB: red where row and column are even, blue where both are odd, green between.
                        var sigma = (y & 1) != (x & 1) ? green : (y & 1) == 0 ? red : blue;
                        mosaic[y, x] = (float)(sigma * NoiseField.NextGaussian(rng));
                    }
                }
                var frame = new Image([mosaic], BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.RGGB })
                    .DebayerVNG(1f, NoNoiseFloor);
                // Over two pixels, the mosaic's own period, so a pixel of the stack is red's own photosite in as many frames as
                // any other pixel is, as a dithered session's is.
                var dx = (float)(Margin - 1 + (2.0 * rng.NextDouble()));
                var dy = (float)(Margin - 1 + (2.0 * rng.NextDouble()));
                frame.AccumulateTranslatedInto(sum, weight, dx, dy, 1f, WarpInterpolation.Lanczos3Clamped);
            }

            var fields = new float[3][];
            for (var c = 0; c < 3; c++)
            {
                var field = new float[size * size];
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        field[(y * size) + x] = sum[c][y, x];
                    }
                }
                fields[c] = NoiseField.Normalise(field);
            }
            return fields;
        }
    }
}
