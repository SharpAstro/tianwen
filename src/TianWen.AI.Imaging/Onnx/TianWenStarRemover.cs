using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// TianWen's own star remover as it ships: R9c's seed 0 (<see cref="ModelFileName"/>), run by
/// <see cref="OnnxTianWenStarRemover"/> at its <see cref="OnnxTianWenStarRemover.DefaultViews"/> views and opened on first
/// use. <c>AddTianWenAi()</c> registers it, <c>AddRcAstroAi()</c> falls back to it where StarXTerminator does not serve,
/// and <see cref="EnhanceBackend.TianWen"/> chooses it outright.
/// </summary>
/// <remarks>
/// <para><b>Why R9c's seed 0.</b> R9c is R7's seed 0, which shipped before it, fine-tuned for 30,000 steps with the
/// faint stars drawn on bright nebula weighed three times (<c>docs/plans/star-remover-training.md</c>, "R9c's read" and
/// "R9c's second seed"). On the mean of its two seeds it left 49.05 % of the scorecard's planted Lagoon stars against
/// R7's 55.85 and its control's 55.6, with every guard held, R7's included; on the held-out L-Quad Lagoon it is level
/// with R7 to a little better. Adopted at the owner's word (the plan's "Shipping R9c as TianWen's own star remover"). Seed 0 is the better of the
/// two on all three planted sets, and it is the shipped seed fine-tuned, so one model ships, not a pair.</para>
///
/// <para><b>Mono.</b> R9c's training cache holds eleven real mono sessions (R7's twelve without the Rosette's
/// H-alpha), each put in all three channels with a plane a root of three lower (#2612), which is how
/// <see cref="OnnxTianWenStarRemover"/> feeds a mono frame (<c>monoAsRgb</c>), so a mono frame is served as well as a
/// colour one.</para>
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
    /// The shipped weights: R9c's seed 0 (<c>r9c_w3f5_s0</c> as trained), 15.4 M parameters on a 256 px tile. A
    /// retrain gets a new file name and contract, never these bytes under this one.
    /// </summary>
    public const string ModelFileName = "tianwen_starremover_r9c_s0.onnx";

    private readonly Lock _gate = new(); // serializes the one-time open and Dispose; a cold path run on the pool (EnhanceAsync), never on a render thread
    private OnnxTianWenStarRemover? _remover;
    private bool _disposed;

    /// <summary>The name carries the model's file and its views: a retrain or another count of views is other pixels, so
    /// it is another name, and a step's key, which holds what served it, is then another key.</summary>
    public string Name => $"Star remover (TianWen R9c, {ModelFileName}, {OnnxTianWenStarRemover.DefaultViews} views)";

    /// <summary>The model digs under the stars it takes, so the split fills the digs after it (#2204).</summary>
    public bool TakesDigFill => true;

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
