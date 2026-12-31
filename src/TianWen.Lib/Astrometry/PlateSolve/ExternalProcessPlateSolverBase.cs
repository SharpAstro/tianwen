using TianWen.Lib.Imaging;
using nom.tam.fits;
using nom.tam.util;
using System;
using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.IO;

namespace TianWen.Lib.Astrometry.PlateSolve;

/// <param name="timeProvider">The clock every probe and path-translation timeout runs on, so a test's fake clock ends one when advanced past it.</param>
public abstract class ExternalProcessPlateSolverBase(ITimeProvider timeProvider) : IPlateSolver
{
    protected internal const PlatformID CygwinPlatformId = (PlatformID)('C' << 14 | 'y' << 7 | 'g');

    /// <summary>A program of Cygwin's that Windows starts by itself, with no shell of Cygwin's before it.</summary>
    protected internal const PlatformID CygwinProgramPlatformId = (PlatformID)('C' << 14 | 'y' << 7 | 'p');

    public abstract string Name { get; }

    protected abstract PlatformID CommandPlatform { get; }

    protected abstract string? CommandFolder { get; }

    protected abstract string CommandFile { get; }

    public abstract float Priority { get; }

    /// <summary>
    /// How long the availability probe (<c>&lt;tool&gt; -h</c>) and a path translation may take before the
    /// tool counts as absent. Generous for a cold WSL distro, which boots in a few seconds.
    /// </summary>
    /// <remarks>
    /// <b>A probe with no bound blocked every plate solve in the process, the built-in solver included.</b>
    /// <see cref="PlateSolverFactory"/> awaited every solver's probe before it solved anything (since 2026-12-31 it
    /// asks each only when its turn comes), and against a wedged WSL service <c>wsl solve-field -h</c> never exits:
    /// a <c>tianwen solve</c> hung for 30 minutes on 2026-09-27, and every process that probed left its
    /// <c>wsl.exe</c> pair behind for good (2,444 of them, about 24 GB). An orphan also inherits its parent's standard handles, so it held the output pipe
    /// of whatever ran the CLI, and that caller waited for an end of output that never came.
    /// </remarks>
    protected virtual TimeSpan ProbeTimeout => TimeSpan.FromSeconds(15);

    public virtual async ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var proc = StartRedirectedProcess(CommandFile, ["-h"]);
            if (proc is null)
            {
                return false;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // PlateSolverFactory lets this question run on when its caller stops waiting, so the program may end first: then nothing is left to end the wait, or what it waits for.
            EventHandler atExit = (_, _) => BoundedProcess.KillTree(proc);
            AppDomain.CurrentDomain.ProcessExit += atExit;
            try
            {
                return await WaitForExitOrKillAsync(proc, ProbeTimeout, cancellationToken).ConfigureAwait(false)
                    && proc.ExitCode == 0;
            }
            finally
            {
                AppDomain.CurrentDomain.ProcessExit -= atExit;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The one rule for every external tool (<see cref="BoundedProcess"/>): it never outlives the wait.</summary>
    private protected Task<bool> WaitForExitOrKillAsync(Process proc, TimeSpan? timeout, CancellationToken cancellationToken)
        => BoundedProcess.WaitForExitOrKillAsync(proc, timeout, timeProvider, cancellationToken);

    /// <inheritdoc/>
    public async Task<PlateSolveResult> SolveFileAsync(
        string fitsFile,
        ImageDim? imageDim = default,
        float range = IPlateSolver.DefaultRange,
        WCS? searchOrigin = null,
        double? searchRadius = null,
        CancellationToken cancellationToken = default
    )
    {
        var sw = Stopwatch.StartNew();
        // From the root on, so no name reads as one of the tool's options.
        fitsFile = Path.GetFullPath(fitsFile);
        if (imageDim is { } dim)
        {
            if (dim.PixelScale <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(imageDim), dim.PixelScale, "Pixel scale must be greater than 0");
            }
            if (dim.Width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(imageDim), dim.Width, "Image width  must be greater than 0");
            }
            if (dim.Height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(imageDim), dim.Height, "Image height  must be greater than 0");
            }
            if (range > dim.PixelScale)
            {
                throw new ArgumentOutOfRangeException(nameof(range), range, "Range must be smaller than pixel scale");
            }
        }
        if (range is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(range), range, "Range must be greater than 0");
        }

        // An external solver opens the file itself, so it can only be handed a format it understands.
        // ASTAP reads plain FITS; a tile-compressed .fz or a .tif is not plain FITS, and handing one
        // over produces a generic non-zero exit that reads like "could not solve this field" rather
        // than "could not open this file" -- which is how a .fz master looked like an unsolvable frame.
        var (solveFilePath, isConverted) = await MaterialiseSolvableFileAsync(fitsFile, cancellationToken).ConfigureAwait(false);
        try
        {
            var normalisedFilePath = await NormaliseFilePathAsync(solveFilePath, cancellationToken).ConfigureAwait(false);

            // Clear STALE sidecars before the solver runs, never after. This is a correctness
            // measure, not tidiness: the success check below is `File.Exists(wcsFile)`, and neither
            // the failure path (the throw precedes the inner try) nor a cancelled WaitForExitAsync
            // deletes anything -- so a solve that failed or was interrupted leaves its .wcs behind,
            // and the NEXT solve of that file reads it and returns a PREVIOUS frame's solution as
            // this one's. Silent, and worst exactly where it matters: a mosaic panel or a comet
            // reference frame quietly solved to the wrong sky.
            DeleteSidecars(solveFilePath);

            using var solveFieldProc = StartRedirectedProcess(CommandFile, SolveArguments(normalisedFilePath, imageDim, range, searchOrigin, searchRadius));
            if (solveFieldProc is null)
            {
                return new PlateSolveResult(null, sw.Elapsed);
            }

            var outputLines = new ConcurrentQueue<string>();
            solveFieldProc.OutputDataReceived += (sender, e) => { if (e.Data is string data) { outputLines.Enqueue(data); } };
            solveFieldProc.ErrorDataReceived += (sender, e) => { if (e.Data is string data) { outputLines.Enqueue(data); } };

            solveFieldProc.BeginOutputReadLine();
            solveFieldProc.BeginErrorReadLine();

            // No timeout of our own: a blind solve can rightly take minutes, and the caller's token is the
            // bound. But a cancelled solve must not leave the solver running with no one waiting for it.
            await WaitForExitOrKillAsync(solveFieldProc, timeout: null, cancellationToken).ConfigureAwait(false);

            var wcsFile = Path.ChangeExtension(solveFilePath, ".wcs");
            var hasWCSFile = File.Exists(wcsFile);
            if (solveFieldProc.ExitCode != 0 || !hasWCSFile)
            {
                throw new PlateSolverException($"Failed to solve {normalisedFilePath} file, exit code {solveFieldProc.ExitCode}, has WCS: {hasWCSFile}, log: {string.Join('\n', outputLines)}");
            }

            // The sidecars STAY. They are this run's artifacts and other tools read them --
            // PixInsight, Siril and DS9 all take a .wcs, and .axy / .corr are the detected source
            // list and the star-to-catalogue correspondences we otherwise have no record of. The
            // original justification for deleting them was keeping the tree clean, which they never
            // did: ASTAP writes a .ini we have never deleted, so the policy only ever removed the
            // files we could actually use.
            using var wcsReader = new BufferedFile(wcsFile, FileAccess.ReadWrite, FileShare.Read, 1000 * 2088);
            using var wcs = new Fits(wcsReader);
            return new PlateSolveResult(WCS.FromFits(wcs), sw.Elapsed);
        }
        finally
        {
            if (isConverted)
            {
                // A converted input is a temp file, so its sidecars name a file that is about to stop
                // existing -- which makes them stale by the same rule that keeps the real ones.
                DeleteSidecars(solveFilePath);
                if (File.Exists(solveFilePath))
                {
                    File.Delete(solveFilePath);
                }
            }
        }
    }

    /// <summary>
    /// Sidecars the supported external solvers write beside their INPUT file.
    ///
    /// <para>astrometry.net's <c>solve-field</c> emits most of these; ASTAP writes <c>.wcs</c> plus a
    /// <c>.ini</c> carrying the solution as key/value pairs. Derived from the file the solver was
    /// actually GIVEN, never the original: a converted input means the tool wrote its sidecars beside
    /// the temp file, and looking beside the original would find somebody else's leftovers.</para>
    /// </summary>
    private static readonly ImmutableArray<string> SolverSidecarExtensions =
        [".wcs", ".axy", ".ini", ".corr", ".rdls", ".match", ".solved", ".new"];

    /// <summary>
    /// Removes any sidecar left beside <paramref name="solveInputPath"/>. Best-effort: a sidecar we
    /// cannot delete (locked by a viewer, read-only media) must not fail a solve that would otherwise
    /// succeed, and the staleness it guards against is caught by the caller's own checks either way.
    /// </summary>
    private static void DeleteSidecars(string solveInputPath)
    {
        foreach (var extension in SolverSidecarExtensions)
        {
            var sidecar = Path.ChangeExtension(solveInputPath, extension);
            try
            {
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Extensions this tool can open directly. Anything else is converted to a plain FITS first.
    /// </summary>
    /// <remarks>
    /// Deliberately the conservative set. Over-claiming costs a confusing failure (the tool exits
    /// non-zero with no useful message), while under-claiming costs one temp file and a write, so the
    /// asymmetry says to list only what is certain.
    /// </remarks>
    protected virtual string[] NativeFileExtensions => [".fits", ".fit", ".fts"];

    /// <summary>
    /// Returns a path the external tool can open, converting the input if necessary, and whether the
    /// result is a temporary that the caller must delete.
    /// </summary>
    /// <remarks>
    /// Conversion rather than refusal: a .fz master IS solvable -- TianWen reads it, and the catalog
    /// solver solves it -- so declining it here would remove a capability to fix a bug. It mirrors
    /// <c>IPlateSolver.SolveImageAsync</c>, which already writes a temp FITS for exactly this reason.
    /// </remarks>
    protected virtual async Task<(string Path, bool IsConverted)> MaterialiseSolvableFileAsync(
        string inputFile, CancellationToken cancellationToken = default)
    {
        var ext = Path.GetExtension(inputFile).ToLowerInvariant();
        if (Array.IndexOf(NativeFileExtensions, ext) >= 0)
        {
            return (inputFile, false);
        }

        if (!Image.TryReadImageFile(inputFile, out var image))
        {
            throw new PlateSolverException(
                $"{Name} cannot read {ext} and it could not be converted: {inputFile}");
        }

        var converted = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".fits");
        await Task.Run(() => image.WriteToFitsFile(converted), cancellationToken).ConfigureAwait(false);
        return (converted, true);
    }

    protected abstract ImmutableArray<string> FormatImageDimenstions(ImageDim? imageDim, float range);

    protected abstract ImmutableArray<string> FormatSearchPosition(WCS? searchOrigin, double? searchRadius);

    protected abstract ImmutableArray<string> FormatSolveProcessArgs(string normalisedFilePath, ImmutableArray<string> pixelScale, ImmutableArray<string> searchPosition);

    /// <summary>The tool's arguments for one solve, a word each.</summary>
    internal ImmutableArray<string> SolveArguments(string normalisedFilePath, ImageDim? imageDim, float range, WCS? searchOrigin, double? searchRadius)
        => FormatSolveProcessArgs(normalisedFilePath, FormatImageDimenstions(imageDim, range), FormatSearchPosition(searchOrigin, searchRadius));

    protected virtual Process? StartRedirectedProcess(string proc, ImmutableArray<string> arguments, PlatformID? executionPlatform = default)
        => Process.Start(StartInfoOf(proc, arguments, Environment.OSVersion.Platform == PlatformID.Win32NT ? executionPlatform ?? CommandPlatform : null));

    /// <summary>
    /// How <paramref name="proc"/> is started with <paramref name="arguments"/>. Each is handed over as it is, on every way there:
    /// a file has the name that somebody gave it, so it is a word of its own and never part of a line that a shell reads.
    /// </summary>
    /// <param name="fromWindows">What Windows starts: a tool of its own, one of Cygwin's (over its login shell, or by itself), or one in WSL. Null on any other system, whose own tool it is.</param>
    internal ProcessStartInfo StartInfoOf(string proc, ImmutableArray<string> arguments, PlatformID? fromWindows)
    {
        var start = fromWindows switch
        {
            null or PlatformID.Win32NT => new ProcessStartInfo(FullNativeCmdPath(proc), arguments),
            // A login shell, which knows Cygwin's folders. It runs the words after its script and reads none of them.
            CygwinPlatformId => new ProcessStartInfo(FullNativeCmdPath("bash"), CygwinCommandLine(["-l", "-c", "exec \"$0\" \"$@\"", proc, .. arguments])),
            CygwinProgramPlatformId => new ProcessStartInfo(FullNativeCmdPath(proc), CygwinCommandLine(arguments)),
            // The program itself, with no shell of the distribution's in between.
            _ => new ProcessStartInfo("wsl", ["--exec", proc, .. arguments]),
        };
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        if (fromWindows is not (null or PlatformID.Win32NT))
        {
            // These print UTF-8, where .NET would read the console's code page.
            start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
        }
        if (fromWindows is CygwinPlatformId or CygwinProgramPlatformId)
        {
            // The charset that Cygwin's runtime reads the line in: before a letter that its locale does not have, an old one (2.11) takes
            // the quotes for a part of the word, and knows C.UTF-8 no better. This one goes before LANG and LC_CTYPE, whoever set them.
            start.Environment["LC_ALL"] = "en_US.UTF-8";
        }
        return start;
    }

    /// <summary>
    /// The command line of a program of Cygwin's. Windows hands a program one line, and Cygwin's take their words out of it by rules of
    /// their own: outside double quotes an apostrophe opens a quote, braces and wildcards are filled in, and <c>@</c> names a file with
    /// more words. A list of .NET's has quotes only round what holds a blank or a quote. So here every word stands in double quotes, a
    /// quote in it escaped, and the backslashes before one, which both read alike.
    /// </summary>
    private static string CygwinCommandLine(ImmutableArray<string> words)
    {
        var line = new StringBuilder();
        foreach (var word in words)
        {
            line.Append(line.Length > 0 ? " \"" : "\"");
            var backslashes = 0;
            foreach (var c in word)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                line.Append('\\', c == '"' ? 2 * backslashes + 1 : backslashes).Append(c);
                backslashes = 0;
            }
            line.Append('\\', 2 * backslashes).Append('"');
        }
        return line.ToString();
    }

    protected virtual async Task<string> NormaliseFilePathAsync(string fitsFile, CancellationToken cancellationToken = default)
    {
        // if we are not on Windows or the command is a native windows command or cygwin
        if (Environment.OSVersion.Platform != PlatformID.Win32NT || CommandPlatform == PlatformID.Win32NT)
        {
            return fitsFile;
        }

        using var pathTranslateProc = (
            CommandPlatform == CygwinPlatformId
                ? StartRedirectedProcess("cygpath", [fitsFile], executionPlatform: CygwinProgramPlatformId)
                : StartRedirectedProcess("wslpath", [fitsFile])
            )
            ?? throw new PlateSolverException($"Failed to start process for {fitsFile}");

        string? line = null;
        var errorLog = new ConcurrentQueue<string>();
        pathTranslateProc.OutputDataReceived += (sender, e) => { if (e.Data is string data && !string.IsNullOrWhiteSpace(data)) { _ = Interlocked.CompareExchange(ref line, data, null); } };
        pathTranslateProc.ErrorDataReceived += (sender, e) => { if (e.Data is string data && !string.IsNullOrWhiteSpace(data)) { errorLog.Enqueue(data); } };
        pathTranslateProc.BeginOutputReadLine();
        pathTranslateProc.BeginErrorReadLine();

        // Goes through the same WSL as the probe, so it hangs the same way when the service is wedged.
        if (!await WaitForExitOrKillAsync(pathTranslateProc, ProbeTimeout, cancellationToken).ConfigureAwait(false))
        {
            throw new PlateSolverException($"Translating {fitsFile} path timed out after {ProbeTimeout.TotalSeconds:0} s");
        }

        if (pathTranslateProc.ExitCode == 0)
        {
            if (line?.Trim() is string trimmed)
            {
                return trimmed;
            }
            else
            {
                throw new PlateSolverException($"Translating {fitsFile} path failed as no output was received: {string.Join('\n', errorLog)}");
            }
        }
        else
        {
            throw new PlateSolverException($"Translating {fitsFile} path failed with error {pathTranslateProc.ExitCode}, error log: {string.Join('\n', errorLog)}");
        }
    }

    string FullNativeCmdPath(string cmd) =>
        CommandFolder is string folder && !string.IsNullOrEmpty(folder) && Directory.Exists(folder)
            ? Path.Combine(folder, cmd)
            : cmd;
}
