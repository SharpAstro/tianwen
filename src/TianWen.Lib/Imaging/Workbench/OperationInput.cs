using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Lib.Imaging.Workbench;

/// <summary>
/// What an operation is handed to work on: a file, or the result of a derived operation that has no file.
/// </summary>
/// <remarks>
/// <para>A verb hands its operation files. In an edit list a stored step's result is a file too, so the step after it
/// reads that file (the plan's rule 2). Only a derived step (a crop) has none: its result is made when the step after it
/// asks, by <see cref="TryRead"/>, and is never written.</para>
/// <para>Each <see cref="TryRead"/> reads or derives again and the caller owns what it gets, so an operation reads an
/// input once.</para>
/// </remarks>
public sealed class OperationInput
{
    /// <summary>Reads or derives the image; false with the reason in words when there is none.</summary>
    public delegate bool Reader([NotNullWhen(true)] out Image? image, out WCS? wcs, [NotNullWhen(false)] out string? refusal);

    private readonly Reader _read;

    private OperationInput(string name, string? path, Reader read)
    {
        Name = name;
        Path = path;
        _read = read;
    }

    /// <summary>What a message calls this input: a file's name, or what a derived image was made from.</summary>
    public string Name { get; }

    /// <summary>The file, when there is one. An operation that carries what is beside or inside its input's file (a
    /// crop: the alignment cards, the map sidecars) can do so only then.</summary>
    public string? Path { get; }

    /// <summary>True for an input made by a derivation (a crop, a solve's solution laid on its input): what it reads is not
    /// what its <see cref="Path"/> file holds, so a process that is handed the file alone would not see it.</summary>
    public bool IsDerived { get; private init; }

    /// <summary>
    /// A folder of frames that a Grade step went over (#2649): the file of its finding (<see cref="GradeFinding"/>), which the stack after
    /// it takes in place of judging the lights itself. Null for any other input.
    /// </summary>
    public string? GradesPath { get; private init; }

    /// <summary>This folder of frames with the finding of the Grade step that went over it (<see cref="GradesPath"/>).</summary>
    public OperationInput WithGrades(string gradesPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(gradesPath);
        return new OperationInput($"{Name}, graded", Path, _read) { IsDerived = IsDerived, GradesPath = gradesPath, MastersFolder = MastersFolder, _maps = _maps };
    }

    /// <summary>
    /// For a folder of frames in a project: where the project keeps the calibration masters built from it (#2567), so the Calibrate, Grade
    /// and Stack steps build each master once and the next step finds it there. A master is taken only where it states the very frames of
    /// its set (<see cref="MasterFrameBuilder.InputSetFingerprint"/>), so a folder shared by the steps never hands one a master of other
    /// frames. Null outside a project (the verb), where a run builds its masters in its own output.
    /// </summary>
    public string? MastersFolder { get; private init; }

    /// <summary>This folder of frames with the project's masters folder (<see cref="MastersFolder"/>).</summary>
    public OperationInput WithMastersFolder(string mastersFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(mastersFolder);
        return new OperationInput(Name, Path, _read) { IsDerived = IsDerived, GradesPath = GradesPath, MastersFolder = mastersFolder, _maps = _maps };
    }

    /// <summary>The image in <paramref name="path"/>, read when asked for.</summary>
    public static OperationInput FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new OperationInput(System.IO.Path.GetFileName(path), path, (out Image? image, out WCS? wcs, out string? refusal) =>
        {
            // A set of frames is an original too, and only the operation that stacks one takes it, by its path.
            if (System.IO.Directory.Exists(path))
            {
                (image, wcs) = (null, null);
                refusal = $"{path} is a folder of frames, and this operation takes an image";
                return false;
            }

            // A file that is no FITS by its name is refused in words and never handed to the FITS reader: a capture
            // (a SER file), or the list a step keeps of the results its run named.
            if (!Image.IsFitsPath(path))
            {
                (image, wcs) = (null, null);
                refusal = $"{path} is no FITS image, and this operation takes one";
                return false;
            }

            if (Image.TryReadFitsFile(path, out image, out wcs))
            {
                refusal = null;
                return true;
            }

            refusal = $"Failed to read FITS file: {path}";
            return false;
        });
    }

    /// <summary>The result of a derived operation, made by <paramref name="derive"/> each time it is asked for.</summary>
    public static OperationInput FromDerivation(string name, Reader derive)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(derive);
        return new OperationInput(name, null, derive) { IsDerived = true };
    }

    /// <summary>
    /// The result of a derived operation that changes no pixel of <paramref name="source"/> (a solve's solution laid on it), so what
    /// describes the source's pixels describes this one's: the derived input keeps the source's file path, with the map sidecars beside
    /// that file, and the maps a source made in memory hands on (<see cref="WithMaps"/>).
    /// </summary>
    public static OperationInput FromDerivation(string name, OperationInput source, Reader derive)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(derive);
        return new OperationInput(name, source.Path, derive) { IsDerived = true, _maps = source._maps };
    }

    /// <summary>The image and its plate solution as they are in the file (or as derived); false with the reason in
    /// words when it cannot be had.</summary>
    public bool TryRead([NotNullWhen(true)] out Image? image, out WCS? wcs, [NotNullWhen(false)] out string? refusal)
        => _read(out image, out wcs, out refusal);

    /// <summary>Reads one of an input's maps (<see cref="ReadMap"/>), or null where it has none of that kind. The input holds it to its grid.</summary>
    public delegate Image? MapReader(MasterMap map);

    private MapReader? _maps;

    /// <summary>
    /// One of the maps the stack kept beside the master, for this input: the sidecar beside its file (a derived input that changes no
    /// pixel keeps its file's), or what its derivation hands on (a crop cuts its source's map with the same rectangle,
    /// <see cref="WithMaps"/>); null where there is none. The one way a step asks for a map, so a step is handed the same one whatever
    /// its input is made of and whichever process runs it. The caller owns and releases it.
    /// </summary>
    /// <remarks>There is no way to ask without the image's size: a map on another grid describes other pixels, and what cuts one before
    /// anything has looked at its size makes it look right.</remarks>
    /// <param name="map">Which map.</param>
    /// <param name="width">The width of this input's image. A map on another grid is let go.</param>
    /// <param name="height">The height of this input's image.</param>
    public Image? ReadMap(MasterMap map, int width, int height)
    {
        var read = _maps is { } handedOn ? handedOn(map)
            : Path is { } path && IntegrationFitsWriter.TryReadMap(path, map, out var beside) ? beside : null;
        if (read is not { } plane)
        {
            return null;
        }

        if (plane.Width == width && plane.Height == height)
        {
            return plane;
        }

        plane.Release();
        return null;
    }

    /// <summary>
    /// Puts one of this input's maps beside the file at <paramref name="path"/>, whose pixels lie where this input's do; nothing
    /// where it has none on that grid. A map that is a file in the stored form is copied as it is, one a derivation makes is written.
    /// </summary>
    /// <param name="path">The file the map goes beside.</param>
    /// <param name="map">Which map.</param>
    /// <param name="width">The file's width.</param>
    /// <param name="height">The file's height.</param>
    /// <param name="exactly">Written so that it reads back to the bit, whatever that takes on the disk, for a file that is gone when
    /// the step is done; false for the form a stack stores its maps in.</param>
    internal void WriteMapBeside(string path, MasterMap map, int width, int height, bool exactly)
    {
        // A copied map may lie on another grid, as it did beside its master; every reader holds a map to its image's grid.
        if (_maps is null && Path is { } own && IntegrationFitsWriter.TryCopyMap(own, map, path))
        {
            return;
        }

        if (ReadMap(map, width, height) is not { } plane)
        {
            return;
        }

        if (exactly)
        {
            IntegrationFitsWriter.WriteMapExactly(path, map, plane);
        }
        else
        {
            IntegrationFitsWriter.WriteMap(path, map, plane);
        }

        plane.Release();
    }

    /// <summary>This input with its maps read by <paramref name="read"/>: how a derivation that moves pixels (a crop) hands its
    /// source's maps on.</summary>
    public OperationInput WithMaps(MapReader read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new OperationInput(Name, Path, _read) { IsDerived = IsDerived, GradesPath = GradesPath, MastersFolder = MastersFolder, _maps = read };
    }

    /// <summary>
    /// The image read as a master: its absent pixels made absent (<see cref="MasterAlignment.MaskAbsent"/>: a master's
    /// uncovered ring is exact zero), which is how every step of a colour composition reads one.
    /// </summary>
    public bool TryReadMaster([NotNullWhen(true)] out Image? master, out WCS? wcs, [NotNullWhen(false)] out string? refusal)
    {
        if (!TryRead(out var image, out wcs, out refusal))
        {
            master = null;
            return false;
        }

        master = MasterAlignment.MaskAbsent(image);
        image.Release();
        return true;
    }
}

/// <summary>How an operation reads several images that have to be on one grid.</summary>
public static class OperationInputs
{
    /// <summary>What an operation says when its images are not on one grid.</summary>
    public const string NotOnOneGrid = "the masters are not on one grid: put them there first (tianwen image align).";

    /// <summary>
    /// Every input read as a master (<see cref="OperationInput.TryReadMaster"/>), in order, with the first plate
    /// solution among them; false with the reason when one will not read or they are not on one grid.
    /// </summary>
    public static bool TryReadMasters(IReadOnlyList<OperationInput> inputs, [NotNullWhen(true)] out Image[]? masters, out WCS? wcs,
        [NotNullWhen(false)] out string? refusal)
    {
        masters = null;
        wcs = null;
        var read = new Image[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            if (!inputs[i].TryReadMaster(out var master, out var masterWcs, out refusal))
            {
                return false;
            }

            read[i] = master;
            wcs ??= masterWcs;
        }

        if (!OnOneGrid(read))
        {
            refusal = NotOnOneGrid;
            return false;
        }

        masters = read;
        refusal = null;
        return true;
    }

    /// <summary>True when every image has the first one's width and height.</summary>
    public static bool OnOneGrid(params ReadOnlySpan<Image> images)
    {
        foreach (var image in images)
        {
            if (image.Width != images[0].Width || image.Height != images[0].Height)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>How an operation writes its result.</summary>
public static class OperationOutput
{
    /// <summary>
    /// Writes a step's result as every step writes one: on the image's own scale, never divided by its own peak, with
    /// the plate solution and the <c>SWMODIFY</c> card (<see cref="SharpenPipeline.SwModifyHeader"/>). Two files a step
    /// wrote still relate as their inputs did.
    /// </summary>
    public static void Write(Image image, string path, WCS? wcs)
        => image.WriteToFitsFile(path, wcs, SharpenPipeline.SwModifyHeader());

    /// <summary>
    /// Writes a result whose every pixel lies where its input's does (a gradient taken out, a balance, a deblur, a starless plate, a denoise),
    /// with the counts beside the input carried to it: how many frames cover a pixel and in how many it was saturated say the same of
    /// the result, and a step after it reads them there. SPCC leaves out the stars that were saturated in the frames, a crop finds
    /// where the master is whole, and a denoise holds a thinly covered border to its own noise.
    /// </summary>
    /// <remarks>
    /// Not the measured noise, which a step that changes the values changes too, nor the rejection map, which no step reads. A map
    /// that is not on the result's grid is left behind. The store takes what is beside a step's result with it
    /// (<see cref="StepStore.CommitAsync(StepStaging, string, System.Threading.CancellationToken)"/>).
    /// </remarks>
    /// <param name="image">The result.</param>
    /// <param name="path">Where it goes. Where that is the input's own file, the counts are beside it already, with the input's other
    /// maps.</param>
    /// <param name="wcs">Its plate solution, or null.</param>
    /// <param name="input">The input it was made of.</param>
    public static void WriteWithCounts(Image image, string path, WCS? wcs, OperationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        Write(image, path, wcs);
        if (input.Path is { } own && MasterCrop.IsSameFile(own, path))
        {
            return;
        }

        // A map an earlier file left at this path describes that file's pixels, and every reader would take it for this one's.
        _ = IntegrationFitsWriter.RemoveCanvasMapSidecars(path);
        input.WriteMapBeside(path, MasterMap.Coverage, image.Width, image.Height, exactly: false);
        input.WriteMapBeside(path, MasterMap.Saturation, image.Width, image.Height, exactly: false);
    }

    /// <summary>
    /// Puts the maps an input made in memory hands on (<see cref="OperationInput.WithMaps"/>) beside the file written of it: what an export of
    /// a crop of a crop, or of a solve after a crop, has beside it. An input that is a file has sidecars of its own, which the crop and the
    /// solve carry with its cards (<see cref="MasterCrop"/>).
    /// </summary>
    /// <param name="input">The input the file was made of.</param>
    /// <param name="path">The file.</param>
    /// <param name="width">The width of the input's image.</param>
    /// <param name="height">The height of the input's image.</param>
    /// <param name="cut">The rectangle of it the file holds; null where that is the whole of it.</param>
    /// <returns>The kinds written, in the words of <see cref="MasterCropResult.Sidecars"/>.</returns>
    internal static IReadOnlyList<string> WriteMapsOf(OperationInput input, string path, int width, int height, PixelRect? cut = null)
    {
        var written = new List<string>();
        foreach (var (map, kind) in (ReadOnlySpan<(MasterMap, string)>)
            [(MasterMap.Coverage, "coverage"), (MasterMap.Saturation, "saturation"), (MasterMap.StandardError, "standard error")])
        {
            if (input.ReadMap(map, width, height) is not { } whole)
            {
                continue;
            }

            var plane = cut is { } rectangle ? whole.Crop(rectangle) : whole;
            IntegrationFitsWriter.WriteMap(path, map, plane);
            written.Add(kind);
            plane.Release();
            if (!ReferenceEquals(plane, whole))
            {
                whole.Release();
            }
        }

        return written;
    }
}
