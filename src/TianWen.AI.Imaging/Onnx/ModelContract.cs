using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using TianWen.Lib.Imaging.StarRemoval;

namespace TianWen.AI.Imaging.Onnx;

/// <summary>
/// The domain the tensors a graph is FED are in: what a runner has to put into them, which is not necessarily the
/// frame the host hands the runner (the denoiser takes a linear frame and feeds its graph the MTF-stretched one).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ModelDomain>))]
internal enum ModelDomain
{
    /// <summary>Linear, unit-scaled pixels as the host holds them.</summary>
    [JsonStringEnumMemberName("linear")]
    Linear,

    /// <summary>The exporter's whole-frame, per-channel MTF stretch to a median (<see cref="ModelContract.StretchMedianTarget"/>),
    /// the domain every training tile was stored in (<c>ChunkedNafnetRunner.ApplyInputStretch</c>).</summary>
    [JsonStringEnumMemberName("mtfStretched")]
    MtfStretched,
}

/// <summary>The roles a graph input can play, so a runner finds a tensor by what it is and never by a guessed name.</summary>
internal static class ModelRoles
{
    /// <summary>The picture (NCHW).</summary>
    public const string Image = "image";

    /// <summary>A per-pixel noise plane the picture is conditioned on, one channel (the E16 denoiser's).</summary>
    public const string Plane = "plane";

    /// <summary>A scalar strength dial (every denoiser before E16).</summary>
    public const string Strength = "strength";

    /// <summary>The blur kernel a deconvolution operator inverts, one normalised kernel per channel ([C, k, k], the
    /// deconvolver's).</summary>
    public const string Kernel = "kernel";

    /// <summary>The stretch's per-channel minimum ([C]), for a graph that unstretches inside itself (the deconvolver's).</summary>
    public const string StretchMin = "stretchMin";

    /// <summary>The stretch's per-channel midtones balance ([C]), for a graph that unstretches inside itself (the
    /// deconvolver's).</summary>
    public const string StretchBalance = "stretchBalance";

    /// <summary>The frame's PSF radius as <c>psf01</c> in [0, 1], a scalar the graph broadcasts (the psf01-conditioned
    /// shell's, <see cref="OnnxNonStellarDeconvolver"/>).</summary>
    public const string Psf01 = "psf01";

    /// <summary>The picture round the tile, <see cref="ModelContract.ContextPx"/> wide and <see cref="ModelContract.ContextDown"/>
    /// times down (NCHW, the image's channels), by <c>ContextWindow</c>'s rule: a star remover's context (R15).</summary>
    public const string Context = "context";

    /// <summary>The noise plane round the tile, cut and averaged as <see cref="Context"/> is, one channel in the plane's own
    /// units (R15).</summary>
    public const string ContextPlane = "contextPlane";

    /// <summary>The catalogue planes of the tile (NCHW, <see cref="CataloguePlanes.Channels"/> channels at the image's tile), by
    /// <see cref="CataloguePlanes"/>' rule from the frame's plate solution: a star remover's catalogue (R16).</summary>
    public const string Catalogue = "catalogue";
}

/// <summary>One graph input as a contract describes it.</summary>
internal sealed record ModelContractInput
{
    /// <summary>The tensor's name in the ONNX graph.</summary>
    public required string Name { get; init; }

    /// <summary>What the tensor is (<see cref="ModelRoles"/>); the runner finds it by this.</summary>
    public required string Role { get; init; }

    /// <summary>The channel count of an NCHW input, or the length of the channel axis of a <see cref="Rank"/> 3 or 1
    /// input; absent for a scalar.</summary>
    public int? Channels { get; init; }

    /// <summary>The input's rank where it is not NCHW: 3 for a per-channel kernel <c>[C, k, k]</c>, 1 for a per-channel
    /// vector <c>[C]</c>, the channel axis then the FIRST. Absent for an NCHW input (rank 4, the channel axis second) and
    /// for a scalar.</summary>
    public int? Rank { get; init; }

    /// <summary>The tile height the graph was trained on; absent where the graph leaves it open.</summary>
    public int? Height { get; init; }

    /// <summary>The tile width the graph was trained on; absent where the graph leaves it open.</summary>
    public int? Width { get; init; }

    /// <summary>The units of a conditioning tensor, as a multiple of the quantity it carries (the noise plane's
    /// <c>StretchedNoise.PlaneScale</c>); absent for a tensor with no such scale.</summary>
    public double? Scale { get; init; }
}

/// <summary>
/// What one TianWen ONNX model was trained on, stated in a sidecar beside it (<c>&lt;model stem&gt;.contract.json</c>) and
/// CHECKED when the model is loaded (#824): a model is fed only what its contract says it saw. The denoiser once ran
/// about 100x below its training band for two weeks because the runner handed it linear pixels where it had trained on
/// stretched ones, and no metric caught it; this is the check that does, at the one place the runner and the weights
/// meet.
/// </summary>
/// <remarks>
/// <para><b>The contract binds three things and each is checked.</b> The WEIGHTS (<see cref="OnnxSha256"/>, so a
/// retrained file under an old name, or a sidecar copied beside the wrong file, is refused); the GRAPH (every input and
/// the output named, with the channel count and tile the graph declares, so a re-export with another interface is
/// refused); and the RUNNER (<see cref="Domain"/>, <see cref="StretchMedianTarget"/> and each conditioning tensor's
/// <see cref="ModelContractInput.Scale"/>, compared with what the runner actually feeds, <see cref="ModelFeed"/>, so
/// editing a runner constant without re-exporting the model, or the reverse, fails at load rather than producing a
/// plausible picture).</para>
///
/// <para><b>A field the runner relies on must be stated.</b> Where the runner feeds a stretch target or a plane scale
/// and the contract is silent, that is a refusal, not a pass: a silent contract cannot say the model was trained on it.
/// A field the contract states and the runner does not use is not checked.</para>
///
/// <para><b>An absent sidecar is a refusal</b> (<see cref="LoadBeside"/>), never an unchecked pass: "every model is
/// checked" is the rule, and a model with no contract is exactly the unstated input a contract exists to rule out. The
/// sidecar is read from the directory of the RESOLVED model file, not from wherever the resolver would find a file of
/// that name, so weights from one directory are never paired with a contract from another.</para>
///
/// <para><b>It binds TianWen's own models, every one of them</b> (the denoiser, the deconvolver and the psf01 shell),
/// and nothing else. A vendor's weights are read where the vendor put them and are not ours to state a contract for:
/// GraXpert's <c>graxpert_bge.onnx</c>, which the background extractor finds in GraXpert's own cache, loads without
/// one, and its runner owes GraXpert's documented input instead (#1401 wrote this exemption down).</para>
///
/// <para>The file is read with a source-generated context (the apps are AOT), strictly: an unknown or misspelt
/// property is a refusal, since a field that is silently ignored is a check that silently did not run.</para>
/// </remarks>
internal sealed record ModelContract
{
    /// <summary>The contract format this build reads.</summary>
    public const int SupportedVersion = 1;

    /// <summary>The sidecar's suffix: <c>tianwen_denoise_osc_convmapb_s2.onnx</c> has
    /// <c>tianwen_denoise_osc_convmapb_s2.contract.json</c> beside it.</summary>
    public const string FileSuffix = ".contract.json";

    /// <summary>The format of this file; a version this build does not read is refused.</summary>
    public required int ContractVersion { get; init; }

    /// <summary>The model file this is the contract of, with its extension. A retrain gets a new file name and a new
    /// contract, so a sidecar copied beside another file names the wrong one.</summary>
    public required string Model { get; init; }

    /// <summary>The SHA-256 of the model file, as lower-case hex: the weights this contract describes.</summary>
    public required string OnnxSha256 { get; init; }

    /// <summary>The domain the graph's input tensors are in.</summary>
    public required ModelDomain Domain { get; init; }

    /// <summary>For <see cref="ModelDomain.MtfStretched"/>, the per-channel median every training tile was stretched to
    /// (<c>AiNafnetInputs.TargetMedian</c>); the runner must stretch to the same one.</summary>
    public double? StretchMedianTarget { get; init; }

    /// <summary>For <see cref="ModelDomain.MtfStretched"/>, how many sky-noise sigma under its median each channel's
    /// black point lay in every training tile (<c>Image.MtfStretchParametersFromSkyNoise</c>, #2309). Absent where the
    /// black point was the channel's minimum, which is every model trained before 2026-11-21; the runner must use the
    /// same rule and the same depth.</summary>
    public double? StretchBlackPointSigma { get; init; }

    /// <summary>For <see cref="ModelDomain.MtfStretched"/>, the quantile of each channel's measured pixels its black point
    /// lay at in every training tile (<c>Image.MtfStretchParametersFromQuantile</c>, #2309, R11): the minimum's rule with
    /// a frame's few darkest pixels left out. Absent where the black point was the channel's minimum or a depth
    /// (<see cref="StretchBlackPointSigma"/>); a contract states at most one of the two, and the runner must use the same
    /// rule and the same quantile.</summary>
    public double? StretchBlackPointQuantile { get; init; }

    /// <summary>For <see cref="ModelDomain.MtfStretched"/>, whether every training frame's stretch statistics (black point
    /// and median; the unit range is always the whole frame's, <see cref="Image.ModelInputDivisor"/>) were measured over its well-covered area alone (<see cref="WellCoveredStretch"/>, the owner's
    /// rule of 2026-12-07). Absent, which is false, for every model trained before it, whose statistics read every covered
    /// pixel; the runner must use the same rule.</summary>
    public bool? StretchWellCovered { get; init; }

    /// <summary>For a model with a <see cref="ModelRoles.Context"/> input (R15, #2702), the window round each tile its context
    /// covers, in the frame's pixels (1024 in R15). Absent, with <see cref="ContextDown"/>, for every model without a context,
    /// which is fed as before; the runner must cut the context the same way.</summary>
    public int? ContextPx { get; init; }

    /// <summary>With <see cref="ContextPx"/>, how many times down the window is taken by block mean (4 in R15), so the context
    /// input is <c>ContextPx / ContextDown</c> pixels square.</summary>
    public int? ContextDown { get; init; }

    /// <summary>For a model with a <see cref="ModelRoles.Catalogue"/> input (R16, #2713), the rule its planes were drawn by
    /// (<see cref="CataloguePlanes.Version"/>); a runner of another version refuses it. Absent for every model without one.</summary>
    public int? CatalogueVersion { get; init; }

    /// <summary>With <see cref="CatalogueVersion"/>, the faintest star its planes held (<see cref="CatalogueScene.MaxMagnitude"/>).</summary>
    public double? CatalogueMaxMagnitude { get; init; }

    /// <summary>With <see cref="CatalogueVersion"/>, the catalogue its planes were read from (<see cref="CatalogueScene.Source"/>).</summary>
    public string? CatalogueSource { get; init; }

    /// <summary>With <see cref="CatalogueVersion"/>, the share of training samples whose planes were blank (no plate
    /// solution). Over 0, a frame with no plate solution is fed blank planes, as the model met them in training; 0 or
    /// absent, such a frame is refused, since the model never saw one.</summary>
    public double? CatalogueBlankShare { get; init; }

    /// <summary>Every input of the graph, each by name and role.</summary>
    public required ImmutableArray<ModelContractInput> Inputs { get; init; }

    /// <summary>The name of the graph's output tensor.</summary>
    public required string Output { get; init; }

    /// <summary>The input playing <paramref name="role"/>, or <c>null</c> where the contract describes none.</summary>
    public ModelContractInput? InputFor(string role)
        => Inputs.IsDefault ? null : Inputs.FirstOrDefault(i => string.Equals(i.Role, role, StringComparison.Ordinal));

    /// <summary>The sidecar's file name for <paramref name="modelFileName"/>.</summary>
    public static string ContractFileName(string modelFileName)
        => Path.GetFileNameWithoutExtension(modelFileName) + FileSuffix;

    /// <summary>The path of the sidecar that belongs beside the model file at <paramref name="modelPath"/>.</summary>
    public static string PathBeside(string modelPath)
        => Path.Combine(Path.GetDirectoryName(modelPath) ?? string.Empty, ContractFileName(Path.GetFileName(modelPath)));

    /// <summary>
    /// Reads the contract that sits beside the model file at <paramref name="modelPath"/>.
    /// </summary>
    /// <exception cref="ModelContractException">There is no sidecar, or it is not a contract this build can read.</exception>
    public static ModelContract LoadBeside(string modelPath)
    {
        var modelFile = Path.GetFileName(modelPath);
        var contractPath = PathBeside(modelPath);
        if (!File.Exists(contractPath))
        {
            throw ModelContractException.Absent(modelFile, contractPath);
        }
        return Parse(File.ReadAllBytes(contractPath), modelFile, contractPath);
    }

    /// <summary>Parses a contract from its UTF-8 bytes. <paramref name="modelFile"/> and <paramref name="contractPath"/>
    /// only name the model in the refusal.</summary>
    /// <exception cref="ModelContractException">The bytes are not a contract: not JSON, a required property missing, a
    /// property this build does not know, a value out of its type.</exception>
    public static ModelContract Parse(ReadOnlySpan<byte> utf8, string modelFile, string contractPath)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8, ModelContractJsonContext.Default.ModelContract)
                ?? throw ModelContractException.Refused(modelFile, contractPath, ["the file holds a JSON null, not a contract"]);
        }
        catch (JsonException e)
        {
            throw ModelContractException.Refused(modelFile, contractPath, [$"it cannot be read as a contract: {e.Message}"]);
        }
    }

    /// <summary>
    /// Every way this contract disagrees with the model file at <paramref name="modelPath"/>, what the runner feeds
    /// (<paramref name="feed"/>) and the graph the file declares (<paramref name="graph"/>); empty when it agrees. All
    /// the problems are returned, not the first, so one refusal says everything that is wrong.
    /// </summary>
    public ImmutableArray<string> Check(string modelPath, ModelFeed feed, ModelGraph graph)
    {
        var problems = ImmutableArray.CreateBuilder<string>();
        var modelFile = Path.GetFileName(modelPath);

        if (ContractVersion != SupportedVersion)
        {
            problems.Add($"its contract version is {ContractVersion} and this build reads {SupportedVersion}");
        }
        if (!string.Equals(Model, modelFile, StringComparison.Ordinal))
        {
            problems.Add($"it is the contract of '{Model}', not of '{modelFile}' (a retrain gets a new file name and a new contract)");
        }

        CheckWeights(modelPath, problems);
        CheckRunner(feed, problems);
        CheckContext(problems);
        CheckCatalogue(problems);
        CheckGraph(graph, problems);
        return problems.ToImmutable();
    }

    /// <summary>
    /// A catalogue model's own statement holds together (R16): a <see cref="ModelRoles.Catalogue"/> input and its
    /// <see cref="CatalogueVersion"/> come together; the version is the one this build draws (<see cref="CataloguePlanes.Version"/>),
    /// from the catalogue it reads (<see cref="CatalogueScene.Source"/>, to <see cref="CatalogueScene.MaxMagnitude"/>); the input
    /// holds the planes at the image's tile; the blank share is a share. A contract with neither is a model without a catalogue.
    /// </summary>
    private void CheckCatalogue(ImmutableArray<string>.Builder problems)
    {
        var catalogue = InputFor(ModelRoles.Catalogue);
        if (CatalogueVersion is not { } version)
        {
            if (catalogue is not null)
            {
                problems.Add("it describes a catalogue input and states no catalogueVersion, the rule its planes were drawn by");
            }
            if (CatalogueMaxMagnitude is not null || CatalogueSource is not null || CatalogueBlankShare is not null)
            {
                problems.Add("it states how its catalogue planes were made and no catalogueVersion");
            }
            return;
        }
        if (catalogue is null)
        {
            problems.Add($"it states catalogue planes of version {version} and describes no '{ModelRoles.Catalogue}' input");
        }
        if (version != CataloguePlanes.Version)
        {
            problems.Add($"its catalogue planes are of version {version} and this build draws version {CataloguePlanes.Version}");
        }
        if (CatalogueSource is { } source && !string.Equals(source, CatalogueScene.Source, StringComparison.Ordinal))
        {
            problems.Add($"its catalogue planes were read from '{source}' and this build reads them from '{CatalogueScene.Source}'");
        }
        if (CatalogueMaxMagnitude is { } depth && !Near(depth, CatalogueScene.MaxMagnitude))
        {
            problems.Add($"its catalogue planes held stars to V {depth} and this build draws them to V {CatalogueScene.MaxMagnitude}");
        }
        if (CatalogueBlankShare is { } share && !(share >= 0 && share < 1))
        {
            problems.Add($"it states a blank share of {share}, and a share lies in [0, 1)");
        }
        if (catalogue is not null)
        {
            if (catalogue.Channels != CataloguePlanes.Channels)
            {
                problems.Add($"'{catalogue.Name}' has {DescribeChannels(catalogue.Channels)} and the catalogue planes are {CataloguePlanes.Channels}");
            }
            var image = InputFor(ModelRoles.Image);
            if ((catalogue.Height is { } h && image?.Height is { } ih && h != ih) || (catalogue.Width is { } w && image?.Width is { } iw && w != iw))
            {
                problems.Add($"'{catalogue.Name}' is {catalogue.Height} x {catalogue.Width} and the image's tile {image?.Height} x {image?.Width}: the planes are drawn at the tile");
            }
        }
    }

    /// <summary>
    /// A context model's own statement holds together (R15): the window and the downsampling are stated together and with a
    /// <see cref="ModelRoles.Context"/> and a <see cref="ModelRoles.ContextPlane"/> input; they make a context by
    /// <c>ContextWindow</c>'s rule round the image's tile; and each context input is the size that rule cuts. A contract with
    /// none of them is a model without a context, as every model before R15.
    /// </summary>
    private void CheckContext(ImmutableArray<string>.Builder problems)
    {
        var context = InputFor(ModelRoles.Context);
        var contextPlane = InputFor(ModelRoles.ContextPlane);
        if (ContextPx is null && ContextDown is null)
        {
            if (context is not null || contextPlane is not null)
            {
                problems.Add("it describes a context input and states no contextPx and contextDown, the window and the downsampling it was cut with");
            }
            return;
        }
        if (ContextPx is not { } px || ContextDown is not { } down)
        {
            problems.Add($"it states {(ContextPx is null ? "contextDown without contextPx" : "contextPx without contextDown")}; a context is cut by both");
            return;
        }
        if (context is null || contextPlane is null)
        {
            problems.Add($"it states a context of {px} px at {down} times down and describes no '{(context is null ? ModelRoles.Context : ModelRoles.ContextPlane)}' input");
        }
        var tile = InputFor(ModelRoles.Image)?.Height;
        if (ContextWindow.Refusal(tile ?? px, px, down) is { } refusal)
        {
            problems.Add($"its context makes no window: {refusal}");
            return;
        }
        var side = ContextWindow.Side(px, down);
        foreach (var input in new[] { context, contextPlane })
        {
            if (input is not null && ((input.Height is { } h && h != side) || (input.Width is { } w && w != side)))
            {
                problems.Add($"'{input.Name}' is {input.Height} x {input.Width} and a context of {px} px at {down} times down is {side} x {side}");
            }
        }
    }

    private void CheckWeights(string modelPath, ImmutableArray<string>.Builder problems)
    {
        string actual;
        using (var stream = File.OpenRead(modelPath))
        {
            actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        if (!string.Equals(OnnxSha256, actual, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the weights are not the ones it describes: the file's SHA-256 is {actual}, the contract says {OnnxSha256}");
        }
    }

    private void CheckRunner(ModelFeed feed, ImmutableArray<string>.Builder problems)
    {
        if (Domain != feed.Domain)
        {
            problems.Add($"the runner feeds the graph {DescribeDomain(feed.Domain)} but the graph was trained on {DescribeDomain(Domain)}");
        }
        if (feed.StretchMedianTarget is { } fedMedian)
        {
            if (StretchMedianTarget is not { } trainedMedian)
            {
                problems.Add($"the runner stretches to a per-channel median of {fedMedian} and the contract does not state the median the graph was trained on");
            }
            else if (!Near(fedMedian, trainedMedian))
            {
                problems.Add($"the runner stretches to a per-channel median of {fedMedian} and the graph was trained on {trainedMedian}");
            }
        }
        // The black point's rule is checked both ways: a silent side means "each channel's minimum", which is a rule
        // of its own and not an absence of one.
        if (!SameBlackPoint(feed.StretchBlackPointSigma, StretchBlackPointSigma))
        {
            problems.Add($"the runner sets each channel's black point {DescribeBlackPoint(feed.StretchBlackPointSigma)} and the graph was trained with it {DescribeBlackPoint(StretchBlackPointSigma)}");
        }
        // The stretch area both ways too: a silent contract is "every covered pixel", the rule of every model before it.
        if (feed.StretchWellCovered != (StretchWellCovered ?? false))
        {
            problems.Add($"the runner measures the stretch {DescribeArea(feed.StretchWellCovered)} and the graph was trained with it measured {DescribeArea(StretchWellCovered ?? false)}");
        }
        // The context both ways too (R15): a silent side is no context, the feed of every model before it.
        if (feed.ContextPx != ContextPx || feed.ContextDown != ContextDown)
        {
            problems.Add($"the runner feeds {DescribeContext(feed.ContextPx, feed.ContextDown)} and the graph was trained on {DescribeContext(ContextPx, ContextDown)}");
        }
        // A depth is refused here, with the rest of the contract, and not at the first frame's stretch.
        if (StretchBlackPointSigma is { } stated && !(double.IsFinite(stated) && stated > 0))
        {
            problems.Add($"it states a black point {stated} sky-noise sigma under the median, and a depth is a finite number over 0");
        }
        // The quantile's rule both ways as well: a silent side is the minimum (or the depth, checked above).
        if (!SameBlackPoint(feed.StretchBlackPointQuantile, StretchBlackPointQuantile))
        {
            problems.Add($"the runner sets each channel's black point {DescribeQuantile(feed.StretchBlackPointQuantile)} and the graph was trained with it {DescribeQuantile(StretchBlackPointQuantile)}");
        }
        if (StretchBlackPointQuantile is { } quantile && !(quantile > 0 && quantile < 0.5))
        {
            problems.Add($"it states a black point at the {quantile} quantile, and a quantile for a black point lies in (0, 0.5)");
        }
        if (StretchBlackPointSigma is not null && StretchBlackPointQuantile is not null)
        {
            problems.Add("it states a black point both as a depth in sky-noise sigma and as a quantile; a model was trained under one rule");
        }

        var described = Inputs.IsDefault ? [] : Inputs;
        foreach (var role in described.GroupBy(i => i.Role, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            problems.Add($"it describes more than one '{role}' input");
        }
        foreach (var fed in feed.Inputs)
        {
            if (InputFor(fed.Role) is not { } input)
            {
                problems.Add($"the runner feeds a '{fed.Role}' input and the contract describes none");
                continue;
            }
            if (fed.Channels != input.Channels)
            {
                problems.Add($"the runner feeds '{fed.Role}' with {DescribeChannels(fed.Channels)} and the contract says {DescribeChannels(input.Channels)}");
            }
            if (fed.Scale is { } fedScale)
            {
                if (input.Scale is not { } trainedScale)
                {
                    problems.Add($"the runner feeds '{fed.Role}' in units of {fedScale} and the contract does not state the units the graph was trained on");
                }
                else if (!Near(fedScale, trainedScale))
                {
                    problems.Add($"the runner feeds '{fed.Role}' in units of {fedScale} and the graph was trained on {trainedScale}");
                }
            }
        }
        foreach (var input in described.Where(i => !feed.Inputs.Any(f => string.Equals(f.Role, i.Role, StringComparison.Ordinal))))
        {
            problems.Add($"it describes a '{input.Role}' input ('{input.Name}') that the runner does not feed");
        }
    }

    private void CheckGraph(ModelGraph graph, ImmutableArray<string>.Builder problems)
    {
        var described = Inputs.IsDefault ? [] : Inputs;
        foreach (var input in described)
        {
            if (!graph.TryGetInput(input.Name, out var tensor))
            {
                problems.Add($"it names an input '{input.Name}' ('{input.Role}') and the graph has {DescribeNames(graph.Inputs.Select(t => t.Name))}");
                continue;
            }
            CheckDimensions(input, tensor, problems);
        }
        foreach (var tensor in graph.Inputs.Where(t => !described.Any(i => string.Equals(i.Name, t.Name, StringComparison.Ordinal))))
        {
            problems.Add($"the graph takes an input '{tensor.Name}' that the contract does not describe");
        }
        if (!graph.Outputs.Contains(Output, StringComparer.Ordinal))
        {
            problems.Add($"it names an output '{Output}' and the graph has {DescribeNames(graph.Outputs)}");
        }
    }

    private static void CheckDimensions(ModelContractInput input, ModelGraphTensor tensor, ImmutableArray<string>.Builder problems)
    {
        var dims = tensor.Dimensions;
        if (input.Channels is not { } channels)
        {
            if (dims.Length > 2)
            {
                problems.Add($"'{input.Name}' is a scalar input in the contract and the graph declares {tensor.Describe()}");
            }
            return;
        }
        if (input.Rank is { } rank and not 4)
        {
            // A per-channel kernel or vector: the channel axis first, and nothing else the contract states (a kernel's
            // size is the runner's to choose).
            if (dims.Length != rank)
            {
                problems.Add($"'{input.Name}' has rank {rank} in the contract and the graph declares {tensor.Describe()}");
                return;
            }
            CheckDimension(input, tensor, "channels", dims[0], channels, problems);
            return;
        }
        if (dims.Length != 4)
        {
            problems.Add($"'{input.Name}' is an NCHW input in the contract and the graph declares {tensor.Describe()}");
            return;
        }
        // A fixed graph dimension must be the stated one; an open one (ORT reports it as non-positive) is the runner's to
        // fill and is accepted, since the contract states what the model was trained on, not what its graph forbids.
        CheckDimension(input, tensor, "channels", dims[1], channels, problems);
        if (input.Height is { } height)
        {
            CheckDimension(input, tensor, "height", dims[2], height, problems);
        }
        if (input.Width is { } width)
        {
            CheckDimension(input, tensor, "width", dims[3], width, problems);
        }
    }

    private static void CheckDimension(ModelContractInput input, ModelGraphTensor tensor, string what, int declared, int stated, ImmutableArray<string>.Builder problems)
    {
        if (declared > 0 && declared != stated)
        {
            problems.Add($"'{input.Name}' has {stated} {what} in the contract and the graph declares {tensor.Describe()}");
        }
    }

    private static string DescribeDomain(ModelDomain domain) => domain switch
    {
        ModelDomain.Linear => "linear pixels",
        ModelDomain.MtfStretched => "MTF-stretched pixels",
        _ => domain.ToString(),
    };

    private static string DescribeChannels(int? channels) => channels is { } n ? $"{n} channel(s)" : "no channel axis (a scalar)";

    private static string DescribeNames(IEnumerable<string> names)
        => names.ToArray() is { Length: > 0 } list ? string.Join(", ", list.Select(n => $"'{n}'")) : "none";

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-9 * Math.Max(1.0, Math.Abs(b));

    private static bool SameBlackPoint(double? fed, double? trained)
        => fed is { } f ? trained is { } t && Near(f, t) : trained is null;

    private static string DescribeBlackPoint(double? sigma)
        => sigma is { } depth ? $"{depth} sky-noise sigma under its median" : "at its minimum";

    private static string DescribeQuantile(double? quantile)
        => quantile is { } q ? $"at the {q} quantile of its pixels" : "with no quantile (at its minimum or by a depth)";

    private static string DescribeArea(bool wellCovered)
        => wellCovered ? "over the well-covered area alone" : "over every covered pixel";

    private static string DescribeContext(int? px, int? down)
        => px is null && down is null
            ? "no context"
            : $"a context of the {px?.ToString() ?? "unstated"} px round each tile at {down?.ToString() ?? "unstated"} times down";
}

/// <summary>
/// A model that was refused because its contract is missing, unreadable or does not agree with the weights, the graph
/// or the runner. The message names the model and every mismatch.
/// </summary>
public sealed class ModelContractException : InvalidOperationException
{
    private ModelContractException(string modelFileName, string message)
        : base(message)
    {
        ModelFileName = modelFileName;
    }

    /// <summary>The model file that was refused.</summary>
    public string ModelFileName { get; }

    internal static ModelContractException Absent(string modelFile, string contractPath)
        => new(modelFile,
            $"Model '{modelFile}' has no contract: '{contractPath}' does not exist. Every TianWen model ships a "
            + $"'{ModelContract.ContractFileName(modelFile)}' beside its .onnx stating the domain and tensors it was trained on, and a "
            + "model that cannot be checked against one is refused, because an unstated input is how the denoiser once ran about "
            + "100x below its training band with nothing to notice. In a checkout the contract is under "
            + "src/TianWen.AI.Imaging/models/; a copy of the .onnx elsewhere needs its contract copied with it.");

    internal static ModelContractException Refused(string modelFile, string contractPath, ImmutableArray<string> problems)
        => new(modelFile,
            $"Model '{modelFile}' was refused by its contract '{contractPath}':{Environment.NewLine}"
            + string.Join(Environment.NewLine, problems.Select(p => "  - " + p))
            + $"{Environment.NewLine}A model is fed only what its contract says it was trained on. Fix the runner, or re-export "
            + "the model with a contract that states what it really was trained on; never edit a contract to make this pass.");
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(ModelContract))]
internal sealed partial class ModelContractJsonContext : JsonSerializerContext
{
}
