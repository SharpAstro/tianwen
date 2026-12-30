using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Geometry;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging;

/// <summary>
/// The adaptive homogeneity-directed demosaic (Hirakawa and Parks, 2005), a small tile of the frame at a time. A photosite of red or blue gets its green once from the two beside it and once from the
/// two above and below, and with it the third colour. Each of the 24 pixels round it says under which of the two it is more like them, and the one with more votes is taken, or the mean of both where
/// they are as many. A median over nine of the difference to green then takes stray colours off.
/// </summary>
/// <remarks>
/// <para>
/// Three things make it quick, and none of them changes a bit of what the same steps give one value at a time (<c>AhdByTheBook</c> in the tests):
/// </para>
/// <list type="bullet">
/// <item><b>Only a photosite without green is voted on.</b> One of green has its red and blue from the same neighbours whichever way was asked, so both answers are one. Two of them never tell the two
/// ways apart either. That leaves 18 comparisons for two pixels where there were 48.</item>
/// <item><b>Two photosites ask each other the same thing</b>, so what they are to each other is worked out once and counted for both.</item>
/// <item><b>A row is kept as two halves</b>, the photosites with green and those without, so that all that stand side by side in a register are treated alike and none is worked out to be thrown away.</item>
/// </list>
/// <para>
/// A tile holds what it needs of the rows round the one it is at, some hundred kilobytes that stay near the processor. Whole planes for every step were seven more of the frame's size, which went to
/// memory and back for each.
/// </para>
/// </remarks>
/// <param name="mosaic">The frame, one value for each photosite.</param>
/// <param name="pattern">The colour of each photosite of two rows and two columns: 0 red, 1 green, 2 blue.</param>
/// <param name="redGain">What a red photosite is divided by before all else, and its colour multiplied with at the end, so that all three stand equally high.</param>
/// <param name="blueGain">The same for blue.</param>
/// <param name="scale">What every value is multiplied with at the end.</param>
/// <param name="colours">Takes red, green and blue.</param>
internal sealed class AhdTiles(float[,] mosaic, int[,] pattern, float redGain, float blueGain, float scale, float[][,] colours)
{
    private const int Red = 0, Green = 1, Blue = 2;

    /// <summary>How far from the frame's edge the first photosite stands that is voted on: two for the greens and two for the pixels asked. Nearer to it the colours are means of what lies round.</summary>
    private const int Rim = 4;

    // A tile of so many rows spends a twentieth of its work on those of its neighbours.
    private const int TileRows = 96, TileColumns = 512;

    private readonly int _width = mosaic.GetLength(1);
    private readonly int _height = mosaic.GetLength(0);

    /// <summary>What a photosite of each colour is multiplied with before all else.</summary>
    private readonly float[] _level = [1f / redGain, 1f, 1f / blueGain];

    /// <summary>What each colour is multiplied with at the end.</summary>
    private readonly float[] _back = [scale * redGain, scale, scale * blueGain];

    /// <summary>For an even row and an odd one, the first column of its two that has no green.</summary>
    private readonly int[] _first = [pattern[0, 0] == Green ? 1 : 0, pattern[1, 0] == Green ? 1 : 0];

    /// <summary>Fills all of <paramref name="rect"/> that lies in the frame, and nothing else.</summary>
    public void Fill(PixelRect rect, CancellationToken cancellationToken)
    {
        var (left, right) = (Math.Max(0, rect.X), Math.Min(_width, rect.Right));
        var (top, bottom) = (Math.Max(0, rect.Y), Math.Min(_height, rect.Bottom));
        if (left >= right || top >= bottom)
        {
            return;
        }

        var (down, across) = ((bottom - top + TileRows - 1) / TileRows, (right - left + TileColumns - 1) / TileColumns);
        Parallel.For(0, down * across, new ParallelOptions { CancellationToken = cancellationToken }, tile =>
        {
            var (x, y) = (left + (tile % across * TileColumns), top + (tile / across * TileRows));
            Fill(x, Math.Min(right, x + TileColumns), y, Math.Min(bottom, y + TileRows));
        });
    }

    private void Fill(int left, int right, int top, int bottom)
    {
        using var rows = new HeldRows(left, right);
        var (firstVoted, endVoted) = (Math.Max(Rim, top - 1), Math.Min(_height - Rim, bottom + 1));
        var (loaded, guessed, voted) = (firstVoted - 4, firstVoted - 2, firstVoted - 2);
        for (var y = Math.Max(0, top - 1); y < Math.Min(_height, bottom + 1); y++)
        {
            if (y >= firstVoted && y < endVoted)
            {
                for (; voted <= y; voted++)
                {
                    for (; guessed <= voted + 2; guessed++)
                    {
                        for (; loaded <= guessed + 2; loaded++)
                        {
                            Load(rows, loaded);
                        }
                        Guess(rows, guessed);
                    }
                    VoteAmongThemselves(rows, voted);
                }
                VoteWithGreen(rows, y);
                Choose(rows, y);
            }
            var (from, to) = (Math.Max(0, left - 1), Math.Min(_width, right + 1));
            if (y < Rim || y >= _height - Rim)
            {
                FillRim(rows, y, from, to);
            }
            else
            {
                FillRim(rows, y, from, Math.Min(to, Rim));
                FillRim(rows, y, Math.Max(from, _width - Rim), to);
            }
            Differences(rows, y);
            if (y > top)
            {
                Finish(rows, y - 1, left, right);
            }
        }
        if (bottom == _height)
        {
            Finish(rows, _height - 1, left, right);
        }
    }

    // Of a row, its photosites at even columns and at odd ones, each colour as high as green.
    private void Load(HeldRows rows, int y)
    {
        var n = rows.Half;
        Span<float> line = stackalloc float[2 * n];
        var (from, to) = (Math.Max(0, rows.X), Math.Min(_width, rows.X + (2 * n)));
        line.Clear();
        MemoryMarshal.CreateReadOnlySpan(ref mosaic[y, from], to - from).CopyTo(line[(from - rows.X)..]);

        ref var source = ref MemoryMarshal.GetReference(line);
        ref var even = ref rows.Of(Kept.Even, y);
        ref var odd = ref rows.Of(Kept.Odd, y);
        var (levelEven, levelOdd) = (new Vector<float>(_level[pattern[y & 1, 0]]), new Vector<float>(_level[pattern[y & 1, 1]]));
        for (var k = 0; k < n; k += Vector<float>.Count)
        {
            var (one, other) = InTwo(At(ref source, 2 * k), At(ref source, (2 * k) + Vector<float>.Count));
            (one * levelEven).StoreUnsafe(ref even, (nuint)k);
            (other * levelOdd).StoreUnsafe(ref odd, (nuint)k);
        }
    }

    // Both guesses at a row's colours, and what the votes go by: how bright each is, and by how much its red and its blue lie over its green.
    private void Guess(HeldRows rows, int y)
    {
        var first = _first[y & 1];
        var isRed = pattern[y & 1, first] == Red;
        ref var c = ref rows.Colour(y, first);
        ref var g = ref rows.Greens(y, first);
        // The rows above and below have theirs the other way round.
        ref var cAbove = ref rows.Colour(y - 1, 1 - first);
        ref var gAbove = ref rows.Greens(y - 1, 1 - first);
        ref var cBelow = ref rows.Colour(y + 1, 1 - first);
        ref var gBelow = ref rows.Greens(y + 1, 1 - first);
        ref var cAbove2 = ref rows.Colour(y - 2, first);
        ref var cBelow2 = ref rows.Colour(y + 2, first);

        ref var greenH = ref rows.Of(Kept.GreenH, y);
        ref var greenV = ref rows.Of(Kept.GreenV, y);
        ref var thirdH = ref rows.Of(Kept.ThirdH, y);
        ref var thirdV = ref rows.Of(Kept.ThirdV, y);
        ref var lightH = ref rows.Of(Kept.LightH, y);
        ref var lightV = ref rows.Of(Kept.LightV, y);
        ref var redH = ref rows.Of(isRed ? Kept.RedH : Kept.BlueH, y);
        ref var redV = ref rows.Of(isRed ? Kept.RedV : Kept.BlueV, y);
        ref var blueH = ref rows.Of(isRed ? Kept.BlueH : Kept.RedH, y);
        ref var blueV = ref rows.Of(isRed ? Kept.BlueV : Kept.RedV, y);

        ref var beside = ref rows.Of(Kept.Beside, y);
        ref var above = ref rows.Of(Kept.Above, y);
        ref var light = ref rows.Of(Kept.Light, y);
        ref var red = ref rows.Of(isRed ? Kept.Red : Kept.Blue, y);
        ref var blue = ref rows.Of(isRed ? Kept.Blue : Kept.Red, y);

        var (half, quarter, two) = (new Vector<float>(0.5f), new Vector<float>(0.25f), new Vector<float>(2f));
        for (var k = 0; k < rows.Half; k += Vector<float>.Count)
        {
            // Those without green: it is halfway between two of its neighbours, and as much over that as the colour here is over its own two next ones, by a quarter.
            var here = At(ref c, k);
            var (gW, gE) = (At(ref g, k - 1 + first), At(ref g, k + first));
            var (gN, gS) = (At(ref gAbove, k), At(ref gBelow, k));
            var gH = ((gW + gE) * half) + (((two * here) - At(ref c, k - 1) - At(ref c, k + 1)) * quarter);
            var gV = ((gN + gS) * half) + (((two * here) - At(ref cAbove2, k) - At(ref cBelow2, k)) * quarter);

            // The third colour stands at the four corners. Each is as much over green as it is over the two greens nearest to it.
            var over = (At(ref cAbove, k - 1 + first) - ((gN + gW) * half))
                + (At(ref cAbove, k + first) - ((gN + gE) * half))
                + (At(ref cBelow, k - 1 + first) - ((gS + gW) * half))
                + (At(ref cBelow, k + first) - ((gS + gE) * half));
            over *= quarter;
            var (tH, tV) = (gH + over, gV + over);

            gH.StoreUnsafe(ref greenH, (nuint)k);
            gV.StoreUnsafe(ref greenV, (nuint)k);
            tH.StoreUnsafe(ref thirdH, (nuint)k);
            tV.StoreUnsafe(ref thirdV, (nuint)k);
            LightOf(isRed ? here : tH, gH, isRed ? tH : here).StoreUnsafe(ref lightH, (nuint)k);
            LightOf(isRed ? here : tV, gV, isRed ? tV : here).StoreUnsafe(ref lightV, (nuint)k);
            (here - gH).StoreUnsafe(ref redH, (nuint)k);
            (here - gV).StoreUnsafe(ref redV, (nuint)k);
            (tH - gH).StoreUnsafe(ref blueH, (nuint)k);
            (tV - gV).StoreUnsafe(ref blueV, (nuint)k);

            // Those of green: one colour stands beside, the other above and below.
            var green = At(ref g, k);
            var own = (At(ref c, k - first) + At(ref c, k + 1 - first)) * half;
            var other = (At(ref cAbove, k) + At(ref cBelow, k)) * half;
            own.StoreUnsafe(ref beside, (nuint)k);
            other.StoreUnsafe(ref above, (nuint)k);
            LightOf(isRed ? own : other, green, isRed ? other : own).StoreUnsafe(ref light, (nuint)k);
            (own - green).StoreUnsafe(ref red, (nuint)k);
            (other - green).StoreUnsafe(ref blue, (nuint)k);
        }
        rows.Votes(y).Clear();
    }

    // The votes that photosites without green have for each other: a row's with those further on in it and in the two rows below, each counted for both.
    private void VoteAmongThemselves(HeldRows rows, int y)
    {
        var first = _first[y & 1];
        Vote(rows, y, y, 1);
        Vote(rows, y, y + 1, first - 1);
        Vote(rows, y, y + 1, first);
        Vote(rows, y, y + 2, -1);
        Vote(rows, y, y + 2, 0);
        Vote(rows, y, y + 2, 1);
    }

    private static void Vote(HeldRows rows, int y, int otherY, int offset)
    {
        var here = new Guesses(rows, y);
        var there = new Guesses(rows, otherY);
        ref var votes = ref MemoryMarshal.GetReference(rows.Votes(y));
        ref var others = ref Unsafe.Add(ref MemoryMarshal.GetReference(rows.Votes(otherY)), offset);
        if (y == otherY)
        {
            // Two in one row: each row of votes is written once, and the one that lies a place further on takes them from the row before.
            for (var k = 0; k < rows.Half; k += Vector<float>.Count)
            {
                (Vector.LoadUnsafe(ref votes, (nuint)k) + here.Against(k, there, k + offset) + here.Against(k, there, k - offset)).StoreUnsafe(ref votes, (nuint)k);
            }
            return;
        }
        for (var k = 0; k < rows.Half; k += Vector<float>.Count)
        {
            var vote = here.Against(k, there, k + offset);
            (Vector.LoadUnsafe(ref votes, (nuint)k) + vote).StoreUnsafe(ref votes, (nuint)k);
            (Vector.LoadUnsafe(ref others, (nuint)k) + vote).StoreUnsafe(ref others, (nuint)k);
        }
    }

    // The votes of the twelve of green round each photosite without it.
    private void VoteWithGreen(HeldRows rows, int y)
    {
        var first = _first[y & 1];
        var here = new Guesses(rows, y);
        ref var votes = ref MemoryMarshal.GetReference(rows.Votes(y));
        var above2 = new Colours(rows, y - 2);
        var above = new Colours(rows, y - 1);
        var same = new Colours(rows, y);
        var below = new Colours(rows, y + 1);
        var below2 = new Colours(rows, y + 2);
        for (var k = 0; k < rows.Half; k += Vector<float>.Count)
        {
            var asked = here.At(k);
            var sum = Vector.LoadUnsafe(ref votes, (nuint)k);
            sum += asked.Against(above2, k - 1 + first) + asked.Against(above2, k + first);
            sum += asked.Against(above, k - 1) + asked.Against(above, k) + asked.Against(above, k + 1);
            sum += asked.Against(same, k - 1 + first) + asked.Against(same, k + first);
            sum += asked.Against(below, k - 1) + asked.Against(below, k) + asked.Against(below, k + 1);
            sum += asked.Against(below2, k - 1 + first) + asked.Against(below2, k + first);
            sum.StoreUnsafe(ref votes, (nuint)k);
        }
    }

    // A row's colours: the guess with more votes, or halfway between both.
    private void Choose(HeldRows rows, int y)
    {
        var first = _first[y & 1];
        var isRed = pattern[y & 1, first] == Red;
        ref var votes = ref MemoryMarshal.GetReference(rows.Votes(y));
        ref var c = ref rows.Colour(y, first);
        ref var g = ref rows.Greens(y, first);
        ref var greenH = ref rows.Of(Kept.GreenH, y);
        ref var greenV = ref rows.Of(Kept.GreenV, y);
        ref var thirdH = ref rows.Of(Kept.ThirdH, y);
        ref var thirdV = ref rows.Of(Kept.ThirdV, y);
        ref var beside = ref rows.Of(Kept.Beside, y);
        ref var above = ref rows.Of(Kept.Above, y);

        ref var cOwn = ref rows.ChosenHalf(isRed ? Red : Blue, first, y);
        ref var cGreen = ref rows.ChosenHalf(Green, first, y);
        ref var cThird = ref rows.ChosenHalf(isRed ? Blue : Red, first, y);
        ref var gOwn = ref rows.ChosenHalf(isRed ? Red : Blue, 1 - first, y);
        ref var gGreen = ref rows.ChosenHalf(Green, 1 - first, y);
        ref var gThird = ref rows.ChosenHalf(isRed ? Blue : Red, 1 - first, y);
        var half = new Vector<float>(0.5f);
        for (var k = 0; k < rows.Half; k += Vector<float>.Count)
        {
            var vote = Vector.LoadUnsafe(ref votes, (nuint)k);
            var (isH, isV) = (Vector.GreaterThan(vote, Vector<int>.Zero), Vector.LessThan(vote, Vector<int>.Zero));
            var (gH, gV) = (At(ref greenH, k), At(ref greenV, k));
            var (tH, tV) = (At(ref thirdH, k), At(ref thirdV, k));
            At(ref c, k).StoreUnsafe(ref cOwn, (nuint)k);
            Vector.ConditionalSelect(isH, gH, Vector.ConditionalSelect(isV, gV, (gH + gV) * half)).StoreUnsafe(ref cGreen, (nuint)k);
            Vector.ConditionalSelect(isH, tH, Vector.ConditionalSelect(isV, tV, (tH + tV) * half)).StoreUnsafe(ref cThird, (nuint)k);
            At(ref beside, k).StoreUnsafe(ref gOwn, (nuint)k);
            At(ref g, k).StoreUnsafe(ref gGreen, (nuint)k);
            At(ref above, k).StoreUnsafe(ref gThird, (nuint)k);
        }
    }

    // Pixels too near to the frame's edge to be voted on: each colour is the mean of its photosites no more than two away.
    private void FillRim(HeldRows rows, int y, int from, int to)
    {
        for (var x = from; x < to; x++)
        {
            for (var colour = 0; colour < 3; colour++)
            {
                rows.Chosen(colour, x, y) = pattern[y & 1, x & 1] == colour ? mosaic[y, x] * _level[colour] : MeanRound(x, y, colour);
            }
        }
    }

    private float MeanRound(int x, int y, int colour)
    {
        var (sum, count) = (0f, 0);
        for (var ny = Math.Max(0, y - 2); ny <= Math.Min(_height - 1, y + 2); ny++)
        {
            for (var nx = Math.Max(0, x - 2); nx <= Math.Min(_width - 1, x + 2); nx++)
            {
                if (pattern[ny & 1, nx & 1] == colour)
                {
                    sum += mosaic[ny, nx] * _level[colour];
                    count++;
                }
            }
        }
        return count > 0 ? sum / count : 0f;
    }

    // By how much red and blue lie over green, in a row of what was chosen, and whether one of them is no number.
    private static void Differences(HeldRows rows, int y)
    {
        var strange = Vector<int>.Zero;
        for (var part = 0; part < 2; part++)
        {
            ref var green = ref rows.ChosenHalf(Green, part, y);
            ref var red = ref rows.ChosenHalf(Red, part, y);
            ref var blue = ref rows.ChosenHalf(Blue, part, y);
            ref var overRed = ref rows.Over(Red, part, y);
            ref var overBlue = ref rows.Over(Blue, part, y);
            for (var k = 0; k < rows.Half; k += Vector<float>.Count)
            {
                var g = At(ref green, k);
                var (r, b) = (At(ref red, k) - g, At(ref blue, k) - g);
                r.StoreUnsafe(ref overRed, (nuint)k);
                b.StoreUnsafe(ref overBlue, (nuint)k);
                strange |= ~(Vector.Equals(r, r) & Vector.Equals(b, b));
            }
        }
        rows.SetStrange(y, strange != Vector<int>.Zero);
    }

    // A row as it is handed on: green as it is, red and blue as far over it as the middle one of the nine pixels round each.
    private void Finish(HeldRows rows, int y, int left, int right)
    {
        var n = rows.Half;
        var isEdge = y == 0 || y == _height - 1;
        Span<float> line = stackalloc float[2 * n];
        ref var inTurn = ref MemoryMarshal.GetReference(line);
        for (var colour = 0; colour < 3; colour++)
        {
            var back = new Vector<float>(_back[colour]);
            ref var even = ref rows.ChosenHalf(colour, 0, y);
            ref var odd = ref rows.ChosenHalf(colour, 1, y);
            if (colour == Green || isEdge)
            {
                for (var k = 0; k < n; k += Vector<float>.Count)
                {
                    Store(ref inTurn, k, At(ref even, k) * back, At(ref odd, k) * back);
                }
            }
            else
            {
                Middle(rows, colour, y, ref inTurn, back);
                // The frame's first column and its last have no neighbours further out.
                if (left == 0)
                {
                    line[-rows.X] = rows.Chosen(colour, 0, y) * _back[colour];
                }
                if (right == _width)
                {
                    line[right - 1 - rows.X] = rows.Chosen(colour, right - 1, y) * _back[colour];
                }
            }
            line[(left - rows.X)..(right - rows.X)].CopyTo(MemoryMarshal.CreateSpan(ref colours[colour][y, left], right - left));
        }
    }

    private void Middle(HeldRows rows, int colour, int y, ref float inTurn, Vector<float> back)
    {
        // Three above each other put in order serve the pixel they belong to and the ones to its left and right.
        for (var part = 0; part < 2; part++)
        {
            ref var above = ref rows.Over(colour, part, y - 1);
            ref var here = ref rows.Over(colour, part, y);
            ref var below = ref rows.Over(colour, part, y + 1);
            ref var low = ref rows.Sorted(0, part);
            ref var middle = ref rows.Sorted(1, part);
            ref var high = ref rows.Sorted(2, part);
            for (var k = 0; k < rows.Half; k += Vector<float>.Count)
            {
                var (a, b, c) = (At(ref above, k), At(ref here, k), At(ref below, k));
                (a, b) = (Vector.MinNative(a, b), Vector.MaxNative(a, b));
                (b, c) = (Vector.MinNative(b, c), Vector.MaxNative(b, c));
                (a, b) = (Vector.MinNative(a, b), Vector.MaxNative(a, b));
                a.StoreUnsafe(ref low, (nuint)k);
                b.StoreUnsafe(ref middle, (nuint)k);
                c.StoreUnsafe(ref high, (nuint)k);
            }
        }

        ref var greenEven = ref rows.ChosenHalf(Green, 0, y);
        ref var greenOdd = ref rows.ChosenHalf(Green, 1, y);
        ref var lowEven = ref rows.Sorted(0, 0);
        ref var lowOdd = ref rows.Sorted(0, 1);
        ref var middleEven = ref rows.Sorted(1, 0);
        ref var middleOdd = ref rows.Sorted(1, 1);
        ref var highEven = ref rows.Sorted(2, 0);
        ref var highOdd = ref rows.Sorted(2, 1);
        for (var k = 0; k < rows.Half; k += Vector<float>.Count)
        {
            var even = MiddleOf(
                Vector.MaxNative(Vector.MaxNative(At(ref lowOdd, k - 1), At(ref lowEven, k)), At(ref lowOdd, k)),
                MiddleOf(At(ref middleOdd, k - 1), At(ref middleEven, k), At(ref middleOdd, k)),
                Vector.MinNative(Vector.MinNative(At(ref highOdd, k - 1), At(ref highEven, k)), At(ref highOdd, k)));
            var odd = MiddleOf(
                Vector.MaxNative(Vector.MaxNative(At(ref lowEven, k), At(ref lowOdd, k)), At(ref lowEven, k + 1)),
                MiddleOf(At(ref middleEven, k), At(ref middleOdd, k), At(ref middleEven, k + 1)),
                Vector.MinNative(Vector.MinNative(At(ref highEven, k), At(ref highOdd, k)), At(ref highEven, k + 1)));
            Store(ref inTurn, k, (At(ref greenEven, k) + even) * back, (At(ref greenOdd, k) + odd) * back);
        }

        if (rows.IsStrange(y - 1) || rows.IsStrange(y) || rows.IsStrange(y + 1))
        {
            MiddleOfThoseThereAre(rows, colour, y, ref inTurn);
        }
    }

    // Where one of the nine has no data, the middle one of the others is taken, and a pixel without green of its own has none.
    private void MiddleOfThoseThereAre(HeldRows rows, int colour, int y, ref float inTurn)
    {
        Span<float> some = stackalloc float[9];
        for (var place = 1; place < (2 * rows.Half) - 1; place++)
        {
            var count = 0;
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    var over = Unsafe.Add(ref rows.Over(colour, (place + dx) & 1, y + dy), (place + dx) >> 1);
                    some[count] = over;
                    count += float.IsNaN(over) ? 0 : 1;
                }
            }
            if (count < some.Length)
            {
                var green = rows.Chosen(Green, rows.X + place, y);
                Unsafe.Add(ref inTurn, place) = count == 0 ? float.NaN : (green + StatisticsHelper.MedianFast(some[..count])) * _back[colour];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> MiddleOf(Vector<float> a, Vector<float> b, Vector<float> c)
        => Vector.MaxNative(Vector.MinNative(a, b), Vector.MinNative(Vector.MaxNative(a, b), c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> At(ref float row, int k) => Vector.LoadUnsafe(ref Unsafe.Add(ref row, k));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ref float inTurn, int k, Vector<float> even, Vector<float> odd)
    {
        var (first, second) = EverySecond.InTurn(even, odd);
        first.StoreUnsafe(ref inTurn, (nuint)(2 * k));
        second.StoreUnsafe(ref inTurn, (nuint)((2 * k) + Vector<float>.Count));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector<float> Even, Vector<float> Odd) InTwo(Vector<float> first, Vector<float> second)
    {
        if (Vector<float>.Count == Vector256<float>.Count)
        {
            var (a, b) = (first.AsVector256(), second.AsVector256());
            return (Vector256.Create(EverySecond.Even(a.GetLower(), a.GetUpper()), EverySecond.Even(b.GetLower(), b.GetUpper())).AsVector(),
                Vector256.Create(EverySecond.Odd(a.GetLower(), a.GetUpper()), EverySecond.Odd(b.GetLower(), b.GetUpper())).AsVector());
        }
        return (EverySecond.Even(first.AsVector128(), second.AsVector128()).AsVector(), EverySecond.Odd(first.AsVector128(), second.AsVector128()).AsVector());
    }

    // Not a fused multiply and add: a program made for any x64 processor has none, and calls a function for each value.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> LightOf(Vector<float> red, Vector<float> green, Vector<float> blue)
    {
        var (wR, wG, wB) = LumaWeighting.Rec709.Weights;
        return (new Vector<float>(wR) * red) + ((new Vector<float>(wG) * green) + (new Vector<float>(wB) * blue));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Apart(Vector<float> a, Vector<float> b)
        => AdvSimd.IsSupported ? AdvSimd.AbsoluteDifference(a.AsVector128(), b.AsVector128()).AsVector() : Vector.Abs(a - b);

    /// <summary>Both guesses at some photosites, as the votes go by them.</summary>
    private readonly ref struct Asked(Vector<float> lightH, Vector<float> redH, Vector<float> blueH, Vector<float> lightV, Vector<float> redV, Vector<float> blueV)
    {
        private readonly Vector<float> _lightH = lightH, _redH = redH, _blueH = blueH, _lightV = lightV, _redV = redV, _blueV = blueV;

        /// <summary>One up for each that is more like its neighbour of green under the guess from the side, one down under the one from above and below.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<int> Against(in Colours there, int k)
        {
            var (light, red, blue) = (AhdTiles.At(ref there.Light, k), AhdTiles.At(ref there.Red, k), AhdTiles.At(ref there.Blue, k));
            return Compared(Apart(_lightH, light) + Apart(_redH, red) + Apart(_blueH, blue), Apart(_lightV, light) + Apart(_redV, red) + Apart(_blueV, blue));
        }
    }

    // A comparison that holds is minus one. Neither holds where one of the two is no number.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Compared(Vector<float> h, Vector<float> v) => Vector.LessThan(v, h) - Vector.LessThan(h, v);

    /// <summary>What the votes go by in a row's photosites of green.</summary>
    private readonly ref struct Colours(HeldRows rows, int y)
    {
        public readonly ref float Light = ref rows.Of(Kept.Light, y);
        public readonly ref float Red = ref rows.Of(Kept.Red, y);
        public readonly ref float Blue = ref rows.Of(Kept.Blue, y);
    }

    /// <summary>What the votes go by in a row's photosites without green, under both guesses.</summary>
    private readonly ref struct Guesses(HeldRows rows, int y)
    {
        private readonly ref float _lightH = ref rows.Of(Kept.LightH, y);
        private readonly ref float _redH = ref rows.Of(Kept.RedH, y);
        private readonly ref float _blueH = ref rows.Of(Kept.BlueH, y);
        private readonly ref float _lightV = ref rows.Of(Kept.LightV, y);
        private readonly ref float _redV = ref rows.Of(Kept.RedV, y);
        private readonly ref float _blueV = ref rows.Of(Kept.BlueV, y);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Asked At(int k)
            => new(AhdTiles.At(ref _lightH, k), AhdTiles.At(ref _redH, k), AhdTiles.At(ref _blueH, k), AhdTiles.At(ref _lightV, k), AhdTiles.At(ref _redV, k), AhdTiles.At(ref _blueV, k));

        /// <summary>One up for each that is more like the other photosite under the guess from the side, one down under the one from above and below: the same for both of them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector<int> Against(int k, in Guesses there, int l) => Compared(
            Apart(AhdTiles.At(ref _lightH, k), AhdTiles.At(ref there._lightH, l)) + Apart(AhdTiles.At(ref _redH, k), AhdTiles.At(ref there._redH, l)) + Apart(AhdTiles.At(ref _blueH, k), AhdTiles.At(ref there._blueH, l)),
            Apart(AhdTiles.At(ref _lightV, k), AhdTiles.At(ref there._lightV, l)) + Apart(AhdTiles.At(ref _redV, k), AhdTiles.At(ref there._redV, l)) + Apart(AhdTiles.At(ref _blueV, k), AhdTiles.At(ref there._blueV, l)));
    }

    /// <summary>What is kept of a row, each a value for every second column.</summary>
    private enum Kept
    {
        // The photosites themselves, at even columns and at odd ones.
        Even, Odd,
        // Of those with green: how bright, how far red and blue lie over green, and the colour beside them and the one above and below.
        Light, Red, Blue, Beside, Above,
        // Of those without: the same for each guess, and its green and its third colour.
        LightH, RedH, BlueH, LightV, RedV, BlueV, GreenH, GreenV, ThirdH, ThirdV,
        // What was chosen, for even columns and for odd ones, and how far red and blue lie over green there.
        ChosenRedEven, ChosenRedOdd, ChosenGreenEven, ChosenGreenOdd, ChosenBlueEven, ChosenBlueOdd,
        OverRedEven, OverRedOdd, OverBlueEven, OverBlueOdd,
        // The three above each other in order, for even columns and for odd ones. These are one row each.
        Sorted,
    }

    /// <summary>The rows a tile needs at a time. They take turns: a row's place is that of the one so many before it.</summary>
    private sealed class HeldRows : IDisposable
    {
        // For how many rows each is held: a guess asks two rows either way of the photosites, and a vote two either way of green.
        private const int Turns = 5;
        private const int Kinds = (int)Kept.Sorted, SortedRows = 6;

        private readonly ScratchMemory<float> _values;
        private readonly ScratchMemory<int> _votes;
        private readonly bool[] _strange = new bool[Turns];
        private readonly int _stride;

        public HeldRows(int left, int right)
        {
            // An even column, so that the halves are the frame's own even and odd ones. The pixels a median asks lie one out, what is voted on for them two more, and what the guesses go by two more.
            X = (left - 6) & ~1;
            var lanes = Vector<float>.Count;
            Half = ((right + 6 - X + 1) / 2 + lanes - 1) / lanes * lanes;
            _stride = Half + (2 * lanes);
            _values = ScratchMemory.Rent<float>(((Kinds * Turns) + SortedRows) * _stride);
            _votes = ScratchMemory.Rent<int>(Turns * _stride);
            _values.AsSpan().Clear();
        }

        /// <summary>The frame's column at which the rows begin, an even one that may lie outside.</summary>
        public int X { get; }

        /// <summary>How many values a half of a row has.</summary>
        public int Half { get; }

        public ref float Of(Kept kind, int y) => ref _values.AsSpan()[((((int)kind * Turns) + Turn(y)) * _stride) + Vector<float>.Count];

        /// <summary>The photosites without green, for a row whose first of them stands at column <paramref name="first"/> of two.</summary>
        public ref float Colour(int y, int first) => ref Of(first == 0 ? Kept.Even : Kept.Odd, y);

        /// <summary>The photosites of green of such a row.</summary>
        public ref float Greens(int y, int first) => ref Of(first == 0 ? Kept.Odd : Kept.Even, y);

        /// <summary>One half of what was chosen for a colour in a row.</summary>
        public ref float ChosenHalf(int colour, int part, int y) => ref Of(Kept.ChosenRedEven + (2 * colour) + part, y);

        /// <summary>What was chosen for a colour at a column of the frame.</summary>
        public ref float Chosen(int colour, int x, int y) => ref Unsafe.Add(ref ChosenHalf(colour, (x - X) & 1, y), (x - X) >> 1);

        public ref float Over(int colour, int part, int y) => ref Of((colour == AhdTiles.Red ? Kept.OverRedEven : Kept.OverBlueEven) + part, y);

        public ref float Sorted(int rank, int part) => ref _values.AsSpan()[(((Kinds * Turns) + (2 * rank) + part) * _stride) + Vector<float>.Count];

        /// <summary>The votes of a row's photosites without green, and a few places to either side that nobody reads.</summary>
        public Span<int> Votes(int y) => _votes.AsSpan().Slice((Turn(y) * _stride) + Vector<float>.Count, Half);

        public bool IsStrange(int y) => _strange[Turn(y)];

        public void SetStrange(int y, bool isStrange) => _strange[Turn(y)] = isStrange;

        // A row above the frame's first is asked for by none but the first tiles, which never read it.
        private static int Turn(int y) => (y + Turns) % Turns;

        public void Dispose()
        {
            ((IDisposable)_values).Dispose();
            ((IDisposable)_votes).Dispose();
        }
    }
}
