using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// TianWen's own star remover as it ships: R22 half's seed 0 (<see cref="ModelFileName"/>), run by
/// <see cref="OnnxTianWenStarRemover"/> at its <see cref="OnnxTianWenStarRemover.DefaultViews"/> views and opened on first
/// use. <c>AddTianWenAi()</c> registers it, <c>AddRcAstroAi()</c> falls back to it where StarXTerminator does not serve,
/// and <see cref="EnhanceBackend.TianWen"/> chooses it outright.
/// </summary>
/// <remarks>
/// <para><b>Why R22 half's seed 0.</b> It is R14's seed 0 fine-tuned for 6,000 steps with the catalogue as input planes
/// (#2769, after R14 to R21 in <c>docs/plans/star-remover-training.md</c>), and it fixes the four faults R9c, which
/// shipped before it, had: a bright spiked star left standing (#2292), a galaxy nucleus taken as a star (#1658), a burnt
/// emission core turned green (#2642) and a black point taken from one pixel (#2309, the quantile black point its
/// contract states). On the mean of its two seeds and on seed 0 alone it holds R10's fault lines and every guard of R9c's
/// that R10's registration set, the donor stamps at the owner's "about 40". Adopted at the owner's word (the plan's
/// "Shipping R22 half's seed 0 as TianWen's own star remover"). Seed 0, not the pair: seed 1 leaves both Antares
/// sessions' cores over the clipped-star guard, seed 0 does not.</para>
///
/// <para><b>Mono.</b> A mono frame is put in all three channels with a plane a root of three lower (#2612,
/// <c>monoAsRgb</c>). R22's caches hold no real mono session: a third of each synthetic batch was shown that way
/// (<c>--grey-share 0.33</c>, the tile, its target and its plane as a mono frame is run), R14's and R9c's real mono
/// sessions before it. Its mono question rows hold, 21.3 and 19.7 against R9c's lines of 32.8 and 34.3.</para>
///
/// <para><b>The catalogue.</b> The model reads the frame's catalogue planes (<see cref="TakesCatalogue"/>): the enhance and
/// <c>image combine</c> hand it the input's plate solution (#2722). With no solution it runs on blank planes, as on a fifth
/// of its training samples (the contract's <c>catalogueBlankShare</c>), and leaves more of the scorecard's planted stars
/// there: 52.7 % against 46.3 with its planes, over R9c's guard of 51.05. The stacker's per-frame removal and the comet's
/// star layer run it so today.</para>
///
/// <para><b>What the split adds.</b> The model's own output is all <see cref="EnhanceAsync(Image, CancellationToken)"/>
/// hands back. Core protection (#1658) and, since this remover <see cref="TakesDigFill"/>, the dig fill (#2204) are the
/// split's steps (<c>NarrowbandCombination.SplitStarsAsync</c>), run on its plate as on any model of ours.</para>
///
/// <para><b>Cheap to make.</b> <c>DeferredStarRemover</c> builds its in-house lane to answer a capability question, so
/// nothing is read here until an enhance runs: <see cref="CanServe"/> is file probes, the weights' session is built on
/// first use and checked against the contract beside them then (<see cref="ModelContract"/>), and a refusal is logged
/// and thrown.</para>
/// </remarks>
public sealed class TianWenStarRemover(IModelResolver modelResolver, ILogger<TianWenStarRemover>? logger = null)
    : IStarRemover, IEnhancerAvailability, IDisposable
{
    /// <summary>
    /// The shipped weights: R22 half's seed 0 (<c>r22h_s0</c> as trained), 15.4 M parameters on a 256 px tile. A
    /// retrain gets a new file name and contract, never these bytes under this one.
    /// </summary>
    public const string ModelFileName = "tianwen_starremover_r22h_s0.onnx";

    private readonly Lock _gate = new(); // serializes the one-time open and Dispose; a cold path run on the pool (EnhanceAsync), never on a render thread
    private OnnxTianWenStarRemover? _remover;
    private bool _disposed;

    /// <summary>The name carries the model's file and its views: a retrain or another count of views is other pixels, so
    /// it is another name, and a step's key, which holds what served it, is then another key.</summary>
    public string Name => $"Star remover (TianWen R22h, {ModelFileName}, {OnnxTianWenStarRemover.DefaultViews} views)";

    /// <summary>The model digs under the stars it takes, so the split fills the digs after it (#2204).</summary>
    public bool TakesDigFill => true;

    /// <summary>The model leaves a stump of a giant star, so the split takes those out by measurement before it (<c>GiantStarRemoval</c>).</summary>
    public bool TakesGiantStep => true;

    /// <summary>The model's noise plane is read from the stack's measured standard error where it is given (<see cref="EnhanceOptions.StandardError"/>).</summary>
    public bool TakesMeasuredNoise => true;

    /// <summary>
    /// Serves a mono or a colour frame whose weights resolve with a contract beside them. Answered by file probes, never a
    /// session build or a hash, so the canonical program can ask it before any inference; a contract that is present but
    /// wrong still refuses loudly at first use, since that is a broken install, not a capability this host lacks.
    /// </summary>
    public bool CanServe(int channelCount, EnhanceOptions options)
        => channelCount is 1 or 3
            && modelResolver.TryResolve(ModelFileName, out var modelPath)
            && modelPath is { } path
            && File.Exists(ModelContract.PathBeside(path));

    /// <summary>Whether the shipped model reads catalogue planes (R16), from its contract alone (a file read, never a session
    /// build): a step's key and its caller ask it before any inference.</summary>
    public bool TakesCatalogue
        => modelResolver.TryResolve(ModelFileName, out var modelPath)
            && modelPath is { } path
            && File.Exists(ModelContract.PathBeside(path))
            && ModelContract.LoadBeside(path).InputFor(ModelRoles.Catalogue) is not null;

    public async Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var remover = await Task.Run(Acquire, cancellationToken);
        return await remover.EnhanceAsync(input, cancellationToken);
    }

    /// <summary>With the frame's catalogue scene (<see cref="EnhanceOptions.Catalogue"/>), for a shipped model that reads one.</summary>
    public async Task<Image> EnhanceAsync(Image input, EnhanceOptions options, IProgress<float>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var remover = await Task.Run(Acquire, cancellationToken);
        return await remover.EnhanceAsync(input, options, progress, cancellationToken);
    }

    private OnnxTianWenStarRemover Acquire()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _remover ??= Open();
        }
    }

    private OnnxTianWenStarRemover Open()
    {
        var modelPath = modelResolver.Resolve(ModelFileName);
        logger?.LogInformation("TianWenStarRemover: loading {Model} from {Path}", ModelFileName, modelPath);
        try
        {
            return OnnxTianWenStarRemover.Open([modelPath], OnnxTianWenStarRemover.DefaultViews, monoAsRgb: true, logger);
        }
        catch (ModelContractException e)
        {
            logger?.LogError(e, "TianWenStarRemover: {Model} refused by its contract", ModelFileName);
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _remover?.Dispose();
            _remover = null;
            _disposed = true;
        }
    }
}
