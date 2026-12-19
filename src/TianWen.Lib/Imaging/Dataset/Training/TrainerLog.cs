using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>One optional term of a step line (<c>under 4.2585e-01 on 93.2 % of the pixels</c>): its name, its value when
/// the word after the name is a number, and the term's whole text.</summary>
public readonly record struct TrainerTerm(string Name, double? Value, string Text);

/// <summary>
/// One step line of <c>training/denoise/n2n_smoke.py</c> (<c>step   6000/6000  loss 0.00010  coarse 4.86e-06   20.2 tiles/s
/// elapsed  39.7 min</c>). <see cref="Segment"/> counts the runs one log holds: a step that does not move on from the last
/// one, or a new total, starts the next; a resume from a checkpoint (<c>resumed from ... after step N</c>) does not, and
/// replaces what the segment logged past step N. <see cref="Key"/> is the line's identity, its text from <c>step</c> to
/// <c>min</c> with each run of spaces as one, so a copy of the line behind a chain's prefix has the trainer's key;
/// <see cref="Copied"/> says the line had such a prefix.
/// </summary>
public sealed record TrainerStep(int Step, int Steps, double Loss, ImmutableArray<TrainerTerm> Terms, double TilesPerSecond, double ElapsedMinutes, int Segment = 0,
    ulong Key = 0, bool Copied = false);

/// <summary>
/// One run of one log as <see cref="TrainerLog.FindCopies"/> weighs it: the log's path, the run's segment in it, the keys of
/// its step lines, whether any of them was copied behind a prefix, and when the log was last written.
/// </summary>
public sealed record TrainerRunLines(string Path, int Segment, ImmutableArray<ulong> Keys, bool Copied, DateTime LastWriteUtc);

/// <summary>
/// What a log says about the data its run trains on: the caches it names (<c>rows of {cache}: ...</c>, a printed command
/// line's <c>--cache</c>, <c>cached N cells ... -> {cache}/tiles.f16</c>), the exports it prepared from (<c>per-pixel noise
/// planes: ... from {export}</c>), its extra caches (<c>extra cache ON: ... of {cache}, ...</c>), and whether it says its
/// draws carry stars (<c>catalogue ON (--catalogue</c>, <c>objective: drawn stars' pixels</c>). Paths are as printed, each
/// once, in the order the log first names them; <see cref="TrainingGoals.ForRun"/> turns them into the run's goal.
/// </summary>
public sealed record TrainerRunFacts(ImmutableArray<string> Caches, ImmutableArray<string> Exports, ImmutableArray<string> ExtraCaches, bool StarPlanes)
{
    /// <summary>Nothing said yet.</summary>
    public static TrainerRunFacts Empty { get; } = new([], [], [], false);
}

/// <summary>
/// One held-out line (<c>val    500   held-out 1.234567e-04   window 1.198765e-04   best 1.198765e-04 at 500   lr 0.001</c>):
/// <see cref="Best"/> is infinite until the plateau window has filled, <see cref="Rate"/> is the trunk's rate with each group
/// that has its own beside it, and <see cref="Note"/> is what the schedule did (<c>plateau: rate halved ...</c>), or empty.
/// </summary>
public sealed record TrainerHeldOut(int Step, double HeldOut, double Window, double Best, int BestStep, string Rate, string Note, int Segment = 0);

/// <summary>
/// What a trainer log holds so far, read incrementally (<see cref="TrainerLog.ReadMore"/>): the byte offset of the first
/// line not yet read whole, the file's identity, every step and held-out line, and the segment bookkeeping. Immutable, so
/// a reader can publish a new one while requests read the old.
/// </summary>
public sealed record TrainerLogState(
    long Offset,
    DateTime CreatedUtc,
    ImmutableArray<TrainerStep> Steps,
    ImmutableArray<TrainerHeldOut> HeldOut,
    int Segment,
    int LastStep,
    int LastStepLine,
    int SegmentTotal,
    bool EndedAfterLastStep,
    int HeadLength = 0,
    long HeadHash = 0,
    int TailLength = 0,
    long TailHash = 0)
{
    /// <summary>Nothing read yet.</summary>
    public static TrainerLogState Empty { get; } = new(0, default, [], [], 0, -1, -1, -1, false);

    /// <summary>What the log says about the data its runs train on.</summary>
    public TrainerRunFacts Facts { get; init; } = TrainerRunFacts.Empty;

    /// <summary>How many runs the log holds (one more than the last segment's index), 0 before any step line.</summary>
    public int Segments => Steps.IsEmpty && HeldOut.IsEmpty ? 0 : Segment + 1;
}

/// <summary>Whether a run still trains.</summary>
public enum TrainerRunState
{
    /// <summary>Still writing step lines.</summary>
    Live,

    /// <summary>Finished, stopped, or quiet for longer than it ever is between lines.</summary>
    Ended,
}

/// <summary>A run as the board lists it: its last segment's state, last step, best held-out and time left.</summary>
public sealed record TrainerRunSummary(
    TrainerRunState State,
    bool Finished,
    TrainerStep? Last,
    double? BestHeldOut,
    int? BestHeldOutStep,
    double? MinutesLeft);

/// <summary>
/// Reads <c>training/denoise/n2n_smoke.py</c>'s progress, which exists only as its stdout: a step line every
/// <c>--log-every</c> steps and a held-out line every <c>--val-every</c> (its print statements are the format). Lines are
/// matched without anchoring, since a chain prefixes the lines it copies (<c>12-19 18:54 train c s0: ... | step ...</c>).
/// </summary>
public static partial class TrainerLog
{
    /// <summary>How much of a log's end <see cref="HasStepLine"/> is given to decide whether a file is a trainer's log.</summary>
    public const int RecogniseTailBytes = 128 * 1024;

    // A run can be this quiet and still be live, however short its own intervals.
    private static readonly TimeSpan QuietFloor = TimeSpan.FromMinutes(15);

    // A partial line longer than this (no line end in it) is no trainer line: it is passed over rather than held.
    private const int MaxLineBytes = 64 * 1024;

    // The step line: "  step {step:6d}/{steps}  loss {loss:.5f}{terms}  {rate:5.1f} tiles/s  elapsed {minutes:5.1f} min". The
    // optional terms sit between the loss and the rate, each after two spaces.
    [GeneratedRegex(@"\bstep\s+(?<step>\d+)/(?<steps>\d+)\s+loss\s+(?<loss>\S+)(?<terms>.*?)\s+(?<rate>[\d.]+)\s+tiles/s\s+elapsed\s+(?<elapsed>[\d.]+)\s+min", RegexOptions.CultureInvariant)]
    private static partial Regex StepLine();

    // The held-out line: "  val  {step:6d}   held-out {h:.6e}   window {v:.6e}   best {b:.6e} at {at}   lr {rates}   {note}".
    // The rate is rates_text: the trunk's, then "(name rate, ...)" for each group with a rate of its own; a number is
    // Python's, so nan and inf too. "held-out main", "as mono" and "with blank planes" do not fit a number there.
    [GeneratedRegex(@"\bval\s+(?<step>\d+)\s+held-out\s+(?<held>[-+]?(?:[0-9.]+(?:[eE][-+]?\d+)?|inf|nan))\s+window\s+(?<window>\S+)\s+best\s+(?<best>\S+)\s+at\s+(?<at>\d+)\s+lr\s+(?<lr>\S+(?:\s+\([^)]*\))?)\s*(?<note>.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HeldOutLine();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex TermSeparator();

    // A run moved to a new node (an Azure spot eviction) goes on from its last checkpoint: "resumed from {path} after step
    // {step} (best ...". What it logged past that step is trained again, so those lines are replaced, not a new run.
    [GeneratedRegex(@"\bresumed from .+ after step (?<step>\d+) \(best ", RegexOptions.CultureInvariant)]
    private static partial Regex ResumeLine();

    // The lines in which a run names the data it trains on (TrainerRunFacts): the rows it checks, a printed command line's
    // --cache (never --extra-cache), the cache it prepared, the export its noise planes came from, its extra cache, and the
    // two statements that its draws carry stars.
    [GeneratedRegex(@"\brows of (?<path>.+?): (?:NOT checked|\d+ cells)", RegexOptions.CultureInvariant)]
    private static partial Regex RowsOfLine();

    [GeneratedRegex(@"(?<![\w-])--cache(?:\s+|=)(?<path>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex CacheArgument();

    [GeneratedRegex(@"\bcached \d+ cells\b.*?-> (?<path>.+?)[\\/]tiles\.f16\b", RegexOptions.CultureInvariant)]
    private static partial Regex CachedLine();

    [GeneratedRegex(@"\bper-pixel noise planes: .*? from (?<path>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex NoisePlanesLine();

    [GeneratedRegex(@"\bextra cache ON: .*? of (?<path>.+?), [\d.]+% of the training draw", RegexOptions.CultureInvariant)]
    private static partial Regex ExtraCacheLine();

    [GeneratedRegex(@"\bcatalogue ON \(--catalogue|\bobjective: drawn stars' pixels", RegexOptions.CultureInvariant)]
    private static partial Regex StarDataLine();

    // What the trainer prints once a run is over: its save, its memory line, an early stop or the cap note.
    [GeneratedRegex(@"\bsaved -> |\bpeak GPU memory:|\bstopped at step \d+:|\breached the \d+-step cap\b", RegexOptions.CultureInvariant)]
    private static partial Regex EndLine();

    /// <summary>Parses one step line, wherever it sits in the line.</summary>
    public static bool TryParseStep(string line, [NotNullWhen(true)] out TrainerStep? step)
    {
        step = null;
        var match = StepLine().Match(line);
        if (!match.Success
            || !int.TryParse(match.Groups["step"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            || !int.TryParse(match.Groups["steps"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var steps)
            || !TryParsePythonFloat(match.Groups["loss"].ValueSpan, out var loss)
            || !TryParsePythonFloat(match.Groups["rate"].ValueSpan, out var rate)
            || !TryParsePythonFloat(match.Groups["elapsed"].ValueSpan, out var elapsed))
        {
            return false;
        }
        step = new TrainerStep(at, steps, loss, ParseTerms(match.Groups["terms"].Value), rate, elapsed, 0, LineKey(match.ValueSpan),
            !line.AsSpan(0, match.Index).IsWhiteSpace());
        return true;
    }

    // A step line's identity: its text from "step" to "min", each run of spaces as one, hashed. Never 0.
    private static ulong LineKey(ReadOnlySpan<char> text)
    {
        Span<char> folded = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space && length > 0)
            {
                folded[length++] = ' ';
            }
            space = false;
            folded[length++] = c;
        }
        var key = XxHash64.HashToUInt64(MemoryMarshal.AsBytes(folded[..length]));
        return key == 0 ? 1 : key;
    }

    // "  under 4.2585e-01 on 93.2 % of the pixels  coarse 4.8603e-06": split on two or more spaces; each part's first word
    // is its name, its second its value when it is a number.
    private static ImmutableArray<TrainerTerm> ParseTerms(string terms)
    {
        var trimmed = terms.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }
        var parts = TermSeparator().Split(trimmed);
        var result = ImmutableArray.CreateBuilder<TrainerTerm>(parts.Length);
        foreach (var part in parts)
        {
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }
            double? value = words.Length > 1 && TryParsePythonFloat(words[1], out var number) ? number : null;
            result.Add(new TrainerTerm(words[0], value, part));
        }
        return result.ToImmutable();
    }

    /// <summary>Parses one held-out line; the other <c>val</c> lines (<c>held-out main</c>, <c>as mono</c>, <c>with blank
    /// planes</c>) are not one.</summary>
    public static bool TryParseHeldOut(string line, [NotNullWhen(true)] out TrainerHeldOut? heldOut)
    {
        heldOut = null;
        var match = HeldOutLine().Match(line);
        if (!match.Success
            || !int.TryParse(match.Groups["step"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var step)
            || !TryParsePythonFloat(match.Groups["held"].ValueSpan, out var held)
            || !TryParsePythonFloat(match.Groups["window"].ValueSpan, out var window)
            || !TryParsePythonFloat(match.Groups["best"].ValueSpan, out var best)
            || !int.TryParse(match.Groups["at"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var at))
        {
            return false;
        }
        heldOut = new TrainerHeldOut(step, held, window, best, at, match.Groups["lr"].Value, match.Groups["note"].Value);
        return true;
    }

    /// <summary>A number as Python prints it, <c>inf</c>, <c>-inf</c> and <c>nan</c> included.</summary>
    public static bool TryParsePythonFloat(ReadOnlySpan<char> text, out double value)
    {
        var body = text.Length > 0 && (text[0] == '-' || text[0] == '+') ? text[1..] : text;
        var negative = text.Length > 0 && text[0] == '-';
        if (body.Equals("inf", StringComparison.OrdinalIgnoreCase) || body.Equals("infinity", StringComparison.OrdinalIgnoreCase))
        {
            value = negative ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }
        if (body.Equals("nan", StringComparison.OrdinalIgnoreCase))
        {
            value = double.NaN;
            return true;
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    /// <summary>Whether <paramref name="tail"/> (a log's last bytes) holds a step line.</summary>
    public static bool HasStepLine(ReadOnlySpan<byte> tail)
    {
        // Cheap first: a log with no "tiles/s" in its tail is no trainer's, and most logs are not.
        var marker = "tiles/s"u8;
        var at = tail.IndexOf(marker);
        while (at >= 0)
        {
            var start = tail[..at].LastIndexOfAny((byte)'\r', (byte)'\n') + 1;
            var endRel = tail[at..].IndexOfAny((byte)'\r', (byte)'\n');
            var end = endRel < 0 ? tail.Length : at + endRel;
            if (TryParseStep(Encoding.UTF8.GetString(tail[start..end]), out _))
            {
                return true;
            }
            var next = tail[end..].IndexOf(marker);
            at = next < 0 ? -1 : end + next;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="state"/> with the lines written to <paramref name="path"/> since it was taken: only whole lines (ended
    /// by <c>\r</c> or <c>\n</c>), read from the kept offset with every share another process may hold, and read from the
    /// start again when the file shrank or was made anew. The same state comes back when nothing was added.
    /// </summary>
    public static TrainerLogState ReadMore(TrainerLogState state, string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var created = File.GetCreationTimeUtc(path);
        var length = stream.Length;
        // A file truncated and rewritten in place keeps its creation time on Windows, so the first bytes the kept state was
        // read from are checked too: a relaunch that grew past the old offset is read from its start, not its middle.
        if (length < state.Offset || (state.Offset > 0 && created != state.CreatedUtc)
            || (state.HeadLength > 0 && HashWindow(stream, 0, state.HeadLength).Hash != state.HeadHash)
            || (state.TailLength > 0 && HashWindow(stream, state.Offset - state.TailLength, state.TailLength).Hash != state.TailHash))
        {
            state = TrainerLogState.Empty;
        }
        if (state.CreatedUtc != created)
        {
            state = state with { CreatedUtc = created };
        }
        if (length == state.Offset)
        {
            return state;
        }
        stream.Seek(state.Offset, SeekOrigin.Begin);
        var buffer = new byte[1 << 20];
        var carried = 0;
        var offset = state.Offset;
        var builder = new Accumulator(state);
        int read;
        while ((read = stream.Read(buffer, carried, buffer.Length - carried)) > 0)
        {
            var filled = carried + read;
            var span = buffer.AsSpan(0, filled);
            var lastEnd = span.LastIndexOfAny((byte)'\r', (byte)'\n');
            if (lastEnd < 0)
            {
                if (filled == buffer.Length)
                {
                    // No line end in a whole buffer: no trainer line, so it is passed over.
                    offset += filled;
                    carried = 0;
                }
                else
                {
                    carried = filled;
                }
                continue;
            }
            builder.AddLines(span[..(lastEnd + 1)]);
            offset += lastEnd + 1;
            var rest = filled - (lastEnd + 1);
            if (rest > MaxLineBytes)
            {
                offset += rest;
                rest = 0;
            }
            else
            {
                buffer.AsSpan(lastEnd + 1, rest).CopyTo(buffer);
            }
            carried = rest;
        }
        var (headLength, headHash) = HashWindow(stream, 0, (int)Math.Min(HeadBytes, offset));
        // The window just before the offset too: a relaunch whose banner is byte-identical to the old run's still differs
        // where the old run had got to.
        var tailLength = (int)Math.Min(HeadBytes, offset);
        var (tailRead, tailHash) = HashWindow(stream, offset - tailLength, tailLength);
        return builder.ToState(offset) with { HeadLength = headLength, HeadHash = headHash, TailLength = tailRead, TailHash = tailHash };
    }

    private const int HeadBytes = 256;

    // The hash of the length bytes of the file from start, and how many bytes that was.
    private static (int Length, long Hash) HashWindow(FileStream stream, long start, int length)
    {
        if (length <= 0 || start < 0)
        {
            return (0, 0);
        }
        Span<byte> window = stackalloc byte[HeadBytes];
        stream.Seek(start, SeekOrigin.Begin);
        var got = stream.ReadAtLeast(window[..Math.Min(length, HeadBytes)], Math.Min(length, HeadBytes), throwOnEndOfStream: false);
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(window[..got], hash);
        return (got, BitConverter.ToInt64(hash));
    }

    /// <summary><paramref name="state"/> with the whole lines of <paramref name="text"/> added (a last line without its end is
    /// left out, as <see cref="ReadMore"/> leaves it for the next read).</summary>
    public static TrainerLogState Append(TrainerLogState state, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var lastEnd = bytes.AsSpan().LastIndexOfAny((byte)'\r', (byte)'\n');
        if (lastEnd < 0)
        {
            return state;
        }
        var builder = new Accumulator(state);
        builder.AddLines(bytes.AsSpan(0, lastEnd + 1));
        return builder.ToState(state.Offset + lastEnd + 1);
    }

    // Adds lines to a state's arrays and keeps its segment bookkeeping.
    private sealed class Accumulator(TrainerLogState state)
    {
        private readonly ImmutableArray<TrainerStep>.Builder _steps = state.Steps.ToBuilder();
        private readonly ImmutableArray<TrainerHeldOut>.Builder _heldOut = state.HeldOut.ToBuilder();
        private int _segment = state.Segment;
        private int _lastStep = state.LastStep;
        private int _lastStepLine = state.LastStepLine;
        private int _segmentTotal = state.SegmentTotal;
        private bool _ended = state.EndedAfterLastStep;
        private bool _any = !state.Steps.IsEmpty || !state.HeldOut.IsEmpty;
        private readonly ImmutableArray<string>.Builder _caches = state.Facts.Caches.ToBuilder();
        private readonly ImmutableArray<string>.Builder _exports = state.Facts.Exports.ToBuilder();
        private readonly ImmutableArray<string>.Builder _extraCaches = state.Facts.ExtraCaches.ToBuilder();
        private bool _starPlanes = state.Facts.StarPlanes;
        private bool _factsChanged;

        public void AddLines(ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length > 0)
            {
                var end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
                var line = end < 0 ? bytes : bytes[..end];
                bytes = end < 0 ? [] : bytes[(end + 1)..];
                // Only a line with "tiles/s", "val" or an end word can matter; most lines are passed over before decoding.
                if (line.Length < 8 || (line.IndexOf("tiles/s"u8) < 0 && line.IndexOf("val"u8) < 0 && line.IndexOf("saved"u8) < 0
                    && line.IndexOf("peak"u8) < 0 && line.IndexOf("stopped"u8) < 0 && line.IndexOf("reached"u8) < 0
                    && line.IndexOf("resumed"u8) < 0 && line.IndexOf("rows of"u8) < 0 && line.IndexOf("--cache"u8) < 0
                    && line.IndexOf("cached"u8) < 0 && line.IndexOf("noise planes"u8) < 0 && line.IndexOf("extra cache"u8) < 0
                    && line.IndexOf("catalogue ON"u8) < 0 && line.IndexOf("drawn stars"u8) < 0))
                {
                    continue;
                }
                Add(Encoding.UTF8.GetString(line));
            }
        }

        private void Add(string line)
        {
            if (TryParseStep(line, out var step))
            {
                // A step that does not move on from the last step line, goes back, or names another total starts the next run.
                if (_any && (step.Step < _lastStep || step.Step == _lastStepLine || (_segmentTotal >= 0 && step.Steps != _segmentTotal)))
                {
                    _segment++;
                }
                _any = true;
                _lastStep = step.Step;
                _lastStepLine = step.Step;
                _segmentTotal = step.Steps;
                _ended = false;
                _steps.Add(step with { Segment = _segment });
            }
            else if (TryParseHeldOut(line, out var held))
            {
                if (_any && held.Step < _lastStep)
                {
                    _segment++;
                    _lastStepLine = -1;
                    _segmentTotal = -1;
                }
                _any = true;
                _lastStep = held.Step;
                _heldOut.Add(held with { Segment = _segment });
            }
            else if (ResumeLine().Match(line) is { Success: true } resume
                && int.TryParse(resume.Groups["step"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var from))
            {
                // The same run again from its checkpoint: what this segment logged past it is replaced by what follows.
                while (_steps.Count > 0 && _steps[^1].Segment == _segment && _steps[^1].Step > from)
                {
                    _steps.RemoveAt(_steps.Count - 1);
                }
                while (_heldOut.Count > 0 && _heldOut[^1].Segment == _segment && _heldOut[^1].Step > from)
                {
                    _heldOut.RemoveAt(_heldOut.Count - 1);
                }
                _lastStep = from;
                _lastStepLine = -1;
                _ended = false;
            }
            else if (EndLine().IsMatch(line))
            {
                _ended = true;
            }
            else
            {
                AddFacts(line);
            }
        }

        // What the line says about the data its run trains on.
        private void AddFacts(string line)
        {
            if (RowsOfLine().Match(line) is { Success: true } rows)
            {
                Note(_caches, rows.Groups["path"].Value);
            }
            foreach (Match argument in CacheArgument().Matches(line))
            {
                Note(_caches, argument.Groups["path"].Value);
            }
            if (CachedLine().Match(line) is { Success: true } cached)
            {
                Note(_caches, cached.Groups["path"].Value);
            }
            if (NoisePlanesLine().Match(line) is { Success: true } planes)
            {
                Note(_exports, planes.Groups["path"].Value);
            }
            if (ExtraCacheLine().Match(line) is { Success: true } extra)
            {
                Note(_extraCaches, extra.Groups["path"].Value);
            }
            if (!_starPlanes && StarDataLine().IsMatch(line))
            {
                _starPlanes = true;
                _factsChanged = true;
            }
        }

        private void Note(ImmutableArray<string>.Builder paths, string path)
        {
            if (path.Length > 0 && !paths.Contains(path))
            {
                paths.Add(path);
                _factsChanged = true;
            }
        }

        public TrainerLogState ToState(long offset) => new(offset, state.CreatedUtc, _steps.ToImmutable(), _heldOut.ToImmutable(), _segment, _lastStep,
            _lastStepLine, _segmentTotal, _ended)
        {
            Facts = _factsChanged ? new TrainerRunFacts(_caches.ToImmutable(), _exports.ToImmutable(), _extraCaches.ToImmutable(), _starPlanes) : state.Facts,
        };
    }

    /// <summary>Each run in <paramref name="log"/> as <see cref="FindCopies"/> weighs it, one per segment in order; a segment
    /// with no step line has no keys.</summary>
    public static ImmutableArray<TrainerRunLines> LinesOf(TrainerLogState log, string path, DateTime lastWriteUtc)
    {
        var count = log.Segments;
        var keys = new HashSet<ulong>[count];
        var order = new List<ulong>[count];
        var copied = new bool[count];
        foreach (var step in log.Steps)
        {
            if (step.Segment >= count)
            {
                continue;
            }
            if ((keys[step.Segment] ??= []).Add(step.Key))
            {
                (order[step.Segment] ??= []).Add(step.Key);
            }
            copied[step.Segment] |= step.Copied;
        }
        var runs = ImmutableArray.CreateBuilder<TrainerRunLines>(count);
        for (var segment = 0; segment < count; segment++)
        {
            runs.Add(new TrainerRunLines(path, segment, order[segment] is { } lines ? [.. lines] : [], copied[segment], lastWriteUtc));
        }
        return runs.MoveToImmutable();
    }

    /// <summary>
    /// Which runs only copy another's lines: a chain's or a launcher's log keeps a run's last step line behind its own words,
    /// a watcher copies them as they come, a log is copied whole to another folder. Every step line is held by its fullest
    /// run: the one with the most step lines, then one the trainer wrote over one with copied lines, then the later
    /// written, then the first by path. A run that is the fullest for none of its lines is a copy, and its entry lists the
    /// runs that hold its lines; a run of its own has an empty entry. Two runs that share some lines and each have one the
    /// other lacks are both kept.
    /// </summary>
    public static ImmutableArray<ImmutableArray<int>> FindCopies(IReadOnlyList<TrainerRunLines> runs)
    {
        var fullest = new Dictionary<ulong, int>();
        for (var i = 0; i < runs.Count; i++)
        {
            foreach (var key in runs[i].Keys)
            {
                if (!fullest.TryGetValue(key, out var holder) || IsFuller(runs, i, holder))
                {
                    fullest[key] = i;
                }
            }
        }
        var copies = ImmutableArray.CreateBuilder<ImmutableArray<int>>(runs.Count);
        for (var i = 0; i < runs.Count; i++)
        {
            var holders = new SortedSet<int>();
            foreach (var key in runs[i].Keys)
            {
                var holder = fullest[key];
                if (holder == i)
                {
                    holders.Clear();
                    break;
                }
                holders.Add(holder);
            }
            copies.Add([.. holders]);
        }
        return copies.MoveToImmutable();
    }

    // Whether run a is fuller than run b, by FindCopies' order; every two runs differ in it.
    private static bool IsFuller(IReadOnlyList<TrainerRunLines> runs, int a, int b)
    {
        var (x, y) = (runs[a], runs[b]);
        if (x.Keys.Length != y.Keys.Length)
        {
            return x.Keys.Length > y.Keys.Length;
        }
        if (x.Copied != y.Copied)
        {
            return !x.Copied;
        }
        if (x.LastWriteUtc != y.LastWriteUtc)
        {
            return x.LastWriteUtc > y.LastWriteUtc;
        }
        var byPath = string.CompareOrdinal(x.Path, y.Path);
        if (byPath != 0)
        {
            return byPath < 0;
        }
        return x.Segment != y.Segment ? x.Segment > y.Segment : a < b;
    }

    /// <summary>
    /// One run of a log that holds several, as the board lists it: the last segment as <see cref="Summarise(TrainerLogState,
    /// DateTime, DateTime, string?)"/> has it, an earlier one ended (the next began after it).
    /// </summary>
    public static TrainerRunSummary Summarise(TrainerLogState log, int segment, DateTime lastWriteUtc, DateTime nowUtc, string? status)
    {
        if (segment >= log.Segment)
        {
            return Summarise(log, lastWriteUtc, nowUtc, status);
        }
        TrainerStep? last = null;
        for (var i = log.Steps.Length - 1; i >= 0; i--)
        {
            if (log.Steps[i].Segment == segment)
            {
                last = log.Steps[i];
                break;
            }
        }
        var (best, bestAt) = BestHeldOut(log, segment);
        return new TrainerRunSummary(TrainerRunState.Ended, last is { } l && l.Step >= l.Steps, last, best, bestAt, null);
    }

    // The segment's best held-out: the schedule's own best once its window has filled, else the lowest reading.
    private static (double? Best, int? BestStep) BestHeldOut(TrainerLogState log, int segment)
    {
        TrainerHeldOut? lastHeld = null;
        double? lowest = null;
        int? lowestAt = null;
        for (var i = log.HeldOut.Length - 1; i >= 0 && log.HeldOut[i].Segment >= segment; i--)
        {
            var held = log.HeldOut[i];
            if (held.Segment != segment)
            {
                continue;
            }
            lastHeld ??= held;
            if (double.IsFinite(held.HeldOut) && (lowest is not { } low || held.HeldOut <= low))
            {
                lowest = held.HeldOut;
                lowestAt = held.Step;
            }
        }
        return lastHeld is { } h && double.IsFinite(h.Best) ? (h.Best, h.BestStep) : (lowest, lowestAt);
    }

    /// <summary>
    /// The last run in <paramref name="log"/> as the board lists it: live while it has not reached its total, has no end
    /// line, no <c>.status</c> beside it that ended it, and has written within <see cref="QuietLimit"/> of
    /// <paramref name="nowUtc"/>.
    /// </summary>
    public static TrainerRunSummary Summarise(TrainerLogState log, DateTime lastWriteUtc, DateTime nowUtc, string? status)
    {
        TrainerStep? last = log.Steps.IsEmpty ? null : log.Steps[^1];
        var segment = last?.Segment ?? log.Segment;
        var (best, bestAt) = BestHeldOut(log, segment);
        var finished = last is { } l && l.Step >= l.Steps;
        var statusWord = status is { } st ? st.Split(' ', ':', '\t')[0].ToLowerInvariant() : "";
        var ended = finished || log.EndedAfterLastStep || statusWord is "done" or "failed" or "stopped"
            || nowUtc - lastWriteUtc > QuietLimit(log) || last is null;
        double? minutesLeft = null;
        if (!ended && last is { } current)
        {
            var perStep = MinutesPerStep(log, current);
            minutesLeft = perStep is { } rate ? (current.Steps - current.Step) * rate : null;
        }
        return new TrainerRunSummary(ended ? TrainerRunState.Ended : TrainerRunState.Live, finished, last, best, bestAt, minutesLeft);
    }

    // Minutes per step between the segment's last two step lines, or over its whole elapsed time with one.
    private static double? MinutesPerStep(TrainerLogState log, TrainerStep last)
    {
        if (log.Steps.Length >= 2 && log.Steps[^2] is var previous && previous.Segment == last.Segment && last.Step > previous.Step
            && last.ElapsedMinutes > previous.ElapsedMinutes)
        {
            return (last.ElapsedMinutes - previous.ElapsedMinutes) / (last.Step - previous.Step);
        }
        return last.Step > 0 && last.ElapsedMinutes > 0 ? last.ElapsedMinutes / last.Step : null;
    }

    /// <summary>How long a run may be quiet and still be live: three of its own intervals between step lines, never under
    /// 15 minutes.</summary>
    public static TimeSpan QuietLimit(TrainerLogState log)
    {
        if (log.Steps.Length >= 2 && log.Steps[^1] is var last && log.Steps[^2] is var previous && previous.Segment == last.Segment
            && last.ElapsedMinutes > previous.ElapsedMinutes)
        {
            var three = TimeSpan.FromMinutes(3 * (last.ElapsedMinutes - previous.ElapsedMinutes));
            return three > QuietFloor ? three : QuietFloor;
        }
        return QuietFloor;
    }
}
