using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using TianWen.Lib;
using TianWen.Lib.Geometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Stacking;
using Vortice.Vulkan;

namespace TianWen.Compute;

/// <summary>
/// Adds the frames of a drizzle up on a graphics card, to the processor's sums to the bit (<c>Shaders/drizzle.glsl</c> says how).
/// </summary>
/// <remarks>
/// <para>A frame is copied into memory that both reach and sent on its way, a few of them under way at a time; the card does one after the other, in the order they came. What it adds up stays with
/// it until the pass is over.</para>
/// <para><b>Between the passes the processor has the sums back</b>, for a cell's mean and its slope are quotients, and a card's division is not the processor's in the last digit.</para>
/// </remarks>
internal sealed unsafe class CardDrizzle : IDrizzleAdder
{
    private const int Colours = 3;

    // Numbers for each cell of the canvas, as Shaders/drizzle.glsl has them: a colour's follow each other, then the next colour's, then the next cell's.
    // The places have memory of their own: together with what is kept they would be 4.8 GB in one piece for a canvas of 61 megapixels, and many cards give out no more than 4.
    private const int SumsPerColour = 3, GuidePerColour = 2, KeptPerColour = 5, PlacesPerColour = DrizzlePlaces.PlanesPerChannel;

    /// <summary>How many frames may be under way: one that the card computes, one that waits for it and one that is being copied.</summary>
    private const int Turns = 3;

    /// <summary>The rows of the canvas that go to the card as one piece, so that the desktop's own drawing finds a gap: under a millisecond each on a card, some ten on the graphics part of a processor.</summary>
    private const int RowsAtOnce = 256;

    /// <summary>How much is fetched at a time.</summary>
    private const ulong FetchBytes = 64 << 20;

    private readonly Card _card;
    private readonly int _width;
    private readonly int _height;
    private readonly float _halfDrop;
    private readonly Target[] _targets;
    private readonly Turn[] _turns = new Turn[Turns];
    private readonly VkPipeline _everything, _moments, _clipped;
    private readonly Card.Memory _counts;
    private Card.Memory _frame, _fetch;
    private int _next;

    private sealed class Target
    {
        public required DrizzleClip? Clip;
        public Card.Memory Sums, Guide, Kept, Places;
        public DrizzleMoments? Moments;
        public long LeftOut, Judged;
    }

    private sealed class Turn
    {
        public required Card.Work Work;
        public Card.Memory Frame, Counts;
        public bool HasCounted;
    }

    /// <summary>What <paramref name="clips"/> targets on such a canvas take of the card's memory, with a frame of the canvas's size, and the largest piece of it.</summary>
    public static (ulong Bytes, ulong Largest) Needs(int canvasWidth, int canvasHeight, IReadOnlyList<DrizzleClip?> clips)
    {
        var plane = (ulong)canvasWidth * (ulong)canvasHeight * sizeof(float);
        ulong bytes = 2 * plane;
        foreach (var clip in clips)
        {
            bytes += plane * Colours * (KeptPerColour + PlacesPerColour + (clip is null ? 0ul : SumsPerColour + GuidePerColour));
        }
        return (bytes, plane * Colours * KeptPerColour);
    }

    /// <param name="card">Is this one's from here on, and let go of with it.</param>
    /// <param name="clips">Each target's outlier test; null for one that leaves nothing out.</param>
    public CardDrizzle(Card card, int canvasWidth, int canvasHeight, float halfDrop, IReadOnlyList<DrizzleClip?> clips)
    {
        (_card, _width, _height, _halfDrop) = (card, canvasWidth, canvasHeight, halfDrop);
        _targets = [.. ((IEnumerable<DrizzleClip?>)clips).Select(static clip => new Target { Clip = clip })];
        try
        {
            (_everything, _moments, _clipped) = (card.Program("plain"), card.Program("moments"), card.Program("clipped"));
            for (var i = 0; i < Turns; i++)
            {
                _turns[i] = new Turn { Work = card.NewWork(), Counts = card.ToFetch(CountBytes) };
            }
            _counts = card.OnTheCard(CountBytes);
            var cells = (ulong)canvasWidth * (ulong)canvasHeight * Colours * sizeof(float);
            var clear = _turns[0].Work;
            card.Begin(clear);
            foreach (var target in _targets)
            {
                Cleared(ref target.Kept, KeptPerColour);
                Cleared(ref target.Places, PlacesPerColour);
                if (target.Clip is not null)
                {
                    Cleared(ref target.Sums, SumsPerColour);
                    target.Guide = card.OnTheCard(cells * GuidePerColour);
                }
            }
            card.Send(clear);

            void Cleared(ref Card.Memory memory, ulong numbers)
            {
                memory = card.OnTheCard(cells * numbers);
                card.Clear(clear, memory, 0, memory.Bytes);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private ulong CountBytes => (ulong)_targets.Length * 2 * sizeof(uint);

    /// <inheritdoc/>
    public void Add(in DrizzleFrame frame, IReadOnlyList<DrizzleShare> shares)
    {
        try
        {
            Send(frame, shares);
        }
        catch (VkException ex)
        {
            throw GaveUp(ex);
        }
    }

    private DrizzleAdderException GaveUp(VkException ex) => new($"{_card.Info.Name}: {ex.Message}", ex);

    private void Send(in DrizzleFrame frame, IReadOnlyList<DrizzleShare> shares)
    {
        var raw = frame.Raw;
        var sky = frame.Level.Sky?.Surface;
        var blocks = sky is null ? 0 : (int)(sky.Blocks.X * sky.Blocks.Y);
        // What a frame's memory holds, one after the other: the words of each of its patches, its sky, a mask for each share, its photosites.
        // By their own size and never by a number: with room for 256 bytes, the words that had grown to 268 lost their last three to the sky behind them.
        var wordsOfAPatch = Aligned((ulong)sizeof(FrameWords));
        var turns = frame.Place.Turns;
        var skyFrom = wordsOfAPatch * (ulong)turns.Sum(static patches => patches.Length);
        var badFrom = Aligned(skyFrom + ((ulong)blocks * CfaLevel.Places * sizeof(float)));
        var badWords = (raw.Width + 63) / 64;
        var badBytes = Aligned((ulong)badWords * (ulong)raw.Height * sizeof(ulong));
        var rawFrom = badFrom + (badBytes * (ulong)shares.Count);
        var bytes = rawFrom + ((ulong)raw.Width * (ulong)raw.Height * sizeof(float));

        var turn = _turns[_next];
        _next = (_next + 1) % Turns;
        Finish(turn);
        if (turn.Frame.Bytes < bytes)
        {
            Free(ref turn.Frame);
            turn.Frame = _card.ToSend(bytes);
        }
        if (_frame.Bytes < bytes)
        {
            WaitForAll();
            Free(ref _frame);
            _frame = _card.OnTheCard(bytes);
        }

        var number = 0ul;
        foreach (var patch in turns.SelectMany(static patches => patches))
        {
            turn.Frame.Span<FrameWords>(wordsOfAPatch * number++, 1)[0] = Words(frame, patch, sky, badWords * 2);
        }
        for (var place = 0; place < CfaLevel.Places && sky is not null; place++)
        {
            sky.Of(place).CopyTo(turn.Frame.Span<float>(skyFrom + ((ulong)(place * blocks) * sizeof(float)), blocks));
        }
        for (var i = 0; i < shares.Count; i++)
        {
            if (shares[i].LeftOut is { } leftOut)
            {
                leftOut.AllWords.CopyTo(turn.Frame.Span<ulong>(badFrom + (badBytes * (ulong)i), badWords * raw.Height));
            }
        }
        CopyRows(raw, turn.Frame, rawFrom);

        _card.Begin(turn.Work);
        _card.Copy(turn.Work, turn.Frame, 0, _frame, 0, bytes);
        turn.HasCounted = false;
        foreach (var share in shares)
        {
            if (share.Into == DrizzleSums.Clipped && !turn.HasCounted)
            {
                _card.Clear(turn.Work, _counts, 0, CountBytes);
                turn.HasCounted = true;
            }
        }
        var ofTurn = 0ul;
        foreach (var patches in turns)
        {
            // What the patches of the turn before added has to be there: some of their cells are reached again.
            if (ofTurn > 0)
            {
                _card.Barrier(turn.Work);
            }
            for (var i = 0; i < shares.Count; i++)
            {
                var (at, into, leftOut) = shares[i];
                var target = _targets[at];
                var clip = target.Clip ?? default;
                var words = new ShareWords
                {
                    Raw = _frame.Address + rawFrom, Sky = _frame.Address + skyFrom, Bad = _frame.Address + badFrom + (badBytes * (ulong)i),
                    Sums = target.Sums.Address, Guide = target.Guide.Address, Kept = target.Kept.Address, Places = target.Places.Address,
                    Counts = _counts.Address + ((ulong)at * 2 * sizeof(uint)),
                    LowSigma = clip.LowSigma, HighSigma = clip.HighSigma, MinOthers = clip.MinOtherWeight, SlopeScale = clip.SlopeScale,
                    HasBad = leftOut is null ? 0 : 1,
                };
                var program = into switch
                {
                    DrizzleSums.Everything => _everything,
                    DrizzleSums.Moments when target.Clip is not null => _moments,
                    DrizzleSums.Clipped when target.Moments is not null => _clipped,
                    _ => throw new InvalidOperationException($"Drizzle target {at} has nothing to go into {into} by."),
                };
                for (var p = 0; p < patches.Length; p++)
                {
                    words.Frame = _frame.Address + (wordsOfAPatch * (ofTurn + (ulong)p));
                    var reached = Reached(patches[p], frame.Shifts);
                    words.FirstColumn = reached.X;
                    for (var row = reached.Y; row < reached.Bottom && reached.Width > 0; row += RowsAtOnce)
                    {
                        words.FirstRow = row;
                        _card.Run(turn.Work, program, words, (uint)(reached.Width + 63) / 64, (uint)Math.Min(RowsAtOnce, reached.Bottom - row));
                    }
                }
            }
            ofTurn += (ulong)patches.Length;
        }
        if (turn.HasCounted)
        {
            _card.Copy(turn.Work, _counts, 0, turn.Counts, 0, CountBytes);
        }
        _card.Barrier(turn.Work);
        _card.Send(turn.Work);
    }

    /// <summary>The frame's photosites into <paramref name="to"/>, several rows at a time: one thread writes that memory no faster than the card reads it.</summary>
    private static void CopyRows(Image raw, Card.Memory to, ulong from)
    {
        const int Parts = 4;
        var rows = (raw.Height + Parts - 1) / Parts;
        Parallel.For(0, Parts, part =>
        {
            var (first, count) = (part * rows * raw.Width, (Math.Min(raw.Height, (part + 1) * rows) - (part * rows)) * raw.Width);
            if (count > 0)
            {
                raw.GetChannelSpan(0).Slice(first, count).CopyTo(to.Span<float>(from + ((ulong)first * sizeof(float)), count));
            }
        });
    }

    /// <summary>The part of the canvas outside of which nothing of <paramref name="patch"/> lands.</summary>
    private PixelRect Reached(in LightPatch patch, ChannelShifts shifts)
    {
        var (part, map) = patch;
        var (least, most) = (new Vector2(float.MaxValue), new Vector2(float.MinValue));
        foreach (var corner in (ReadOnlySpan<Vector2>)[new(part.Left, part.Top), new(part.Right, part.Top), new(part.Left, part.Bottom), new(part.Right, part.Bottom)])
        {
            var at = Vector2.Transform(corner, map);
            (least, most) = (Vector2.Min(least, at), Vector2.Max(most, at));
        }
        // A drop is a cell wide at most, and a colour's lies its shift away, which is in the frame's pixels: twice all of that, for what is left out here is missing from the picture.
        var perPixel = MathF.Max(1f, MathF.Max(new Vector2(map.M11, map.M12).Length(), new Vector2(map.M21, map.M22).Length()));
        var around = new Vector2(2f + (2f * shifts.MaxLength * perPixel));
        var (first, end) = (Vector2.Clamp(least - around, Vector2.Zero, new Vector2(_width, _height)), Vector2.Clamp(most + around, Vector2.Zero, new Vector2(_width, _height)));
        var (left, top) = ((int)first.X, (int)first.Y);
        return new PixelRect(left, top, (int)MathF.Ceiling(end.X) - left, (int)MathF.Ceiling(end.Y) - top);
    }

    private FrameWords Words(in DrizzleFrame frame, in LightPatch patch, BlockSurface? sky, int badWordsPerRow)
    {
        var (part, map) = patch;
        var words = new FrameWords
        {
            PerX = new Vector2(map.M11, map.M12), PerY = new Vector2(map.M21, map.M22), Offset = map.Translation,
            Size = new Vector2(frame.Raw.Width, frame.Raw.Height), Canvas = new Vector2(_width, _height),
            First = new Vector2(part.Left, part.Top), Last = new Vector2(part.Right - 1, part.Bottom - 1),
            Blocks = sky?.Blocks ?? Vector2.One, BlocksPerPixel = sky?.BlocksPerPixel ?? Vector2.Zero, HasSky = sky is null ? 0 : 1,
            HalfDrop = _halfDrop, BadWordsPerRow = badWordsPerRow,
        };
        var deltas = ChannelDeltas.For(frame.Shifts, map);
        // A drop reaches a cell whose middle lies within its own half and the cell's on either axis of the canvas; a hundredth of a pixel more, for the way back is not worked out to the last digit.
        var reach = _halfDrop + 0.5f + 0.01f;
        for (var colour = 0; colour < Colours; colour++)
        {
            var (delta, less) = deltas[colour];
            (words.Delta[colour], words.Less[colour]) = (delta, less);
            if (!Matrix3x2.Invert(map * Matrix3x2.CreateScale(1f - less) * Matrix3x2.CreateTranslation(delta), out var back))
            {
                throw new ArgumentException($"no way back from the canvas: {map}", nameof(frame));
            }
            (words.BackX[colour], words.BackY[colour], words.Back0[colour]) = (new Vector2(back.M11, back.M12), new Vector2(back.M21, back.M22), back.Translation);
            words.Reach = Vector2.Max(words.Reach, new Vector2((MathF.Abs(back.M11) + MathF.Abs(back.M21)) * reach, (MathF.Abs(back.M12) + MathF.Abs(back.M22)) * reach));
        }
        for (var place = 0; place < CfaLevel.Places; place++)
        {
            (words.Subtract[place], words.Multiply[place], words.Counts[place]) = (frame.Level.Whole.Subtract[place], frame.Level.Whole.Multiply[place], frame.Level.Whole.Counts[place]);
            words.Colours[place] = frame.Pattern[place >> 1, place & 1];
        }
        return words;
    }

    /// <inheritdoc/>
    public void EndMoments()
    {
        try
        {
            WaitForAll();
            foreach (var target in _targets)
            {
                if (target.Clip is null)
                {
                    continue;
                }
                var moments = target.Moments = new DrizzleMoments(Colours, _height, _width);
                Fetch(target.Sums, SumsPerColour, [moments.Sum, moments.Weight, moments.Squares]);
                moments.ComputeSlope();
                SendGuide(target, moments);
            }
        }
        catch (VkException ex)
        {
            throw GaveUp(ex);
        }
    }

    /// <inheritdoc/>
    public DrizzlePlanes End(int target)
    {
        try
        {
            WaitForAll();
            var done = _targets[target];
            var (flux, weight) = (Planes(), Planes());
            var scatter = done.Clip is null ? null : new DrizzleScatter(Colours, _height, _width);
            Fetch(done.Kept, KeptPerColour, scatter is null ? [flux, weight, null, null, null] : [flux, weight, scatter.AreaSquares, scatter.CentredSums, scatter.CentredSquares]);
            var places = new DrizzlePlaces(Colours, _height, _width);
            Fetch(done.Places, PlacesPerColour, [places.Across, places.Down]);
            return new DrizzlePlanes(flux, weight, done.Moments, scatter, places, done.LeftOut, done.Judged);
        }
        catch (VkException ex)
        {
            throw GaveUp(ex);
        }

        float[][,] Planes() => [new float[_height, _width], new float[_height, _width], new float[_height, _width]];
    }

    /// <summary>Brings <paramref name="from"/> over, its <paramref name="numbers"/> for each cell and colour each into a plane of its own; null for one that nobody wants.</summary>
    private void Fetch(Card.Memory from, int numbers, float[][,]?[] planes)
    {
        var stride = _width * Colours * numbers;
        var rowsAtOnce = (int)Math.Max(1, FetchBytes / ((ulong)stride * sizeof(float)));
        var bytes = (ulong)rowsAtOnce * (ulong)stride * sizeof(float);
        if (_fetch.Bytes < bytes)
        {
            Free(ref _fetch);
            _fetch = _card.ToFetch(bytes);
        }
        var work = _turns[0].Work;
        for (var top = 0; top < _height; top += rowsAtOnce)
        {
            var (first, rows) = (top, Math.Min(rowsAtOnce, _height - top));
            _card.Begin(work);
            _card.Copy(work, from, (ulong)first * (ulong)stride * sizeof(float), _fetch, 0, (ulong)rows * (ulong)stride * sizeof(float));
            _card.Send(work);
            _card.Wait(work);
            var fetched = _fetch;
            Parallel.For(0, rows, row =>
            {
                var line = fetched.Span<float>((ulong)row * (ulong)stride * sizeof(float), stride);
                for (var i = 0; i < Colours * numbers; i++)
                {
                    if (planes[i % numbers] is not { } plane)
                    {
                        continue;
                    }
                    var to = MemoryMarshal.CreateSpan(ref plane[i / numbers][first + row, 0], _width);
                    for (var (x, at) = (0, i); x < to.Length; x++, at += Colours * numbers)
                    {
                        to[x] = line[at];
                    }
                }
            });
        }
    }

    /// <summary>What the second pass judges by, for each cell and colour: its slope, and its mean, which is the first pass's sum over its weight.</summary>
    private void SendGuide(Target target, DrizzleMoments moments)
    {
        const int Numbers = Colours * GuidePerColour;
        var stride = _width * Numbers;
        var turn = _turns[0];
        var rowsAtOnce = (int)Math.Max(1, turn.Frame.Bytes / ((ulong)stride * sizeof(float)));
        for (var top = 0; top < _height; top += rowsAtOnce)
        {
            var (first, rows, memory) = (top, Math.Min(rowsAtOnce, _height - top), turn.Frame);
            Parallel.For(0, rows, row =>
            {
                var line = memory.Span<float>((ulong)row * (ulong)stride * sizeof(float), stride);
                for (var colour = 0; colour < Colours; colour++)
                {
                    var slope = Row(moments.Slope);
                    var sum = Row(moments.Sum);
                    var weight = Row(moments.Weight);
                    for (var x = 0; x < slope.Length; x++)
                    {
                        var at = (x * Numbers) + (colour * GuidePerColour);
                        line[at] = slope[x];
                        line[at + 1] = sum[x] / weight[x];
                    }

                    ReadOnlySpan<float> Row(float[][,] planes) => MemoryMarshal.CreateReadOnlySpan(ref planes[colour][first + row, 0], _width);
                }
            });
            _card.Begin(turn.Work);
            _card.Copy(turn.Work, turn.Frame, 0, target.Guide, (ulong)first * (ulong)stride * sizeof(float), (ulong)rows * (ulong)stride * sizeof(float));
            _card.Send(turn.Work);
            _card.Wait(turn.Work);
        }
    }

    /// <summary>Waits for the turn's frame, and counts what it left out.</summary>
    private void Finish(Turn turn)
    {
        _card.Wait(turn.Work);
        if (!turn.HasCounted)
        {
            return;
        }
        turn.HasCounted = false;
        var counts = turn.Counts.Span<uint>(0, _targets.Length * 2);
        for (var i = 0; i < _targets.Length; i++)
        {
            _targets[i].LeftOut += counts[2 * i];
            _targets[i].Judged += counts[(2 * i) + 1];
        }
    }

    private void WaitForAll()
    {
        foreach (var turn in _turns)
        {
            Finish(turn);
        }
    }

    /// <summary>Lets go of <paramref name="work"/>, of a card that may have been lost: what it was doing is of no interest then.</summary>
    private void Let(Card.Work work)
    {
        try
        {
            _card.Free(work);
        }
        catch (VkException)
        {
            // Said already, by whoever sent it.
        }
    }

    private static ulong Aligned(ulong bytes) => (bytes + 255) & ~255ul;

    private void Free(ref Card.Memory memory)
    {
        if (memory.Bytes > 0)
        {
            _card.Free(memory);
            memory = default;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // A wait that timed out leaves the card at work: nothing it uses may be destroyed before it is done.
        _card.WaitIdle();
        foreach (var turn in _turns)
        {
            if (turn is not null)
            {
                Let(turn.Work);
                Free(ref turn.Frame);
                Free(ref turn.Counts);
            }
        }
        foreach (var target in _targets)
        {
            Free(ref target.Sums);
            Free(ref target.Guide);
            Free(ref target.Kept);
            Free(ref target.Places);
        }
        var counts = _counts;
        Free(ref counts);
        Free(ref _frame);
        Free(ref _fetch);
        foreach (var program in (ReadOnlySpan<VkPipeline>)[_everything, _moments, _clipped])
        {
            if (program.IsNotNull)
            {
                _card.Free(program);
            }
        }
        _card.Dispose();
    }

    [InlineArray(Colours)]
    private struct Three<T>
    {
        private T _first;
    }

    [InlineArray(CfaLevel.Places)]
    private struct Four<T>
    {
        private T _first;
    }

    /// <summary><c>Frame</c> of <c>Shaders/drizzle.glsl</c>, number for number.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameWords
    {
        public Vector2 PerX, PerY, Offset, Size, Canvas, First, Last, Blocks, BlocksPerPixel;
        public Three<Vector2> Delta, BackX, BackY, Back0;
        public Vector2 Reach;
        public Three<float> Less;
        public float HalfDrop;
        public Four<float> Subtract, Multiply, Counts;
        public Four<int> Colours;
        public int HasSky, BadWordsPerRow;
        public uint Nothing;
    }

    /// <summary><c>Share</c> of <c>Shaders/drizzle.glsl</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShareWords
    {
        public ulong Frame, Raw, Sky, Bad, Sums, Guide, Kept, Places, Counts;
        public float LowSigma, HighSigma, MinOthers, SlopeScale;
        public int FirstColumn, FirstRow, HasBad;
    }
}
