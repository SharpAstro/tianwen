using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Devices.Fake;

/// <summary>
/// A star projected from sky coordinates (RA/Dec) to sensor pixel coordinates.
/// </summary>
/// <param name="PixelX">X position on the sensor in pixels.</param>
/// <param name="PixelY">Y position on the sensor in pixels.</param>
/// <param name="Magnitude">Visual magnitude (Johnson V).</param>
internal readonly record struct ProjectedStar(double PixelX, double PixelY, double Magnitude, double RA = 0, double Dec = 0, double BMinusV = 0.65);

/// <summary>
/// Generates synthetic star field images with defocus-dependent PSF.
/// Stars are rendered as 2D Gaussians whose FWHM follows a hyperbolic
/// relationship with distance from best focus, matching the real optical model.
/// </summary>
internal static class SyntheticStarFieldRenderer
{
    /// <summary>
    /// Renders a synthetic star field into a float[height, width] array.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="defocusSteps">Absolute distance from true best focus in focuser steps.</param>
    /// <param name="hyperbolaA">Minimum FWHM in pixels at perfect focus (~2.0).</param>
    /// <param name="hyperbolaB">Asymptote scaling in steps (~50).</param>
    /// <param name="exposureSeconds">Exposure duration in seconds.</param>
    /// <param name="skyBackground">Base sky background per second.</param>
    /// <param name="readNoise">Read noise sigma in ADU.</param>
    /// <param name="starCount">Number of stars to generate.</param>
    /// <param name="seed">Random seed (0 = random).</param>
    /// <returns>Image data array with synthetic stars.</returns>
    public static float[,] Render(
        int width,
        int height,
        double defocusSteps,
        double hyperbolaA = 2.0,
        double hyperbolaB = 50.0,
        double exposureSeconds = 1.0,
        double skyBackground = 100.0,
        double readNoise = 5.0,
        int starCount = 50,
        int seed = 42,
        int? noiseSeed = null,
        double cloudCoverage = 0.0,
        int cloudSeed = 77,
        double cloudGlow = 200.0,
        CloudLayer cloudLayer = CloudLayer.Altocumulus,
        float[,]? dest = null)
    {
        return Render(width, height, defocusSteps, offsetX: 0, offsetY: 0,
            hyperbolaA, hyperbolaB, exposureSeconds, skyBackground, readNoise, starCount, seed,
            noiseSeed: noiseSeed, cloudCoverage: cloudCoverage, cloudSeed: cloudSeed, cloudGlow: cloudGlow,
            cloudLayer: cloudLayer, dest: dest);
    }

    /// <summary>
    /// Renders a synthetic star field with a sub-pixel offset applied to all star positions.
    /// Used by guider simulation to model tracking error and guide corrections:
    /// as the mount drifts, the star field shifts on the sensor.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="defocusSteps">Absolute distance from true best focus in focuser steps.</param>
    /// <param name="offsetX">Horizontal offset in pixels (positive = stars shift right).</param>
    /// <param name="offsetY">Vertical offset in pixels (positive = stars shift down).</param>
    /// <param name="hyperbolaA">Minimum FWHM in pixels at perfect focus (~2.0).</param>
    /// <param name="hyperbolaB">Asymptote scaling in steps (~50).</param>
    /// <param name="exposureSeconds">Exposure duration in seconds.</param>
    /// <param name="skyBackground">Base sky background per second.</param>
    /// <param name="readNoise">Read noise sigma in ADU.</param>
    /// <param name="starCount">Number of stars to generate.</param>
    /// <param name="seed">Random seed (0 = random).</param>
    /// <param name="hotPixelCount">Number of hot pixels to inject (value = maxADU).</param>
    /// <param name="maxADU">Maximum ADU value for hot pixels.</param>
    /// <param name="seeingArcsec">Atmospheric seeing FWHM in arcsec (added in quadrature with optical PSF).</param>
    /// <param name="pixelScaleArcsec">Pixel scale in arcsec/pixel (for converting seeing to pixels).</param>
    /// <param name="seeingJitterRng">Optional RNG for per-frame centroid jitter due to atmospheric turbulence.
    /// Each star's centroid is randomly shifted by a Gaussian offset whose sigma = seeing_FWHM / (2.35 * sqrt(exposure)).
    /// Pass a persistent Random instance (not seeded per frame) so jitter varies between frames.
    /// If null, no centroid jitter is applied (only PSF broadening).</param>
    /// <param name="noiseSeed">Optional separate seed for background and shot noise RNGs.
    /// When provided, star positions remain determined by <paramref name="seed"/> but noise varies
    /// per frame. When null, noise RNGs are derived from <paramref name="seed"/> (legacy behavior).</param>
    /// <returns>Image data array with synthetic stars at offset positions.</returns>
    public static float[,] Render(
        int width,
        int height,
        double defocusSteps,
        double offsetX,
        double offsetY,
        double hyperbolaA = 2.0,
        double hyperbolaB = 50.0,
        double exposureSeconds = 1.0,
        double skyBackground = 100.0,
        double readNoise = 5.0,
        int starCount = 50,
        int seed = 42,
        int hotPixelCount = 0,
        double maxADU = 4096.0,
        double seeingArcsec = 0.0,
        double pixelScaleArcsec = 1.5,
        Random? seeingJitterRng = null,
        int? noiseSeed = null,
        double cloudCoverage = 0.0,
        int cloudSeed = 77,
        double cloudGlow = 200.0,
        CloudLayer cloudLayer = CloudLayer.Altocumulus,
        float[,]? dest = null)
    {
        var rng = new Random(seed);
        var data = dest ?? new float[height, width];

        // FWHM from defocus via hyperbola: fwhm = a * cosh(asinh(defocus / b))
        var opticalFwhm = hyperbolaA * Math.Cosh(Asinh(defocusSteps / hyperbolaB));

        // Add atmospheric seeing in quadrature (both are Gaussian, so sigma adds in quadrature)
        var seeingFwhmPixels = seeingArcsec > 0 && pixelScaleArcsec > 0
            ? seeingArcsec / pixelScaleArcsec
            : 0.0;
        var fwhm = Math.Sqrt(opticalFwhm * opticalFwhm + seeingFwhmPixels * seeingFwhmPixels);

        var sigma = fwhm / 2.3548; // FWHM = 2 * sqrt(2 * ln(2)) * sigma

        // Sky background -- inline xorshift32 over a flat span. ~5x faster than per-pixel
        // Random.NextDouble() (which dominated Render at IMX455 size: ~95% of total time).
        // Determinism preserved: same noiseSeed/seed input -> bit-identical output.
        // Distribution is uniform in [skyLevel, skyLevel + readNoise), same shape as the
        // previous code -- the prior implementation also used uniform noise, not Gaussian.
        var skyLevel = skyBackground * exposureSeconds;
        FillBackground(data, height, width, skyLevel, readNoise,
            seed: noiseSeed ?? (seed + 1));

        // Generate all star positions and magnitudes first (deterministic regardless of offset/clipping)
        var psfRadius = (int)Math.Ceiling(sigma * 4);
        var stars = new (double X, double Y, double Flux)[starCount];

        for (var s = 0; s < starCount; s++)
        {
            var baseX = rng.NextDouble() * (width - 2 * psfRadius) + psfRadius;
            var baseY = rng.NextDouble() * (height - 2 * psfRadius) + psfRadius;
            var magnitude = 5.0 + rng.NextDouble() * 7.0;
            stars[s] = (baseX + offsetX, baseY + offsetY,
                10000.0 * Math.Pow(10, -0.4 * (magnitude - 5.0)) * exposureSeconds);
        }

        // Apply per-frame seeing centroid jitter (atmospheric turbulence)
        // Short-exposure centroid wander: sigma_jitter = seeing_sigma / sqrt(exposure)
        // This models the residual tip-tilt after exposure averaging
        if (seeingJitterRng is not null && seeingFwhmPixels > 0 && exposureSeconds > 0)
        {
            var seeingSigmaPixels = seeingFwhmPixels / 2.3548;
            var jitterSigma = seeingSigmaPixels / Math.Sqrt(exposureSeconds);

            for (var s = 0; s < starCount; s++)
            {
                var (sx, sy, sf) = stars[s];
                // Box-Muller for Gaussian jitter
                var u1 = seeingJitterRng.NextDouble();
                var u2 = seeingJitterRng.NextDouble();
                var r = Math.Sqrt(-2.0 * Math.Log(Math.Max(u1, 1e-300)));
                var jitterX = r * Math.Cos(2.0 * Math.PI * u2) * jitterSigma;
                var jitterY = r * Math.Sin(2.0 * Math.PI * u2) * jitterSigma;
                stars[s] = (sx + jitterX, sy + jitterY, sf);
            }
        }

        // Render stars with shot noise (separate RNG, clipping differences don't affect positions).
        // Fully overcast (cloudCoverage >= 1.0) is a blackout: no star photons reach the
        // sensor at all. The partial-cloud path below deliberately caps attenuation at 90%
        // so bright stars survive a passing cloud: total cover needs this explicit gate.
        var renderStarCount = cloudCoverage >= 1.0 ? 0 : starCount;
        var shotRng = new Random(noiseSeed.HasValue ? noiseSeed.Value + 1 : seed + 2);
        var sigma2x2 = 2.0 * sigma * sigma;

        for (var s = 0; s < renderStarCount; s++)
        {
            var (starX, starY, flux) = stars[s];
            var normalization = flux / (Math.PI * sigma2x2);

            var xMin = Math.Max(0, (int)(starX - psfRadius));
            var xMax = Math.Min(width - 1, (int)(starX + psfRadius));
            var yMin = Math.Max(0, (int)(starY - psfRadius));
            var yMax = Math.Min(height - 1, (int)(starY + psfRadius));

            for (var y = yMin; y <= yMax; y++)
            {
                var dy = y - starY;
                for (var x = xMin; x <= xMax; x++)
                {
                    var dx = x - starX;
                    var r2 = dx * dx + dy * dy;
                    var value = normalization * Math.Exp(-r2 / sigma2x2);

                    // Add Poisson-like shot noise
                    var noisy = value + Math.Sqrt(Math.Max(0, value)) * shotRng.NextDouble() * 0.5;
                    data[y, x] += (float)noisy;
                }
            }
        }

        // Inject hot pixels at random positions
        if (hotPixelCount > 0)
        {
            var hotRng = new Random(seed + 9999);
            for (var i = 0; i < hotPixelCount; i++)
            {
                var hx = hotRng.Next(width);
                var hy = hotRng.Next(height);
                data[hy, hx] = (float)maxADU;
            }
        }

        // Apply cloud coverage: attenuate stars and add diffuse glow
        ApplyCloud(data, cloudCoverage, cloudGlow * exposureSeconds, cloudSeed, cloudLayer);

        return data;
    }

    /// <summary>
    /// Renders a synthetic star field using catalog star positions projected onto the sensor.
    /// When <paramref name="stars"/> is empty, falls back to random star generation.
    /// </summary>
    public static float[,] Render(
        int width,
        int height,
        double defocusSteps,
        ReadOnlySpan<ProjectedStar> stars,
        double offsetX = 0,
        double offsetY = 0,
        double hyperbolaA = 2.0,
        double hyperbolaB = 50.0,
        double exposureSeconds = 1.0,
        double skyBackground = 100.0,
        double readNoise = 5.0,
        int seed = 42,
        int hotPixelCount = 0,
        double maxADU = 4096.0,
        double seeingArcsec = 0.0,
        double pixelScaleArcsec = 1.5,
        Random? seeingJitterRng = null,
        int? noiseSeed = null,
        double cloudCoverage = 0.0,
        int cloudSeed = 77,
        double cloudGlow = 200.0,
        CloudLayer cloudLayer = CloudLayer.Altocumulus,
        double apertureScaleFactor = 1.0,
        float[,]? dest = null)
    {
        if (stars.IsEmpty)
        {
            return Render(width, height, defocusSteps, offsetX, offsetY,
                hyperbolaA, hyperbolaB, exposureSeconds, skyBackground, readNoise,
                starCount: 50, seed, hotPixelCount, maxADU, seeingArcsec, pixelScaleArcsec,
                seeingJitterRng, noiseSeed, cloudCoverage, cloudSeed, cloudGlow, cloudLayer: cloudLayer, dest: dest);
        }

        var data = dest ?? new float[height, width];

        // FWHM from defocus via hyperbola
        var opticalFwhm = hyperbolaA * Math.Cosh(Asinh(defocusSteps / hyperbolaB));
        var seeingFwhmPixels = seeingArcsec > 0 && pixelScaleArcsec > 0
            ? seeingArcsec / pixelScaleArcsec
            : 0.0;
        var fwhm = Math.Sqrt(opticalFwhm * opticalFwhm + seeingFwhmPixels * seeingFwhmPixels);
        var sigma = fwhm / 2.3548;

        // Sky background -- inline xorshift32 (see FillBackground for rationale).
        var skyLevel = skyBackground * exposureSeconds;
        FillBackground(data, height, width, skyLevel, readNoise,
            seed: noiseSeed ?? (seed + 1));

        // Build star array from catalog projections with offset applied.
        // Flux scales with collecting area (aperture^2), referenced to the
        // legacy 50mm reference aperture: a 200mm OTA at f/3 gathers 16x more
        // photons than a 50mm mini-guider at the same exposure, so a mag-10
        // star is bright on the bigger scope and invisible on the smaller one
        // at 100ms. Without this, the synth would draw mag-12 stars below the
        // detection floor regardless of aperture, and FindStarsAsync would
        // hand the plate solver 30 detections against 600 projected catalog
        // stars - the lopsided ratio that drove rungs 3+ to time out.
        var psfRadius = (int)Math.Ceiling(sigma * 4);
        var starArray = new (double X, double Y, double Flux)[stars.Length];
        for (var s = 0; s < stars.Length; s++)
        {
            var star = stars[s];
            var flux = 10000.0 * Math.Pow(10, -0.4 * (star.Magnitude - 5.0)) * exposureSeconds * apertureScaleFactor;
            starArray[s] = (star.PixelX + offsetX, star.PixelY + offsetY, flux);
        }

        // Apply seeing jitter
        if (seeingJitterRng is not null && seeingFwhmPixels > 0 && exposureSeconds > 0)
        {
            var seeingSigmaPixels = seeingFwhmPixels / 2.3548;
            var jitterSigma = seeingSigmaPixels / Math.Sqrt(exposureSeconds);

            for (var s = 0; s < starArray.Length; s++)
            {
                var (sx, sy, sf) = starArray[s];
                var u1 = seeingJitterRng.NextDouble();
                var u2 = seeingJitterRng.NextDouble();
                var r = Math.Sqrt(-2.0 * Math.Log(Math.Max(u1, 1e-300)));
                var jitterX = r * Math.Cos(2.0 * Math.PI * u2) * jitterSigma;
                var jitterY = r * Math.Sin(2.0 * Math.PI * u2) * jitterSigma;
                starArray[s] = (sx + jitterX, sy + jitterY, sf);
            }
        }

        // Render stars with shot noise. Fully overcast (cloudCoverage >= 1.0) is a blackout:
        // no star photons reach the sensor (the partial-cloud attenuation caps at 90%, so
        // bright stars deliberately survive anything short of total cover).
        var renderStarCount = cloudCoverage >= 1.0 ? 0 : starArray.Length;
        var shotRng = new Random(noiseSeed.HasValue ? noiseSeed.Value + 1 : seed + 2);
        var sigma2x2 = 2.0 * sigma * sigma;

        for (var s = 0; s < renderStarCount; s++)
        {
            var (starX, starY, flux) = starArray[s];
            var normalization = flux / (Math.PI * sigma2x2);

            var xMin = Math.Max(0, (int)(starX - psfRadius));
            var xMax = Math.Min(width - 1, (int)(starX + psfRadius));
            var yMin = Math.Max(0, (int)(starY - psfRadius));
            var yMax = Math.Min(height - 1, (int)(starY + psfRadius));

            for (var y = yMin; y <= yMax; y++)
            {
                var dy = y - starY;
                for (var x = xMin; x <= xMax; x++)
                {
                    var dx = x - starX;
                    var r2 = dx * dx + dy * dy;
                    var value = normalization * Math.Exp(-r2 / sigma2x2);
                    var noisy = value + Math.Sqrt(Math.Max(0, value)) * shotRng.NextDouble() * 0.5;
                    data[y, x] += (float)noisy;
                }
            }
        }

        // Inject hot pixels
        if (hotPixelCount > 0)
        {
            var hotRng = new Random(seed + 9999);
            for (var i = 0; i < hotPixelCount; i++)
            {
                var hx = hotRng.Next(width);
                var hy = hotRng.Next(height);
                data[hy, hx] = (float)maxADU;
            }
        }

        // Apply cloud coverage
        ApplyCloud(data, cloudCoverage, cloudGlow * exposureSeconds, cloudSeed, cloudLayer);

        return data;
    }

    /// <summary>
    /// SNR-derived faintest magnitude that will produce a peak per-pixel value above
    /// <paramref name="snrThreshold"/> * <paramref name="readNoise"/>, i.e. the same
    /// threshold <see cref="Imaging.Image.FindStarsAsync"/> uses to decide whether a
    /// candidate is a real star (snrMin = 5 by default). Picking the synth's magnitude
    /// cutoff from the same condition keeps "stars I render" aligned with "stars the
    /// detector can find", without it the synth happily draws mag-12 stars at SNR<<1
    /// and the catalog plate solver gets handed 600 projected vs 30 detected,
    /// quadrupling its match-search work for no actual signal.
    /// </summary>
    /// <param name="apertureScaleFactor">Collecting-area scale, (apertureMm/50)^2.
    /// 1.0 = legacy 50mm reference (backwards-compatible default for tests that
    /// don't set Aperture).</param>
    /// <param name="exposureSeconds">Exposure time in seconds.</param>
    /// <param name="fwhmPixels">Star PSF FWHM in pixels (in-focus value; matches
    /// <c>hyperbolaA</c> in the renderer overloads).</param>
    /// <param name="readNoise">Read noise sigma in ADU.</param>
    /// <param name="snrThreshold">SNR floor matching the detector. Default 5
    /// matches FindStarsAsync's snrMin.</param>
    /// <returns>Faintest visual magnitude that clears the detection floor.</returns>
    public static double DetectabilityMagCutoff(
        double apertureScaleFactor,
        double exposureSeconds,
        double fwhmPixels = 2.0,
        double readNoise = 5.0,
        double snrThreshold = 5.0)
        // Forwards to the shared model so the fake renderer and the session's obstruction oracle
        // share one detectability formula (extracted to Astrometry.StarDetectionModel).
        => Astrometry.StarDetectionModel.DetectabilityMagCutoff(
            apertureScaleFactor, exposureSeconds, fwhmPixels, readNoise, snrThreshold);

    /// <summary>
    /// Projects catalog stars from the celestial object database onto sensor pixel coordinates
    /// using gnomonic (TAN) projection centered on the target.
    /// </summary>
    /// <param name="targetRA">Target center RA in hours (J2000).</param>
    /// <param name="targetDec">Target center Dec in degrees (J2000).</param>
    /// <param name="focalLengthMm">Telescope focal length in mm.</param>
    /// <param name="pixelSizeUm">Camera pixel size in micrometers.</param>
    /// <param name="width">Sensor width in pixels.</param>
    /// <param name="height">Sensor height in pixels.</param>
    /// <param name="db">Celestial object database with Tycho-2 star data.</param>
    /// <param name="magnitudeCutoff">Faintest magnitude to include. Stars fainter than this are skipped.
    /// Default 12.0 matches Tycho-2 completeness. For short exposures (&lt;5s), use ~8–10.</param>
    /// <param name="rotationDeg">Camera roll angle in degrees: the standard coordinates are rotated
    /// by this angle before pixel mapping, modelling a camera that is not aligned north-up
    /// (every real guide cam). 0 = north-up (the previous behaviour).</param>
    /// <returns>List of stars projected to pixel coordinates within sensor bounds.</returns>
    public static List<ProjectedStar> ProjectCatalogStars(
        double targetRA,
        double targetDec,
        double focalLengthMm,
        double pixelSizeUm,
        int width,
        int height,
        ICelestialObjectDB db,
        double magnitudeCutoff = 12.0,
        double rotationDeg = 0.0)
    {
        const double Deg2Rad = Math.PI / 180.0;
        const double Rad2Arcsec = 206264.806;

        var rotRad = rotationDeg * Deg2Rad;
        var cosRot = Math.Cos(rotRad);
        var sinRot = Math.Sin(rotRad);

        // Pixel scale in arcsec/pixel
        var pixelScaleArcsec = Rad2Arcsec * (pixelSizeUm * 1e-3) / focalLengthMm;

        // FOV in degrees (with margin for stars whose PSF extends into frame)
        var fovWidthDeg = width * pixelScaleArcsec / 3600.0;
        var fovHeightDeg = height * pixelScaleArcsec / 3600.0;
        var searchRadiusDeg = Math.Sqrt(fovWidthDeg * fovWidthDeg + fovHeightDeg * fovHeightDeg) / 2.0 + 0.1;

        // Center in radians
        var ra0Rad = targetRA * 15.0 * Deg2Rad; // hours → degrees → radians
        var dec0Rad = targetDec * Deg2Rad;
        var sinDec0 = Math.Sin(dec0Rad);
        var cosDec0 = Math.Cos(dec0Rad);

        // Project each star onto the sensor. The catalog cell-walk + dedup + star/NaN filter is shared
        // with the session's obstruction oracle via CatalogStarCounter.EnumerateFieldStars, so fake
        // rendering and the oracle enumerate the same catalog the same way (feedback_one_path).
        var result = new List<ProjectedStar>();
        var halfW = width / 2.0;
        var halfH = height / 2.0;

        foreach (var obj in Astrometry.Catalogs.CatalogStarCounter.EnumerateFieldStars(db, targetRA, targetDec, searchRadiusDeg))
        {
            var mag = (double)obj.V_Mag;
            if (mag > magnitudeCutoff)
            {
                continue;
            }
            var raRad = obj.RA * 15.0 * Deg2Rad;
            var decRad = obj.Dec * Deg2Rad;

            // Gnomonic (TAN) projection
            var sinDec = Math.Sin(decRad);
            var cosDec = Math.Cos(decRad);
            var deltaRA = raRad - ra0Rad;
            var cosC = sinDec0 * sinDec + cosDec0 * cosDec * Math.Cos(deltaRA);

            if (cosC <= 0)
            {
                continue; // Behind the tangent plane
            }

            // Standard coordinates in radians
            var xi = cosDec * Math.Sin(deltaRA) / cosC;
            var eta = (cosDec0 * sinDec - sinDec0 * cosDec * Math.Cos(deltaRA)) / cosC;

            // Camera roll: rotate the tangent-plane coordinates by the camera angle
            var xiRot = xi * cosRot - eta * sinRot;
            var etaRot = xi * sinRot + eta * cosRot;

            // Convert to pixels (xi positive = East = -X in standard image orientation)
            var pixelX = halfW - xiRot * Rad2Arcsec / pixelScaleArcsec;
            var pixelY = halfH - etaRot * Rad2Arcsec / pixelScaleArcsec;

            // Keep stars within sensor bounds (with small margin for PSF)
            if (pixelX >= -20 && pixelX < width + 20 && pixelY >= -20 && pixelY < height + 20)
            {
                var bv = Half.IsNaN(obj.BMinusV) ? 0.65 : (double)obj.BMinusV;
                result.Add(new ProjectedStar(pixelX, pixelY, mag, obj.RA, (double)obj.Dec, bv));
            }
        }

        return result;
    }

    /// <summary>
    /// Generates a cloud opacity map using multi-octave value noise.
    /// Produces soft, streaky cloud patches that partially obscure stars
    /// and add diffuse background glow: matching real thin/medium cloud behaviour.
    /// </summary>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="coverage">Cloud coverage fraction (0.0 = clear, 1.0 = overcast). Controls threshold.</param>
    /// <param name="seed">Random seed for deterministic cloud patterns.</param>
    /// <returns>Float array [height, width] with opacity values in [0, 1].</returns>
    internal static float[,] GenerateCloudMap(int width, int height, double coverage, int seed,
        CloudLayer layer = CloudLayer.Altocumulus)
    {
        var profile = CloudLayerProfile.For(layer);
        var map = new float[height, width];
        if (coverage <= 0)
        {
            return map;
        }

        // Multi-octave value noise with anisotropic scaling for streaky clouds.
        // Each octave uses its own random grid at a different frequency.
        var rng = new Random(seed);
        var octaves = profile.Octaves;
        var stretchX = profile.StretchX; // horizontal stretch, drawn out along the wind

        // Accumulate weighted octaves into a float buffer
        var noise = new double[height, width];
        var totalWeight = 0.0;
        var cellSize = profile.CellSize; // coarse first octave; large cloud features
        var weight = 1.0;

        for (var oct = 0; oct < octaves; oct++)
        {
            // Grid dimensions for this octave
            var gw = (int)(width / (cellSize * stretchX)) + 2;
            var gh = (int)(height / cellSize) + 2;
            var grid = new double[gh, gw];
            for (var gy = 0; gy < gh; gy++)
            {
                for (var gx = 0; gx < gw; gx++)
                {
                    grid[gy, gx] = rng.NextDouble();
                }
            }

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var gx = x / (cellSize * stretchX);
                    var gy = y / cellSize;

                    var gxi = Math.Min((int)gx, gw - 2);
                    var gyi = Math.Min((int)gy, gh - 2);
                    var fx = gx - gxi;
                    var fy = gy - gyi;

                    // Hermite smoothstep
                    fx = fx * fx * (3 - 2 * fx);
                    fy = fy * fy * (3 - 2 * fy);

                    var v = grid[gyi, gxi] * (1 - fx) * (1 - fy)
                          + grid[gyi, gxi + 1] * fx * (1 - fy)
                          + grid[gyi + 1, gxi] * (1 - fx) * fy
                          + grid[gyi + 1, gxi + 1] * fx * fy;

                    noise[y, x] += v * weight;
                }
            }

            totalWeight += weight;
            cellSize *= 0.5;   // double frequency
            weight *= 0.5;     // halve amplitude
        }

        // Normalize and threshold.
        //
        // The threshold sets WHAT FRACTION of the sky is covered; the softness sets how fast a patch
        // goes from clear to opaque at its edge. Those are separate facts and the divisor must be the
        // second one. It used to be `1.0 - threshold`, which is just `coverage` again -- so the ramp
        // FLATTENED as coverage rose, and the model was not monotonic in its own parameter: at
        // coverage 1.0 the opacity reduced to the raw noise (mean ~0.5, i.e. half-attenuation),
        // strictly LESS obscuring than the steep ramp at coverage 0.5.
        //
        // Measured end to end on the imaging path (detected stars against a clear-sky baseline of 41):
        // coverage 0.5 -> 19 stars, then 0.6 -> 25, and 0.7/0.8/0.9/0.95 all -> 26, before falling off
        // a cliff to 0 at exactly 1.0 where ApplyUniformOvercast takes over. More cloud, more stars.
        // Everything from 0.6 up sat on that 0.634 plateau, which is why a session test asking for a
        // 40% star-count drop at coverage 0.8 could never see one, and why two guider tests had
        // already been moved to a hard 1.0 with a comment about "partial cloud attenuation" rather
        // than the parameter being fixed.
        //
        // With a fixed softness the covered region actually closes over as coverage rises, 1.0 becomes
        // continuous with 0.95 instead of a cliff, and the parameter means what its name says.
        var edgeSoftness = profile.EdgeSoftness;
        var threshold = 1.0 - coverage;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = noise[y, x] / totalWeight;
                map[y, x] = (float)Math.Clamp((v - threshold) / edgeSoftness, 0, 1);
            }
        }

        return map;
    }

    /// <summary>
    /// Puts the cloud <paramref name="coverage"/> asks for over a rendered image: none at 0, patches below 1, a featureless deck from 1 on.
    /// The one place every renderer's cloud comes from.
    /// </summary>
    private static void ApplyCloud(float[,] data, double coverage, double glow, int seed, CloudLayer layer)
    {
        if (coverage >= 1.0)
        {
            ApplyUniformOvercast(data, glow);
        }
        else if (coverage > 0)
        {
            ApplyCloudMap(data, GenerateCloudMap(data.GetLength(1), data.GetLength(0), coverage, seed, layer), glow, seed, layer);
        }
    }

    /// <summary>
    /// Applies a cloud map to a rendered image: attenuates star flux and adds diffuse glow.
    /// </summary>
    /// <param name="data">Image data array to modify in-place.</param>
    /// <param name="cloudMap">Cloud opacity map [0=clear, 1=opaque].</param>
    /// <param name="cloudGlow">Background glow added where clouds are present (scattered light, in ADU).</param>
    /// <param name="seed">Seed for the glow's shot noise, so a frame stays reproducible.</param>
    internal static void ApplyCloudMap(float[,] data, float[,] cloudMap, double cloudGlow, int seed,
        CloudLayer layer = CloudLayer.Altocumulus)
    {
        var height = data.GetLength(0);
        var width = data.GetLength(1);
        var rng = new Random(seed);
        var profile = CloudLayerProfile.For(layer);
        var glowCeiling = cloudGlow * profile.GlowScale;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var opacity = cloudMap[y, x];
                if (opacity > 0)
                {
                    // Attenuate signal (stars + sky) and add cloud glow.
                    //
                    // The glow is tied to what the cloud actually EXTINGUISHED (`1 - transmission`),
                    // not to opacity directly. Ramping it linearly while extinction falls
                    // exponentially takes light out faster than it puts it back, so a thin edge went
                    // DARKER than clear sky -- 701 ADU at opacity 0.2 against a 1000 ADU sky, a dip
                    // that rendered as a hard black rim around every patch. Cloud is not a hole.
                    // Tied this way the brightness rises monotonically from sky to full glow and the
                    // rim cannot exist.
                    var glow = glowCeiling * (1.0 - Math.Exp(-profile.OpticalDepth * opacity));

                    // The glow is SCATTERED LIGHT, so it arrives as photons and carries its own shot
                    // noise. That term is what actually costs a detection, and leaving it out is why
                    // a uniformly overcast frame used to detect as many stars as a clear one: this
                    // runs AFTER FillBackground, so the image already has its noise baked in, and a
                    // multiply-plus-constant then scales signal and noise TOGETHER -- SNR, and with
                    // it the star count, comes out unchanged no matter how opaque the cloud. Only
                    // PATCHY cloud ever cost anything, via the spatial structure rather than the
                    // extinction. Measured on the imaging path against a 41-star clear baseline,
                    // uniform opacity at coverage 0.9 detected 38.
                    // Uniform in +/-sqrt(glow) to match FillBackground's uniform-band convention
                    // rather than mixing a Gaussian in here; sigma is ~0.58*sqrt(glow).
                    var shot = glow > 0 ? (rng.NextDouble() * 2.0 - 1.0) * Math.Sqrt(glow) : 0.0;

                    // Beer-Lambert, not a linear cap. This used to be `1.0 - opacity * 0.9`, which
                    // bottoms out at 10% transmission -- only 2.5 magnitudes of extinction, so the
                    // brightest stars punched through however opaque the cloud was, and the star
                    // count stopped responding to coverage well before overcast. That is what the
                    // "partial cloud attenuation caps at 90% and lets the brightest star through"
                    // comments in the guider tests were describing, and why they had to reach for a
                    // hard 1.0 (a different branch entirely, which renders no stars at all) to get a
                    // starless frame. Optical depth makes extinction deepen continuously instead:
                    // exp(-6) is ~6.5 mag at full opacity, so a fully closed deck is starless on its
                    // own and 1.0 is no longer a cliff.
                    var transmission = Math.Exp(-profile.OpticalDepth * opacity);

                    data[y, x] = (float)Math.Max(0.0, data[y, x] * transmission + glow + shot);
                }
            }
        }
    }

    /// <summary>
    /// Fully-overcast sky (coverage >= 1.0): attenuates everything by the same 90% cap the
    /// partial-cloud path uses and adds a UNIFORM glow. The textured cloud map is deliberately
    /// not used here: its glow knots read as SNR ~4 pseudo-stars to a centroid tracker, but a
    /// solid deck is featureless.
    /// </summary>
    /// <param name="data">Image data array to modify in-place.</param>
    /// <param name="cloudGlow">Uniform glow added everywhere (scattered light, in ADU).</param>
    internal static void ApplyUniformOvercast(float[,] data, double cloudGlow)
    {
        var height = data.GetLength(0);
        var width = data.GetLength(1);

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                data[y, x] = (float)(data[y, x] * 0.1 + cloudGlow);
            }
        }
    }

    private static double Asinh(double x) => Math.Log(x + Math.Sqrt(x * x + 1));

    // Tiled noise cache. Generating noise for a 61 MP frame is compute-bound (the prior
    // per-pixel Random.NextDouble path took ~190 ms; even an inline xorshift32 still
    // hits ~105 ms because it does ~10 ops/pixel). Memcpy on Snapdragon X / desktop
    // x64 is ~10 GB/s -- writing 244 MB of float per frame has a ~25 ms hard floor
    // regardless of how the bytes are produced. We get to that floor by pre-baking
    // a small set of noise tiles once per (skyLevel, readNoise) and copying them in.
    //
    // Two tiles + per-block tile pick from the per-frame seed gives frame-to-frame
    // variation (different blocks pick different tiles) without re-computing noise.
    // 1024 x 1024 tile = 4 MB -- fits comfortably in L2 on every modern target,
    // so the source side of the memcpy is cache-resident.
    private const int NoiseTileSize = 1024;
    private const int NoiseTileCount = 2;
    private static readonly Lock _noiseTilesLock = new(); // serializes rebuilding the single-slot static noise-tile cache when (skyLevel, readNoise) changes; concurrent fake cameras can race the check-then-fill, and there is no result to hand off, only a shared slot to protect
    private static float[][]? _noiseTilesCached;
    private static double _noiseTilesSkyLevel = double.NaN;
    private static double _noiseTilesReadNoise = double.NaN;

    /// <summary>
    /// Fills <paramref name="data"/> with skyLevel + uniform noise in [0, readNoise).
    /// Uses cached tiles + memcpy for the hot path; falls back to inline xorshift32
    /// for small images where the tile machinery is overhead.
    /// </summary>
    /// <remarks>
    /// Distribution is uniform, matching the prior <see cref="Random.NextDouble"/>
    /// implementation (real CMOS read noise is Gaussian, but the renderer never
    /// modelled that). Determinism preserved: same (skyLevel, readNoise, seed) ->
    /// bit-identical output.
    /// </remarks>
    private static void FillBackground(float[,] data, int height, int width, double skyLevel, double readNoise, int seed)
    {
        // GetArrayDataReference on a multi-dim array returns ref byte; reinterpret to ref float.
        ref var firstByte = ref MemoryMarshal.GetArrayDataReference(data);
        ref var firstFloat = ref Unsafe.As<byte, float>(ref firstByte);
        var span = MemoryMarshal.CreateSpan(ref firstFloat, height * width);

        // Below the tile size in either dimension, the per-block setup overhead
        // exceeds the memcpy win -- just xorshift inline.
        if (width < NoiseTileSize || height < NoiseTileSize)
        {
            FillWithXorshift(span, skyLevel, readNoise, seed);
            return;
        }

        var tiles = GetOrGenerateNoiseTiles(skyLevel, readNoise);
        var tileMask = NoiseTileCount - 1; // requires power-of-two NoiseTileCount; 2 satisfies this
        var pickState = (uint)seed | 1u;

        for (var by = 0; by < height; by += NoiseTileSize)
        {
            var rowsToCopy = Math.Min(NoiseTileSize, height - by);
            for (var bx = 0; bx < width; bx += NoiseTileSize)
            {
                var colsToCopy = Math.Min(NoiseTileSize, width - bx);

                // Step xorshift to pick the tile for this block; per-frame seed varies
                // which tile lands where, so frame-to-frame noise is not bit-identical.
                pickState ^= pickState << 13;
                pickState ^= pickState >> 17;
                pickState ^= pickState << 5;
                var tile = tiles[pickState & tileMask];

                // Copy each row of the block from the tile into dest at (bx, by).
                for (var row = 0; row < rowsToCopy; row++)
                {
                    var srcStart = row * NoiseTileSize;
                    var dstStart = (by + row) * width + bx;
                    tile.AsSpan(srcStart, colsToCopy).CopyTo(span.Slice(dstStart, colsToCopy));
                }
            }
        }
    }

    /// <summary>Inline xorshift32 fill; used for small images and to bake noise tiles.</summary>
    private static void FillWithXorshift(Span<float> span, double skyLevel, double readNoise, int seed)
    {
        var skyF = (float)skyLevel;
        // Map uint32 -> [0, readNoise). 4294967296.0 = 2^32.
        var noiseScale = (float)(readNoise / 4294967296.0);
        var state = (uint)seed | 1u;
        for (var i = 0; i < span.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            span[i] = skyF + state * noiseScale;
        }
    }

    /// <summary>
    /// Returns the cached noise tiles for (skyLevel, readNoise), generating them on first
    /// use. Cache is single-slot: when (skyLevel, readNoise) changes the tiles are rebuilt.
    /// FakeCameraDriver normally holds these stable across frames so the cache is warm.
    /// </summary>
    private static float[][] GetOrGenerateNoiseTiles(double skyLevel, double readNoise)
    {
        if (_noiseTilesCached is { } cached && _noiseTilesSkyLevel == skyLevel && _noiseTilesReadNoise == readNoise)
        {
            return cached;
        }

        lock (_noiseTilesLock)
        {
            if (_noiseTilesCached is { } again && _noiseTilesSkyLevel == skyLevel && _noiseTilesReadNoise == readNoise)
            {
                return again;
            }

            var tiles = new float[NoiseTileCount][];
            for (var t = 0; t < NoiseTileCount; t++)
            {
                var tile = new float[NoiseTileSize * NoiseTileSize];
                // Distinct seeds -> distinct noise patterns across tiles.
                FillWithXorshift(tile, skyLevel, readNoise, seed: unchecked((int)(1u + (uint)t * 0x9E3779B1u)));
                tiles[t] = tile;
            }
            _noiseTilesSkyLevel = skyLevel;
            _noiseTilesReadNoise = readNoise;
            _noiseTilesCached = tiles;
            return tiles;
        }
    }

    /// <summary>
    /// Converts B-V color index to relative (R, G, B) flux ratios using
    /// the Ballesteros (2012) temperature approximation + Planck function at RGGB band centers.
    /// </summary>
    internal static (double R, double G, double B) BMinusVToRGB(double bv)
    {
        // Ballesteros 2012: T = 4600 × (1/(0.92×BV + 1.7) + 1/(0.92×BV + 0.62))
        var t = 4600.0 * (1.0 / (0.92 * bv + 1.7) + 1.0 / (0.92 * bv + 0.62));
        t = Math.Clamp(t, 2000, 40000);

        // Planck function ratio at band center wavelengths relative to V band (550nm)
        // B(λ,T) ∝ 1/(λ⁵ × (exp(hc/λkT) - 1))
        // We only need ratios, so the constant cancels
        var r = PlanckRatio(670e-9, 550e-9, t); // R band ~670nm
        var g = 1.0;                             // G band ~550nm (= V band)
        var b = PlanckRatio(450e-9, 550e-9, t); // B band ~450nm

        // Normalize so max channel = 1.0
        var max = Math.Max(r, Math.Max(g, b));
        return (r / max, g / max, b / max);
    }

    /// <summary>Ratio of Planck function at wavelength λ vs reference λ_ref.</summary>
    private static double PlanckRatio(double lambda, double lambdaRef, double temperature)
    {
        const double hc_over_k = 0.014387768775; // hc/k in m·K
        var expRef = Math.Exp(hc_over_k / (lambdaRef * temperature)) - 1.0;
        var expLam = Math.Exp(hc_over_k / (lambda * temperature)) - 1.0;
        var lambdaRatio = lambdaRef / lambda;
        // B(λ)/B(λ_ref) = (λ_ref/λ)^5 × (exp(hc/λ_ref·kT)-1) / (exp(hc/λ·kT)-1)
        return Math.Pow(lambdaRatio, 5) * expRef / expLam;
    }

    /// <summary>
    /// Renders a Bayer-encoded (RGGB) synthetic star field. Each pixel stores only one
    /// color channel based on its position in the 2x2 Bayer tile. The output is a single-channel
    /// float array that can be debayered by <see cref="Imaging.Image.DebayerAsync"/>.
    /// </summary>
    public static float[,] RenderBayer(
        int width,
        int height,
        double defocusSteps,
        ReadOnlySpan<ProjectedStar> stars,
        double offsetX = 0,
        double offsetY = 0,
        double exposureSeconds = 1.0,
        int noiseSeed = 42,
        double skyBackground = 100.0,
        double readNoise = 5.0,
        double hyperbolaA = 2.0,
        double hyperbolaB = 50.0,
        int bayerOffsetX = 0,
        int bayerOffsetY = 0,
        double apertureScaleFactor = 1.0,
        double cloudCoverage = 0.0,
        int cloudSeed = 77,
        double cloudGlow = 200.0,
        CloudLayer cloudLayer = CloudLayer.Altocumulus,
        float[,]? dest = null)
    {
        var data = dest ?? new float[height, width];

        // FWHM from defocus
        var fwhm = hyperbolaA * Math.Cosh(Asinh(defocusSteps / hyperbolaB));
        var sigma = fwhm / 2.3548;
        var sigma2x2 = 2.0 * sigma * sigma;
        var psfRadius = (int)Math.Ceiling(sigma * 4);

        // RGGB Bayer pattern: [R, G1] / [G2, B]
        // channel 0=R, 1=G, 2=B
        int BayerChannel(int x, int y)
        {
            var bx = (x + bayerOffsetX) & 1;
            var by = (y + bayerOffsetY) & 1;
            if (bx == 0 && by == 0) return 0; // R
            if (bx == 1 && by == 1) return 2; // B
            return 1; // G (both G1 and G2)
        }

        // Sky background with per-channel color (slightly blue sky)
        var bgRng = new Random(noiseSeed);
        var skyLevel = skyBackground * exposureSeconds;
        // Sky RGB ratios: slightly blue-shifted (moonless sky is bluer than green)
        const double skyR = 0.8, skyG = 1.0, skyB = 1.1;
        ReadOnlySpan<double> skyChannelRatios = [skyR, skyG, skyB];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var ch = BayerChannel(x, y);
                data[y, x] = (float)(skyLevel * skyChannelRatios[ch] + bgRng.NextDouble() * readNoise);
            }
        }

        // Render stars with Bayer-modulated PSF. A full overcast (cloudCoverage >= 1.0) lets none through, as in Render.
        var shotRng = new Random(noiseSeed + 1);
        var renderStarCount = cloudCoverage >= 1.0 ? 0 : stars.Length;

        for (var s = 0; s < renderStarCount; s++)
        {
            var star = stars[s];
            var starX = star.PixelX + offsetX;
            var starY = star.PixelY + offsetY;
            var flux = 10000.0 * Math.Pow(10, -0.4 * (star.Magnitude - 5.0)) * exposureSeconds * apertureScaleFactor;
            var normalization = flux / (Math.PI * sigma2x2);
            var (rRatio, gRatio, bRatio) = BMinusVToRGB(star.BMinusV);
            ReadOnlySpan<double> channelRatios = [rRatio, gRatio, bRatio];

            var xMin = Math.Max(0, (int)(starX - psfRadius));
            var xMax = Math.Min(width - 1, (int)(starX + psfRadius));
            var yMin = Math.Max(0, (int)(starY - psfRadius));
            var yMax = Math.Min(height - 1, (int)(starY + psfRadius));

            for (var y = yMin; y <= yMax; y++)
            {
                var dy = y - starY;
                for (var x = xMin; x <= xMax; x++)
                {
                    var dx = x - starX;
                    var r2 = dx * dx + dy * dy;
                    var value = normalization * Math.Exp(-r2 / sigma2x2);

                    // Modulate by Bayer channel color ratio
                    var ch = BayerChannel(x, y);
                    var coloredValue = value * channelRatios[ch];

                    // Shot noise
                    var noisy = coloredValue + Math.Sqrt(Math.Max(0, coloredValue)) * shotRng.NextDouble() * 0.5;
                    data[y, x] += (float)noisy;
                }
            }
        }

        // A deck scatters every colour alike, so the mosaic takes the same cloud a mono frame does.
        ApplyCloud(data, cloudCoverage, cloudGlow * exposureSeconds, cloudSeed, cloudLayer);

        return data;
    }
}
