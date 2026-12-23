using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using TianWen.AI.Inference;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Degradation;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.StarRemoval;
using TianWen.Lib.Stat;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// TianWen's own star remover over a whole frame: one or more of the R2 line's ONNX models
/// (<c>docs/plans/star-remover-training.md</c>), each shown every tile in up to eight flips and quarter turns, their outputs
/// turned back and averaged, in overlapping windows blended by a triangle. A caller names the files (the shipped one is
/// R22 half's seed 0, opened by <see cref="TianWenStarRemover"/>), and each loads only against the contract beside it
/// (<see cref="ModelContract"/>), fed exactly as the shipped denoiser is (<see cref="N2nDenoiser.Feed"/>: the same graph
/// shape, an image and its per-pixel noise plane).
/// </summary>
/// <remarks>
/// <para><b>Why not <see cref="N2nLinearRunner"/>.</b> The denoiser's runner puts each chunk's median back after the net
/// (<c>RestoreLevel</c>), which corrects a denoiser's level prior and would put every removed star's light back as a haze
/// here. It also blends its chunks over a 32 px feather; the averaging read (E2, E3, E6) showed a star remover gains from
/// every extra view it is given, and a window predicts worst near its edge, where a star is cut and the padding invents
/// what lies past it.</para>
///
/// <para><b>The windows (<see cref="StarRemoverRunner"/>).</b> The tile's 16 px rim
/// (<see cref="AiNafnetInputs.StitchBorderPx"/>) is never used, as the scorer never reads it. Its interior is weighted by a
/// triangle rising from zero at the rim to one at the centre, and the windows step by half the interior, so two triangles
/// sum to one everywhere in the frame and each pixel is decided mostly by the window that sees it centrally: StarNet2's
/// tiling (reproduced exactly against its exe, 2026-10-18), on our tile. The frame is mirrored out by the rim plus a step
/// so its own edges get the same overlap.</para>
///
/// <para><b>The domain is the exporter's, as for the denoiser.</b> One whole-frame stretch
/// (<see cref="ChunkedNafnetRunner.ApplyInputStretch"/>), one noise calibration per channel
/// (<see cref="N2nLinearRunner.FrameNoise"/>), each window's plane from the very tile the net is fed
/// (<see cref="N2nLinearRunner.ChunkPlane"/>), averaging in the stretched domain where the models were averaged when E6 was
/// scored, then <see cref="Image.MtfUnstretch"/> back to the input's units. The canvas ring leaves as it came.</para>
///
/// <para><b>A context model (R15, #2702).</b> A model whose contract states a context (<see cref="ModelContract.ContextPx"/>,
/// <see cref="ModelRoles.Context"/>) is also fed, beside each window, the window's context and context plane by
/// <see cref="ContextWindow"/>'s rule, the exporter's own: cut from the stretched frame and from its frame-wide plane
/// (<see cref="N2nLinearRunner.FramePlane"/>), clamped at the frame's edge where the tile is mirrored, and turned with the
/// tile in every view (<see cref="StarRemoverRunner.ContextFeed"/>). A model without one is fed as before, in the same set.</para>
///
/// <para><b>Mono.</b> A mono frame is refused unless the caller asks for it to be put in all three channels
/// (<c>monoAsRgb</c>), the mean of the three outputs coming back. Until R7 every training session was one-shot colour;
/// R7's cache holds twelve real mono sessions put in all three channels this way (#2612) and R9c's eleven of them; R22
/// half's seed 0, which ships, was shown a third of each synthetic batch so (<c>--grey-share 0.33</c>). The shipped remover
/// asks for it, and a model of the R2 line run so is outside its training.</para>
/// </remarks>
public sealed class OnnxTianWenStarRemover : IStarRemover, IDisposable
{
    private readonly ImmutableArray<StarRemoverRunner.Model> _models;
    private readonly int _views;
    private readonly bool _monoAsRgb;
    private readonly double? _blackPointSigma;
    private readonly double? _blackPointQuantile;
    private readonly bool _wellCoveredStretch;
    private readonly ILogger? _logger;

    /// <summary>The depth every frame's black point is set by, in sky-noise sigma under each channel's median; null is
    /// each channel's minimum. It is the models' contracts' unless <see cref="Open"/> was given another.</summary>
    internal double? BlackPointSigma => _blackPointSigma;

    /// <summary>The quantile of each channel's pixels every frame's black point is set at (R11); null under the other two
    /// rules. Always the models' contracts', and dropped where <see cref="Open"/> was given a depth to measure with.</summary>
    internal double? BlackPointQuantile => _blackPointQuantile;

    /// <summary>Whether every frame's stretch statistics are read over its well-covered area alone
    /// (<see cref="WellCoveredStretch"/>). The models' contracts' unless <see cref="Open"/> was given another.</summary>
    internal bool WellCoveredStretch => _wellCoveredStretch;

    private OnnxTianWenStarRemover(ImmutableArray<StarRemoverRunner.Model> models, int views, bool monoAsRgb, double? blackPointSigma,
        double? blackPointQuantile, bool wellCoveredStretch, ILogger? logger)
    {
        _models = models;
        _views = views;
        _monoAsRgb = monoAsRgb;
        _blackPointSigma = blackPointSigma;
        _blackPointQuantile = blackPointQuantile;
        _wellCoveredStretch = wellCoveredStretch;
        _logger = logger;
    }

    public string Name => $"Star remover (TianWen R2, {_models.Length} model{(_models.Length == 1 ? "" : "s")} x {_views} view{(_views == 1 ? "" : "s")})";

    /// <summary>These models dig under the stars they take, so the split fills the digs after them (<c>DigFill</c>, #2204).
    /// The step is the split's (<c>NarrowbandCombination.SplitStarsAsync</c>), never run in here: <see cref="EnhanceAsync"/>
    /// hands back the models' own output.</summary>
    public bool TakesDigFill => true;

    /// <summary>A star as bright as Antares is far larger than anything these models were shown whole, and they leave a stump of
    /// it, so the split takes the giants out by measurement before them (<c>GiantStarRemoval</c>).</summary>
    public bool TakesGiantStep => true;

    /// <summary>
    /// The views a model sees when none are asked for: the tile and its mirror. Measured on R7 (2026-12-03,
    /// docs/plans/star-remover-training.md, "R7's views, its seeds averaged, and StarXTerminator's tile overlap"): on the
    /// scorecard's Lagoon master and its planted copies, 1, 2, 4
    /// and 8 views read the same within a point (planted stars left 55.85, 55.15, 55.6 and 56.05 % on the mean of its
    /// seeds; the broad light 0.745 to 0.78), and alike at 1:1, while 8 views take about three to four times as long as 2 (31 s against 99 s on the scored master). The windows'
    /// overlap, not the views, is what keeps the tiles' seams out, and it does not change.
    /// </summary>
    public const int DefaultViews = 2;

    /// <summary>
    /// Opens every model against the contract beside it and refuses the set when one does not match, so a run never
    /// starts on a model it cannot finish with. <paramref name="views"/> is how many of a tile's eight flips and quarter
    /// turns each model sees: 1, 2 (a mirror, <see cref="DefaultViews"/>), 4 (the turns) or 8.
    /// </summary>
    /// <remarks>
    /// <para><b>The stretch's black point is the models' own.</b> Each contract says how its model's tiles were stretched
    /// (<see cref="ModelContract.StretchBlackPointSigma"/>: so many sky-noise sigma under each channel's median, or the
    /// channel's minimum where it is silent), and the frame is stretched that way. The models of one set are averaged in
    /// one stretched frame, so they must agree on it.</para>
    /// <para><paramref name="blackPointSigma"/> overrides that and runs the models OUTSIDE the domain their contracts
    /// state. It exists for measurement (a model trained from the minimum, read at a fixed depth: #2309's reads), is
    /// said in the log, and is no way to use a model.</para>
    /// <para>The stretch area is the models' own the same way (<see cref="ModelContract.StretchWellCovered"/>), and
    /// <paramref name="wellCoveredStretch"/> overrides it for the same purpose and with the same warning.</para>
    /// </remarks>
    public static OnnxTianWenStarRemover Open(IReadOnlyList<string> modelPaths, int views = DefaultViews, bool monoAsRgb = false, ILogger? logger = null,
        double? blackPointSigma = null, bool? wellCoveredStretch = null)
    {
        if (modelPaths.Count == 0)
        {
            throw new ArgumentException("at least one model is needed", nameof(modelPaths));
        }
        if (views is not (1 or 2 or 4 or 8))
        {
            throw new ArgumentOutOfRangeException(nameof(views), views, "views must be 1, 2, 4 or 8");
        }
        if (blackPointSigma is { } given && !(double.IsFinite(given) && given > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(blackPointSigma), blackPointSigma, "a black point's depth is a number of sigma over 0");
        }
        var models = ImmutableArray.CreateBuilder<StarRemoverRunner.Model>(modelPaths.Count);
        var trainedBlackPoints = new List<double?>(modelPaths.Count);
        var trainedQuantiles = new List<double?>(modelPaths.Count);
        var trainedAreas = new List<bool>(modelPaths.Count);
        try
        {
            foreach (var path in modelPaths)
            {
                var file = Path.GetFileName(path);
                var contract = ModelContract.LoadBeside(path);
                using var options = ExecutionProviderResolver.CreateSessionOptions(deviceId: 0, logger: logger);
                var session = new InferenceSession(path, options);
                // A context model (R15) and a catalogue model (R16) take more inputs, each found by the role its contract gives it;
                // any other takes the image and its plane, told apart by their channels as before.
                var withContext = contract.InputFor(ModelRoles.Context) is not null;
                var withCatalogue = contract.InputFor(ModelRoles.Catalogue) is not null;
                if (!withContext && !withCatalogue && !OnnxIoNames.IsImagePlusPlane(session))
                {
                    session.Dispose();
                    throw new NotSupportedException($"{file}: a star remover here takes an image and its noise plane; this graph does not.");
                }
                var problems = contract.Check(path, Feed(contract.StretchBlackPointSigma, contract.ContextPx, contract.ContextDown, withCatalogue) with
                    {
                        StretchWellCovered = contract.StretchWellCovered == true,
                        StretchBlackPointQuantile = contract.StretchBlackPointQuantile,
                    },
                    ModelGraph.From(session));
                if (problems.Length > 0)
                {
                    session.Dispose();
                    throw ModelContractException.Refused(file, ModelContract.PathBeside(path), problems);
                }
                string imageInput, planeInput, output;
                StarRemoverRunner.ModelContext? modelContext = null;
                StarRemoverRunner.ModelCatalogue? modelCatalogue = null;
                if (withContext || withCatalogue)
                {
                    // The check above has held every role to a graph input and the window to a context, so none is missing here.
                    if (contract.InputFor(ModelRoles.Image) is not { } image || contract.InputFor(ModelRoles.Plane) is not { } plane)
                    {
                        session.Dispose();
                        throw new InvalidOperationException($"{file}: its contract passed its check without the image and plane inputs it needs");
                    }
                    (imageInput, planeInput, output) = (image.Name, plane.Name, contract.Output);
                    if (withContext)
                    {
                        if (contract.InputFor(ModelRoles.Context) is not { } context || contract.InputFor(ModelRoles.ContextPlane) is not { } contextPlane
                            || contract.ContextPx is not { } contextPx || contract.ContextDown is not { } contextDown)
                        {
                            session.Dispose();
                            throw new InvalidOperationException($"{file}: its contract passed its check without every context input it needs");
                        }
                        modelContext = new StarRemoverRunner.ModelContext(context.Name, contextPlane.Name, contextPx, contextDown);
                    }
                    if (contract.InputFor(ModelRoles.Catalogue) is { } catalogue)
                    {
                        modelCatalogue = new StarRemoverRunner.ModelCatalogue(catalogue.Name, contract.CatalogueBlankShare ?? 0.0);
                    }
                }
                else
                {
                    (imageInput, planeInput, output) = OnnxIoNames.ImagePlusPlane(session);
                }
                var (height, width) = OnnxIoNames.ImageInputTileSize(session, imageInput);
                if (height is not { } tile || width != tile)
                {
                    session.Dispose();
                    throw new NotSupportedException($"{file}: the graph must declare a fixed square tile, got {height?.ToString() ?? "dynamic"} x {width?.ToString() ?? "dynamic"}.");
                }
                models.Add(new StarRemoverRunner.Model(file, session, imageInput, planeInput, output, tile, modelContext, modelCatalogue));
                trainedBlackPoints.Add(contract.StretchBlackPointSigma);
                trainedQuantiles.Add(contract.StretchBlackPointQuantile);
                trainedAreas.Add(contract.StretchWellCovered == true);
                logger?.LogInformation("OnnxTianWenStarRemover: {Model} matches its contract (weights {Sha}), tile {Tile}, black point {BlackPoint}",
                    file, contract.OnnxSha256, tile, StarRemoverRunner.DescribeBlackPoint(contract.StretchBlackPointSigma, contract.StretchBlackPointQuantile));
            }
            if (models.Select(static m => m.Tile).Distinct().Count() != 1)
            {
                throw new NotSupportedException("the models must share one tile size: their windows are averaged pixel for pixel.");
            }
            if (trainedBlackPoints.Distinct().Count() != 1 || trainedQuantiles.Distinct().Count() != 1)
            {
                throw new NotSupportedException("the models must share one black point: their windows are averaged in one stretched frame.");
            }
            if (trainedAreas.Distinct().Count() != 1)
            {
                throw new NotSupportedException("the models must share one stretch area: their windows are averaged in one stretched frame.");
            }
            // A set may mix models with a context and without; those with one are fed it from one cut of the frame's blocks.
            if (models.Where(static m => m.Context is not null).Select(static m => (m.Context?.Px, m.Context?.Down)).Distinct().Count() > 1)
            {
                throw new NotSupportedException("the context models must share one window and one downsampling: every window's context is cut from one grid of the frame's blocks.");
            }
        }
        catch
        {
            foreach (var m in models)
            {
                m.Session.Dispose();
            }
            throw;
        }
        var trained = trainedBlackPoints[0];
        var trainedQuantile = trainedQuantiles[0];
        if (blackPointSigma is { } asked && (asked != trained || trainedQuantile is not null))
        {
            logger?.LogWarning("OnnxTianWenStarRemover: the black point is set {Asked} where the models were trained with it {Trained}; this is a measurement outside their contract",
                StarRemoverRunner.DescribeBlackPoint(asked, null), StarRemoverRunner.DescribeBlackPoint(trained, trainedQuantile));
        }
        var trainedArea = trainedAreas[0];
        if (wellCoveredStretch is { } askedArea && askedArea != trainedArea)
        {
            logger?.LogWarning("OnnxTianWenStarRemover: the stretch is measured over {Asked} where the models were trained with it over {Trained}; this is a measurement outside their contract",
                askedArea ? "the well-covered area" : "every covered pixel", trainedArea ? "the well-covered area" : "every covered pixel");
        }
        // A depth given to measure with replaces the models' rule whole, the quantile with it.
        return new OnnxTianWenStarRemover(models.MoveToImmutable(), views, monoAsRgb, blackPointSigma ?? trained,
            blackPointSigma is null ? trainedQuantile : null, wellCoveredStretch ?? trainedArea, logger);
    }

    /// <summary>
    /// What this runner feeds a model whose contract states <paramref name="blackPointSigma"/>: the shipped denoiser's feed
    /// (<see cref="N2nDenoiser.Feed"/>, an image and its plane) with that black point. It is the one field taken FROM the
    /// contract: this runner serves models of either black-point rule and stretches as each was trained, so there the
    /// comparison is with itself. The same field refuses such a model in a runner that cannot follow it (the denoiser's,
    /// whose feed leaves it unset).
    /// </summary>
    /// <remarks>The context (R15) is taken from the contract the same way: this runner cuts any window at any downsampling by
    /// <see cref="ContextWindow"/>'s rule, so for a model whose contract states one (<paramref name="contextPx"/> and
    /// <paramref name="contextDown"/>) it feeds that context and its plane beside the image and the plane, the context in the
    /// image's channels and the plane in the plane's units; for any other it feeds none, and a runner that feeds none
    /// refuses a context model.</remarks>
    internal static ModelFeed Feed(double? blackPointSigma, int? contextPx = null, int? contextDown = null, bool catalogue = false)
    {
        var feed = N2nDenoiser.Feed(planeConditioned: true) with { StretchBlackPointSigma = blackPointSigma };
        if (contextPx is { } px && contextDown is { } down)
        {
            feed = feed with
            {
                Inputs = [.. feed.Inputs,
                    new ModelFeedInput(ModelRoles.Context, feed.Inputs.Single(static i => i.Role == ModelRoles.Image).Channels),
                    new ModelFeedInput(ModelRoles.ContextPlane, 1, StretchedNoise.PlaneScale)],
                ContextPx = px,
                ContextDown = down,
            };
        }
        // The catalogue (R16) the same way: this runner draws the planes of any model of this build's version
        // (CataloguePlanes.Version, checked by the contract), so it feeds them to a model whose contract has the input.
        return catalogue
            ? feed with { Inputs = [.. feed.Inputs, new ModelFeedInput(ModelRoles.Catalogue, CataloguePlanes.Channels)] }
            : feed;
    }

    /// <summary>Whether a model of the set reads catalogue planes (R16), and the caller owes it the frame's scene
    /// (<see cref="EnhanceOptions.Catalogue"/>).</summary>
    public bool TakesCatalogue => _models.Any(static m => m.Catalogue is not null);

    /// <summary>The noise plane is read from <see cref="EnhanceOptions.StandardError"/> where it is given.</summary>
    public bool TakesMeasuredNoise => true;

    public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        => Task.Run(() => Remove(input, scene: null, standardError: null, cancellationToken), cancellationToken);

    /// <summary>With the frame's catalogue scene (<see cref="EnhanceOptions.Catalogue"/>) for a model that reads one.</summary>
    public Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Remove(input, options.Catalogue, options.StandardError, cancellationToken), cancellationToken);

    // A one-channel frame's measured noise in `count` channels, as its frame is put in three for a colour model.
    private static Image Replicated(Image image, int count)
    {
        var (_, width, height) = image.Shape;
        var src = image.GetChannelSpan(0);
        var planes = new float[count][,];
        for (var c = 0; c < count; c++)
        {
            planes[c] = new float[height, width];
            src.CopyTo(MemoryMarshal.CreateSpan(ref planes[c][0, 0], width * height));
        }
        return new Image(planes, BitDepth.Float32, image.MaxValue, image.MinValue, image.Pedestal, image.ImageMeta);
    }

    private Image Remove(Image input, CatalogueScene? scene, Image? standardError, CancellationToken ct)
    {
        var catalogue = TakesCatalogue
            ? StarRemoverRunner.SceneFor(scene, _models.Where(static m => m.Catalogue is not null).Select(static m => (m.Name, m.Catalogue?.BlankShare ?? 0.0)), _logger)
            : null;
        // The trainer's tiles were normalised by Image.ModelInputDivisor (the one rule, #2736); far outside [0, 1] is raw ADU, not a frame
        // these models can be expected to handle (the denoiser's own guard, and its 1.5 tolerance for an enhanced master).
        if (input.MaxValue > 1.5f)
        {
            throw new ArgumentException($"{Name} requires input normalised to ~[0, 1], got MaxValue={input.MaxValue}.", nameof(input));
        }
        switch (input.ChannelCount)
        {
            case 3:
                return StarRemoverRunner.Run(input, _models, _views, _blackPointSigma, _wellCoveredStretch, _blackPointQuantile, _logger, ct, catalogue,
                    standardError);
            case 1 when _monoAsRgb:
                _logger?.LogInformation("{Name}: a mono frame put in all three channels, the mean of the three taken back (R7 and R9c were trained so; the R2 line was not)", Name);
                var (_, w, h) = input.Shape;
                var grey = input.GetChannelSpan(0);
                var rgb = new float[3][,];
                for (var c = 0; c < 3; c++)
                {
                    rgb[c] = new float[h, w];
                    grey.CopyTo(MemoryMarshal.CreateSpan(ref rgb[c][0, 0], w * h));
                }
                var colour = new Image(rgb, BitDepth.Float32, input.MaxValue, input.MinValue, input.Pedestal, input.ImageMeta);
                // The measured noise goes with its frame: the one channel in all three.
                var colourError = standardError is null ? null : Replicated(standardError, 3);
                Image starless;
                try
                {
                    starless = StarRemoverRunner.Run(colour, _models, _views, _blackPointSigma, _wellCoveredStretch, _blackPointQuantile, _logger, ct, catalogue,
                        colourError);
                }
                finally
                {
                    colourError?.Release();
                }
                var mean = new float[h, w];
                var dst = MemoryMarshal.CreateSpan(ref mean[0, 0], w * h);
                ReadOnlySpan<float> r = starless.GetChannelSpan(0), g = starless.GetChannelSpan(1), b = starless.GetChannelSpan(2);
                for (var k = 0; k < dst.Length; k++)
                {
                    dst[k] = (r[k] + g[k] + b[k]) / 3f;
                }
                return new Image([mean], BitDepth.Float32, input.MaxValue, input.MinValue, input.Pedestal, input.ImageMeta);
            case 1:
                throw new NotSupportedException($"{Name} is a one-shot-colour model; a mono frame goes through only when asked to be put in all three channels.");
            default:
                throw new NotSupportedException($"{Name} takes 3 channels (or 1, asked for), got {input.ChannelCount}.");
        }
    }

    public void Dispose()
    {
        foreach (var m in _models)
        {
            m.Session.Dispose();
        }
    }
}

/// <summary>
/// The whole-frame pass of <see cref="OnnxTianWenStarRemover"/>, with its tiling, views and padding as small pure helpers
/// a test can pin.
/// </summary>
internal static class StarRemoverRunner
{
    internal sealed record Model(string Name, InferenceSession Session, string ImageInput, string PlaneInput, string Output, int Tile,
        ModelContext? Context = null, ModelCatalogue? Catalogue = null);

    /// <summary>A context model's two context inputs and the window and downsampling its contract states (R15).</summary>
    internal sealed record ModelContext(string Input, string PlaneInput, int Px, int Down);

    /// <summary>A catalogue model's catalogue input and the share of its training samples whose planes were blank (R16):
    /// over 0, it meets a frame with no plate solution as it met them; 0, it never met one.</summary>
    internal sealed record ModelCatalogue(string Input, double BlankShare);

    /// <summary>
    /// The scene a set with catalogue models is fed (R16): the frame's, where it comes from a plate solution; otherwise the
    /// blank scene, said in one line, and refused when a model of the set was trained with no blank planes, which it would
    /// then meet for the first time.
    /// </summary>
    internal static CatalogueScene SceneFor(CatalogueScene? scene, IEnumerable<(string Name, double BlankShare)> catalogueModels, ILogger? logger)
    {
        if (scene is { Solved: true } solved)
        {
            return solved;
        }
        foreach (var (name, blankShare) in catalogueModels)
        {
            if (!(blankShare > 0))
            {
                throw new NotSupportedException($"{name} reads the frame's catalogue and was trained with no blank planes, so it cannot run on a frame "
                    + "with no plate solution (or with its catalogue left out); tianwen solve writes one.");
            }
        }
        logger?.LogInformation("StarRemoverRunner: no plate solution, so the star remover runs without its catalogue (blank planes, as it was trained on a share of its samples); tianwen solve writes one");
        return CatalogueScene.Unsolved;
    }

    /// <summary>
    /// What a catalogue model is fed beside each window (R16): the window's planes by <see cref="CataloguePlanes"/>' rule, the
    /// exporter's own renderer, drawn at the window's place on the frame. Past the frame's edge the window is the frame's
    /// mirror (<see cref="Mirror"/>), and its planes are the mirror's too, so a tile's planes show what its pixels show. Each
    /// view's planes are turned as its tile is.
    /// </summary>
    internal sealed class CatalogueFeed
    {
        private readonly CatalogueScene _scene;
        private readonly int _width;
        private readonly int _height;
        private readonly int[][] _maps;
        private readonly int[] _columns;
        private readonly int[] _rows;
        private readonly float[] _planes;

        private CatalogueFeed(CatalogueScene scene, int tile, int width, int height, int[][] maps)
        {
            _scene = scene;
            Tile = tile;
            _width = width;
            _height = height;
            _maps = maps;
            _columns = new int[tile];
            _rows = new int[tile];
            _planes = new float[CataloguePlanes.Channels * tile * tile];
        }

        /// <summary>The tile the windows are cut at.</summary>
        public int Tile { get; }

        /// <summary>The feed of <paramref name="scene"/> for windows of <paramref name="tile"/> px over a frame of
        /// <paramref name="width"/> by <paramref name="height"/>, each seen in <paramref name="views"/>.</summary>
        public static CatalogueFeed Build(CatalogueScene scene, int tile, int width, int height, ImmutableArray<View> views)
            => new(scene, tile, width, height, [.. views.Select(v => ViewMap(v, tile))]);

        /// <summary>The planes of the window whose tile starts at (<paramref name="x0"/>, <paramref name="y0"/>) on the frame
        /// (negative or past the frame where the window reaches into its mirror) into <paramref name="batch"/> (views x
        /// <see cref="CataloguePlanes.Channels"/> x tile x tile), each view turned as its tile is.</summary>
        public void Fill(int x0, int y0, Span<float> batch)
        {
            for (var k = 0; k < Tile; k++)
            {
                _columns[k] = Mirror(x0 + k, _width);
                _rows[k] = Mirror(y0 + k, _height);
            }
            CataloguePlanes.Render(_scene, _columns, _rows, _planes);
            var n = Tile * Tile;
            for (var k = 0; k < _maps.Length; k++)
            {
                var map = _maps[k];
                for (var c = 0; c < CataloguePlanes.Channels; c++)
                {
                    var src = _planes.AsSpan(c * n, n);
                    var dst = batch.Slice(((k * CataloguePlanes.Channels) + c) * n, n);
                    for (var i = 0; i < n; i++)
                    {
                        // Through fp16, as the exporter stores a tile's planes, so the model is fed the values it was trained on to the bit.
                        dst[i] = (float)(Half)src[map[i]];
                    }
                }
            }
        }
    }

    /// <summary>
    /// What a context model is fed beside each window (R15): the window's context and context plane by
    /// <see cref="ContextWindow"/>'s rule, cut from the frame's block grids made once (<see cref="ContextBlocks"/>, the same
    /// values as the rule per window) from the stretched frame and its plane, and turned with the tile in every view.
    /// </summary>
    internal sealed class ContextFeed
    {
        private readonly ContextBlocks[] _channels;
        private readonly ContextBlocks _plane;
        private readonly int[][] _maps;
        private readonly float[] _context;
        private readonly float[] _contextPlane;

        private ContextFeed(ContextBlocks[] channels, ContextBlocks plane, int tile, int contextPx, int side, int[][] maps)
        {
            _channels = channels;
            _plane = plane;
            Tile = tile;
            ContextPx = contextPx;
            Side = side;
            _maps = maps;
            _context = new float[channels.Length * side * side];
            _contextPlane = new float[side * side];
        }

        /// <summary>The tile the windows are cut at.</summary>
        public int Tile { get; }

        /// <summary>The window round each tile, in the frame's pixels.</summary>
        public int ContextPx { get; }

        /// <summary>A context's side in its own pixels.</summary>
        public int Side { get; }

        /// <summary>The channels of the context.</summary>
        public int Channels => _channels.Length;

        /// <summary>
        /// The feed of a pass over <paramref name="stretched"/> (its frame-wide plane <paramref name="framePlane"/>) whose
        /// windows of <paramref name="tile"/> px start, on the frame, from (<paramref name="minX"/>, <paramref name="minY"/>)
        /// to (<paramref name="maxX"/>, <paramref name="maxY"/>), each seen in <paramref name="views"/>.
        /// </summary>
        public static ContextFeed Build(Image stretched, float[] framePlane, int tile, int contextPx, int down,
            int minX, int maxX, int minY, int maxY, ImmutableArray<View> views)
        {
            var (channels, width, height) = stretched.Shape;
            var blocks = new ContextBlocks[channels];
            for (var c = 0; c < channels; c++)
            {
                blocks[c] = ContextBlocks.ForTiles(new ContextSource(stretched.GetChannelSpan(c), width, height), tile, contextPx, down, minX, maxX, minY, maxY);
            }
            var plane = ContextBlocks.ForTiles(new ContextSource(framePlane, width, height), tile, contextPx, down, minX, maxX, minY, maxY);
            var side = ContextWindow.Side(contextPx, down);
            return new ContextFeed(blocks, plane, tile, contextPx, side, [.. views.Select(v => ViewMap(v, side))]);
        }

        /// <summary>
        /// The window whose tile starts at (<paramref name="x0"/>, <paramref name="y0"/>) on the frame: its context into
        /// <paramref name="batchContext"/> (views x channels x side x side) and its context plane into
        /// <paramref name="batchPlane"/> (views x side x side), each view turned as its tile is (<see cref="ViewMap"/>).
        /// </summary>
        public void Fill(int x0, int y0, Span<float> batchContext, Span<float> batchPlane)
        {
            var n = Side * Side;
            for (var c = 0; c < _channels.Length; c++)
            {
                _channels[c].Cut(x0, y0, Tile, ContextPx, _context.AsSpan(c * n, n));
            }
            _plane.Cut(x0, y0, Tile, ContextPx, _contextPlane);
            for (var k = 0; k < _maps.Length; k++)
            {
                var map = _maps[k];
                for (var c = 0; c < _channels.Length; c++)
                {
                    var src = _context.AsSpan(c * n, n);
                    var dst = batchContext.Slice(((k * _channels.Length) + c) * n, n);
                    for (var i = 0; i < n; i++)
                    {
                        dst[i] = src[map[i]];
                    }
                }
                var pdst = batchPlane.Slice(k * n, n);
                for (var i = 0; i < n; i++)
                {
                    pdst[i] = _contextPlane[map[i]];
                }
            }
        }
    }

    // A channel's median measured noise over its estimated calibration's sigma at its background, both in the frame's units, the
    // median taken over the pixels that count as measured (finite and above StretchedNoise.UnmeasuredBelow times that sigma); NaN
    // when none does or there is no estimate to divide by. What the log reports, never a gate (each pixel is bounded on its own).
    // The median is a selection (NthSmallest) over one compacted copy, never a sort.
    private static double MeasuredOverEstimated(Image standardError, int channel, LinearDegradation.NoiseCalibration calibration)
    {
        var channelSpan = standardError.GetChannelSpan(channel);
        var buffer = new float[channelSpan.Length];
        var count = StatisticsHelper.CompactFinite(channelSpan, buffer);
        var estimated = calibration.SigmaAt(calibration.BackgroundAdu, N2nLinearRunner.MasterPlaneDepth);
        if (!(estimated > 0))
        {
            return double.NaN;
        }
        // The same pixels the plane counts as measured: a scatter of nothing (the lowest code, about 6e-15) reads as the estimate there.
        var floor = StretchedNoise.UnmeasuredBelow * estimated;
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            if (float.IsFinite(buffer[i]) && buffer[i] > floor)
            {
                buffer[kept++] = buffer[i];
            }
        }
        if (kept == 0)
        {
            return double.NaN;
        }
        return StatisticsHelper.NthSmallest(buffer.AsSpan(0, kept), kept / 2) / estimated;
    }

    /// <summary>A black point's rule in words, for a log line.</summary>
    internal static string DescribeBlackPoint(double? sigma, double? quantile = null)
        => sigma is { } depth
            ? quantile is { } bound
                ? FormattableString.Invariant($"{depth:0.###} sky-noise sigma under each channel's median, never above its {bound:G3} quantile less {ChunkedNafnetRunner.BlackPointBoundMarginSigma:0.#} sky-noise sigma")
                : FormattableString.Invariant($"{depth:0.###} sky-noise sigma under each channel's median")
            : quantile is { } q
                ? FormattableString.Invariant($"at the {q:G3} quantile of each channel's pixels")
                : "at each channel's minimum";

    /// <summary>One view of a tile: mirrored left to right first when <paramref name="Flip"/>, then turned a quarter
    /// <paramref name="Turns"/> times, as <c>r2_infer.py</c> makes them (<c>torch.rot90</c> over the last two axes).</summary>
    internal readonly record struct View(bool Flip, int Turns);

    /// <summary>The views a pass uses, in <c>r2_infer.py</c>'s order: 1 is the tile as it is, 2 adds its mirror, 4 the
    /// quarter turns, 8 all of them.</summary>
    internal static ImmutableArray<View> Views(int count)
    {
        View[] all = [new(false, 0), new(false, 1), new(false, 2), new(false, 3), new(true, 0), new(true, 1), new(true, 2), new(true, 3)];
        return count switch
        {
            1 => [all[0]],
            2 => [all[0], all[4]],
            4 => [all[0], all[1], all[2], all[3]],
            8 => [.. all],
            _ => throw new ArgumentOutOfRangeException(nameof(count), count, "views must be 1, 2, 4 or 8"),
        };
    }

    /// <summary>
    /// Where each pixel of a view comes from in the square tile of side <paramref name="n"/>: view[i] = tile[map[i]]. One
    /// quarter turn takes out[y, x] from in[x, n - 1 - y] (<c>torch.rot90</c>, k = 1); the mirror takes column n - 1 - x.
    /// Turning a model's output back is the same map as a scatter: tile[map[i]] = output[i].
    /// </summary>
    internal static int[] ViewMap(View view, int n)
    {
        var map = new int[n * n];
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                int a = y, b = x;
                for (var t = 0; t < view.Turns; t++)
                {
                    (a, b) = (b, n - 1 - a);
                }
                if (view.Flip)
                {
                    b = n - 1 - b;
                }
                map[y * n + x] = a * n + b;
            }
        }
        return map;
    }

    /// <summary>
    /// The weight a window gives its pixel at offset <c>k</c> along one axis: zero on the <paramref name="rim"/>, then a
    /// triangle over the interior that peaks at its centre. Windows stepped by half the interior
    /// (<see cref="Step"/>) sum to exactly one wherever two overlap.
    /// </summary>
    internal static float[] Triangle(int tile, int rim)
    {
        var interior = tile - 2 * rim;
        var half = interior / 2f;
        var w = new float[tile];
        for (var k = rim; k < tile - rim; k++)
        {
            var i = k - rim;
            w[k] = MathF.Min(i + 0.5f, interior - i - 0.5f) / half;
        }
        return w;
    }

    /// <summary>The step between windows: half the interior a window is read over.</summary>
    internal static int Step(int tile, int rim) => (tile - 2 * rim) / 2;

    /// <summary>Window origins along an axis of <paramref name="length"/> (already mirrored out): every
    /// <paramref name="step"/>, and one flush with the far end when the steps leave it uncovered.</summary>
    internal static ImmutableArray<int> Origins(int length, int tile, int step)
    {
        var origins = ImmutableArray.CreateBuilder<int>();
        for (var o = 0; o + tile <= length; o += step)
        {
            origins.Add(o);
        }
        if (origins.Count == 0 || origins[^1] + tile < length)
        {
            origins.Add(Math.Max(0, length - tile));
        }
        return origins.ToImmutable();
    }

    /// <summary>A mirror index about the edge sample (reflect-101: ... 2 1 | 0 1 2 ... n-1 | n-2 ...), as StarNet2's tiling
    /// pads and as the demosaic mirrors its taps.</summary>
    internal static int Mirror(int i, int n)
    {
        if (n == 1)
        {
            return 0;
        }
        var period = 2 * (n - 1);
        i %= period;
        if (i < 0)
        {
            i += period;
        }
        return i < n ? i : period - i;
    }

    internal static float[] MirrorPad(ReadOnlySpan<float> plane, int width, int height, int pad)
    {
        var pw = width + 2 * pad;
        var ph = height + 2 * pad;
        var padded = new float[pw * ph];
        for (var y = 0; y < ph; y++)
        {
            var sy = Mirror(y - pad, height) * width;
            for (var x = 0; x < pw; x++)
            {
                padded[y * pw + x] = plane[sy + Mirror(x - pad, width)];
            }
        }
        return padded;
    }

    /// <summary>The whole frame through every model and view. <paramref name="blackPointSigma"/> is the depth the
    /// frame's stretch sets each channel's black point at, <see langword="null"/> for the channel's minimum
    /// (<see cref="ChunkedNafnetRunner.InputStretchParameters(Image, BitMatrix?, double?)"/>); with
    /// <paramref name="wellCoveredStretch"/> the stretch's statistics are read over the frame's well-covered area alone
    /// (<see cref="WellCoveredStretch"/>, from the autocrop estimate). <paramref name="blackPointQuantile"/> is the third
    /// rule, the black point at that quantile of each channel's pixels (R11), never set with a depth.</summary>
    /// <remarks>A catalogue model (R16) is fed each window's planes of <paramref name="catalogue"/> (<see cref="SceneFor"/>
    /// chose it: the frame's, or the blank scene).
    /// <para>With <paramref name="standardError"/> (the frame's measured noise, E16c step 2's S5: on its grid and in its units,
    /// NaN where none was measured) every window's plane is read from it (<see cref="N2nLinearRunner.ChunkMeasuredPlane"/>)
    /// instead of from the frame's estimated calibration, which reads the frame with its stars in.</para></remarks>
    public static Image Run(Image input, ImmutableArray<Model> models, int viewCount, double? blackPointSigma, bool wellCoveredStretch,
        double? blackPointQuantile, ILogger? logger, CancellationToken ct, CatalogueScene? catalogue = null, Image? standardError = null)
    {
        if (standardError is not null && standardError.Shape != input.Shape)
        {
            throw new ArgumentException($"the measured noise is {standardError.Shape} and the frame {input.Shape}: one grid, one channel each", nameof(standardError));
        }
        var (channels, width, height) = input.Shape;
        var tile = models[0].Tile;
        var rim = AiNafnetInputs.StitchBorderPx;
        var step = Step(tile, rim);
        var pad = rim + step;
        var views = Views(viewCount);
        var maps = views.Select(v => ViewMap(v, tile)).ToArray();
        var weight = Triangle(tile, rim);
        var sw = Stopwatch.StartNew();

        // Into the training domain, and the frame's noise once (the denoiser runner's steps 0 and its plane half).
        var absent = input.AbsentPixels();
        var (stretched, stretchApplied, origMin, balances) = ChunkedNafnetRunner.ApplyInputStretch(input, absent, blackPointSigma, wellCoveredStretch,
            blackPointQuantile: blackPointQuantile);
        if (origMin is not null && balances is not null)
        {
            // What the frame was stretched with, so a run's log can be read against the export's own line for the session.
            logger?.LogInformation("StarRemoverRunner: stretched with the black point {Rule}: black points {BlackPoints}, balances {Balances}",
                DescribeBlackPoint(blackPointSigma, blackPointQuantile),
                string.Join(" / ", origMin.Select(static m => m.ToString("G6", System.Globalization.CultureInfo.InvariantCulture))),
                string.Join(" / ", balances.Select(static b => b.ToString("G6", System.Globalization.CultureInfo.InvariantCulture))));
        }
        var (stretches, calibrations) = N2nLinearRunner.FrameNoise(input, stretchApplied, origMin, balances, absent);
        if (standardError is not null && logger is not null)
        {
            // The measured noise against the estimate at each channel's background: under 1 where the estimate, read with the
            // stars in, overstates the noise between them. Over 1 the measurement is not the grain (#2833), and every pixel of it
            // is held at the estimate's (N2nLinearRunner.ChunkMeasuredPlane), so the frame is planed as if estimated. A diagnostic
            // only, so it costs nothing with no logger. NaN is a channel with no usable ratio: no pixel counts as measured (each reads as the estimate), or no estimate.
            var ratios = Enumerable.Range(0, channels).Select(c => MeasuredOverEstimated(standardError, c, calibrations[c])).ToArray();
            var said = string.Join(" / ", ratios.Select(static r => r.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
            if (ratios.Any(static r => double.IsNaN(r)))
            {
                logger.LogWarning("StarRemoverRunner: a channel of the stack's standard error has no usable measurement (no pixel above the unmeasured floor, or no estimate to compare it with); where it has none the plane reads as the estimate ({Ratios})", said);
            }
            else if (ratios.All(static r => r <= 1.0))
            {
                logger.LogInformation("StarRemoverRunner: the plane is read from the frame's measured noise (its standard error), each pixel at most the estimate's; the frame's median measured over its estimate at the background {Ratios}", said);
            }
            else
            {
                logger.LogWarning("StarRemoverRunner: the frame's median measured noise stands above its estimate at the background ({Ratios}), which can only overstate the grain between the stars: the measurement is held at the estimate wherever it is above it", said);
            }
        }

        var pw = width + 2 * pad;
        var ph = height + 2 * pad;
        var padded = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            padded[c] = MirrorPad(stretched.GetChannelSpan(c), width, height, pad);
        }
        // The measured noise, padded as the frame is, so each window's is cut where its tile is.
        float[][]? paddedError = null;
        if (standardError is { } measuredNoise)
        {
            paddedError = new float[channels][];
            for (var c = 0; c < channels; c++)
            {
                paddedError[c] = MirrorPad(measuredNoise.GetChannelSpan(c), width, height, pad);
            }
        }
        var xs = Origins(pw, tile, step);
        var ys = Origins(ph, tile, step);

        // A context model's context (R15): the frame's block grids once, the image's and its frame-wide plane's, each window's
        // context cut from them at the window's place on the frame (its padded origin less the pad), clamped at the frame's
        // edge as the rule says, never mirrored as the tile is.
        var contextFeed = models.Select(static m => m.Context).FirstOrDefault(static c => c is not null) is { } contextShape
            ? ContextFeed.Build(stretched,
                standardError is null ? N2nLinearRunner.FramePlane(stretched, stretches, calibrations) : N2nLinearRunner.FrameMeasuredPlane(stretched, standardError, stretches, calibrations),
                tile, contextShape.Px, contextShape.Down,
                xs[0] - pad, xs[^1] - pad, ys[0] - pad, ys[^1] - pad, views)
            : null;

        var n = tile * tile;
        var v = views.Length;
        var acc = new float[channels][];
        for (var c = 0; c < channels; c++)
        {
            acc[c] = new float[pw * ph];
        }
        var weightSum = new float[pw * ph];
        var tileChw = new float[channels * n];
        var sigmaChw = paddedError is null ? null : new float[channels * n];
        var batchImage = new float[v * channels * n];
        var batchPlane = new float[v * n];
        var mean = new float[channels * n];
        var scale = 1f / (models.Length * v);
        var contextN = contextFeed is null ? 0 : contextFeed.Side * contextFeed.Side;
        var batchContext = new float[v * channels * contextN];
        var batchContextPlane = new float[v * contextN];
        // A catalogue model's planes (R16), drawn per window at its place on the frame, mirrored past the edge as the tile is.
        var catalogueFeed = models.Any(static m => m.Catalogue is not null)
            ? CatalogueFeed.Build(catalogue ?? CatalogueScene.Unsolved, tile, width, height, views)
            : null;
        var batchCatalogue = new float[catalogueFeed is null ? 0 : v * CataloguePlanes.Channels * n];

        foreach (var y0 in ys)
        {
            foreach (var x0 in xs)
            {
                ct.ThrowIfCancellationRequested();
                for (var c = 0; c < channels; c++)
                {
                    for (var y = 0; y < tile; y++)
                    {
                        padded[c].AsSpan((y0 + y) * pw + x0, tile).CopyTo(tileChw.AsSpan(c * n + y * tile, tile));
                    }
                }
                // The plane is made once from the tile as it is, and turned with it, as the eval's stored planes were.
                float[] plane;
                if (paddedError is not null && sigmaChw is not null)
                {
                    for (var c = 0; c < channels; c++)
                    {
                        for (var y = 0; y < tile; y++)
                        {
                            paddedError[c].AsSpan((y0 + y) * pw + x0, tile).CopyTo(sigmaChw.AsSpan(c * n + y * tile, tile));
                        }
                    }
                    plane = N2nLinearRunner.ChunkMeasuredPlane(tileChw, sigmaChw, channels, tile, tile, stretches, calibrations);
                }
                else
                {
                    plane = N2nLinearRunner.ChunkPlane(tileChw, channels, tile, tile, stretches, calibrations);
                }
                for (var k = 0; k < v; k++)
                {
                    var map = maps[k];
                    for (var c = 0; c < channels; c++)
                    {
                        var src = tileChw.AsSpan(c * n, n);
                        var dst = batchImage.AsSpan((k * channels + c) * n, n);
                        for (var i = 0; i < n; i++)
                        {
                            dst[i] = src[map[i]];
                        }
                    }
                    var pdst = batchPlane.AsSpan(k * n, n);
                    for (var i = 0; i < n; i++)
                    {
                        pdst[i] = plane[map[i]];
                    }
                }
                contextFeed?.Fill(x0 - pad, y0 - pad, batchContext, batchContextPlane);
                catalogueFeed?.Fill(x0 - pad, y0 - pad, batchCatalogue);

                Array.Clear(mean);
                foreach (var model in models)
                {
                    var inputs = new List<NamedOnnxValue>(5)
                    {
                        NamedOnnxValue.CreateFromTensor(model.ImageInput, new DenseTensor<float>(batchImage.AsMemory(), [v, channels, tile, tile])),
                        NamedOnnxValue.CreateFromTensor(model.PlaneInput, new DenseTensor<float>(batchPlane.AsMemory(), [v, 1, tile, tile])),
                    };
                    if (model.Context is { } modelContext && contextFeed is { } feed)
                    {
                        inputs.Add(NamedOnnxValue.CreateFromTensor(modelContext.Input, new DenseTensor<float>(batchContext.AsMemory(), [v, channels, feed.Side, feed.Side])));
                        inputs.Add(NamedOnnxValue.CreateFromTensor(modelContext.PlaneInput, new DenseTensor<float>(batchContextPlane.AsMemory(), [v, 1, feed.Side, feed.Side])));
                    }
                    if (model.Catalogue is { } modelCatalogue && catalogueFeed is not null)
                    {
                        inputs.Add(NamedOnnxValue.CreateFromTensor(modelCatalogue.Input,
                            new DenseTensor<float>(batchCatalogue.AsMemory(), [v, CataloguePlanes.Channels, tile, tile])));
                    }
                    using var result = model.Session.Run(inputs);
                    var output = result.First(r => r.Name == model.Output).AsTensor<float>().ToDenseTensor().Buffer.Span;
                    for (var k = 0; k < v; k++)
                    {
                        var map = maps[k];
                        for (var c = 0; c < channels; c++)
                        {
                            var src = output.Slice((k * channels + c) * n, n);
                            var dst = mean.AsSpan(c * n, n);
                            for (var i = 0; i < n; i++)
                            {
                                dst[map[i]] += src[i];
                            }
                        }
                    }
                }

                for (var y = rim; y < tile - rim; y++)
                {
                    var row = (y0 + y) * pw + x0;
                    for (var x = rim; x < tile - rim; x++)
                    {
                        var wgt = weight[y] * weight[x];
                        weightSum[row + x] += wgt;
                        for (var c = 0; c < channels; c++)
                        {
                            acc[c][row + x] += mean[c * n + y * tile + x] * scale * wgt;
                        }
                    }
                }
            }
        }
        var inferMs = sw.ElapsedMilliseconds;

        var inferred = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[height, width];
            var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], width * height);
            for (var y = 0; y < height; y++)
            {
                var row = (y + pad) * pw + pad;
                for (var x = 0; x < width; x++)
                {
                    dst[y * width + x] = acc[c][row + x] / weightSum[row + x];
                }
            }
            inferred[c] = plane;
        }
        var image = new Image(inferred, BitDepth.Float32, 1.0f, 0f, 0f, input.ImageMeta);
        var restored = stretchApplied && origMin is { } restoreMin && balances is { } restoreBalances
            ? image.MtfUnstretch(restoreMin, restoreBalances)
            : image;

        var outData = new float[channels][,];
        for (var c = 0; c < channels; c++)
        {
            var plane = new float[height, width];
            var dst = MemoryMarshal.CreateSpan(ref plane[0, 0], width * height);
            restored.GetChannelSpan(c).CopyTo(dst);
            if (absent is { } ring)
            {
                Image.CopyAbsent(input.GetChannelSpan(c), dst, width, ring);
            }
            outData[c] = plane;
        }
        logger?.LogInformation(
            "StarRemoverRunner: {W}x{H}x{C}, {Windows} windows of {Tile} px every {Step} px, {Models} model(s) x {Views} view(s), stretch {Stretched}, context {Context}, catalogue {Catalogue}, inference {InferMs} ms, total {TotalMs} ms",
            width, height, channels, xs.Length * ys.Length, tile, step, models.Length, v, stretchApplied,
            contextFeed is null ? "none" : $"{contextFeed.ContextPx} px at {contextFeed.Side} px",
            catalogueFeed is null ? "none" : catalogue is { Solved: true } fed ? $"{fed.Stars.Length} stars, {fed.Galaxies.Length} galaxies, {fed.Nebulae.Length} nebulae" : "blank",
            inferMs, sw.ElapsedMilliseconds);
        return new Image(outData, BitDepth.Float32, input.MaxValue, input.MinValue, 0f, input.ImageMeta);
    }
}
