// Does one file of arithmetic (DrizzleMath.cs) give the same bits on the processor and on a graphics card, and how fast is each? The two passes of the rejecting drizzle.
//   card [folder of 16-bit lights | side in pixels] [frames]
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.ShaderCompiler;
using static DrizzleMath;
using static Glsl;

var where = args.Length > 0 ? args[0] : "800"; var count = args.Length > 1 ? int.Parse(args[1]) : 6;
var (frames, w, h) = Directory.Exists(where) ? Lights(where, count) : MadeUp(int.Parse(where), count);
count = frames.Count;
const int Margin = 16; const float HalfP = 0.5f, Low = 3f, High = 5f;
int cw = w + 2 * Margin, ch = h + 2 * Margin, cells = cw * ch;
int columns = Math.Max(1, (cw + 16) / 32), rows = Math.Max(1, (ch + 16) / 32);
var colours = new[] { 0, 1, 1, 2 };
Matrix3x2 To(int i) => Matrix3x2.CreateRotation(0.0035f, new Vector2(w / 2f, h / 2f)) * Matrix3x2.CreateTranslation(Margin + 0.37f * i, Margin + 0.23f * i);
var rng = new Random(5);
var skies = Enumerable.Range(0, count).Select(_ => Enumerable.Range(0, 4 * columns * rows).Select(_ => 0.5f + (float)(rng.NextDouble() - 0.5) * 0.02f).ToArray()).ToArray();
var subtract = new Vector4(480f, 480f, 480f, 480f);
var multiply = frames.Select(f => { var s = Enumerable.Range(0, 4).Select(p => Median(f, p)).ToArray(); return new Vector4(0.5f / (s[0] - 480f), 0.5f / (s[1] - 480f), 0.5f / (s[2] - 480f), 0.5f / (s[3] - 480f)); }).ToArray();
var bad = new uint[(w * h + 31) / 32]; for (var i = 0; i < w * h / 5000; i++) { var at = rng.Next(w * h); bad[at >> 5] |= 1u << (at & 31); }
Console.WriteLine($"{count} frames of {w} x {h}, canvas {cw} x {ch}, sky {columns} x {rows} blocks, {Environment.ProcessorCount} threads, {RuntimeInformation.ProcessArchitecture}");

// ---- the processor, with the shared arithmetic and with today's
var shared = Processor(true); var today = Processor(false);
long other = 0; double worst = 0; long far = 0;
for (var i = 0; i < 3 * cells; i++)
{
    if (!(shared.Kept[2 * i + 1] > 0) || !(today.Kept[2 * i + 1] > 0)) { continue; }
    double a = shared.Kept[2 * i] / shared.Kept[2 * i + 1], b = today.Kept[2 * i] / today.Kept[2 * i + 1], n = today.Sums[3 * i + 1], m = today.Sums[3 * i] / n, sd = Math.Sqrt(Math.Max(0, today.Sums[3 * i + 2] / n - m * m) / n);
    if (sd > 0) { var d = Math.Abs(a - b) / sd; worst = Math.Max(worst, d); if (d > 0.1) { far++; } }
    if (Math.Abs(shared.Kept[2 * i + 1] - today.Kept[2 * i + 1]) > 0.01) { other++; }
}
Console.WriteLine($"processor, shared against today's arithmetic: {shared.Rejected} against {today.Rejected} left out of {today.Judged}; cells that kept others: {other} of {3 * cells}; off by more than a tenth of the pixel's noise: {far}, the most {worst:F3}");

if (Is("SPOTS")) { Spots(); return; }

// ---- the card
using var card = new Card();
Console.WriteLine($"card: {card.Name}; rounds to the nearest on request: {card.RoundsToNearest}; push constants {card.PushBytes} bytes; largest buffer {card.LargestBuffer / 1e6:F0} MB");
if (!card.RoundsToNearest) { Console.WriteLine("not used: it does not promise the rounding"); return; }
var math = ToShader.Translate(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "DrizzleMath.cs")));
var moments = card.Program(Compile("moments.comp")); var clipped = card.Program(Compile("clipped.comp"));
ulong F = 4;
var sums = card.OnTheCard((ulong)(3 * 3 * (long)cells) * F); var kept = card.OnTheCard((ulong)(2 * 3 * (long)cells) * F); var slope = card.OnTheCard((ulong)(3 * (long)cells) * F);
var tally = card.OnTheCard(8); var mask = card.OnTheCard((ulong)bad.Length * 4);
var slots = Enumerable.Range(0, 3).Select(i => new { Slot = card.NewSlot((uint)i), From = card.ToSend((ulong)(w * h) * F), Raw = card.OnTheCard((ulong)(w * h) * F), SkyFrom = card.ToSend((ulong)skies[0].Length * F), Sky = card.OnTheCard((ulong)skies[0].Length * F) }).ToArray();
var sets = slots.Select(s => card.Set(s.Raw, s.Sky, sums, kept, tally, mask, slope)).ToArray();
var extra = card.NewSlot(10); double none = 0;
card.Send(extra, c => card.Clear(c, extra.Times, sums, kept, slope, tally)); card.Wait(extra);
var sendMask = card.ToSend(mask.Bytes); Put(MemoryMarshal.Cast<uint, float>(bad).ToArray(), sendMask); card.Send(extra, c => card.Copy(c, extra.Times, sendMask, mask)); card.Wait(extra);
if (Environment.GetEnvironmentVariable("STEPS") == "1") { Steps(); return; }
var (momentsWall, momentsCard) = Pass(moments);
var fetch = card.ToFetch(sums.Bytes); var clock = Stopwatch.StartNew(); card.Send(extra, c => card.Copy(c, extra.Times, sums, fetch)); card.Wait(extra);
var sumsBack = Get(fetch, 9 * cells); var fetched = clock.Elapsed.TotalMilliseconds;
Console.WriteLine($"first pass, bit for bit: {Same(sumsBack, shared.Sums)} of {9 * cells} values the same; {Apart(sumsBack, shared.Sums)}");
clock.Restart(); var slopes = Slopes(sumsBack); var sendSlope = card.ToSend(slope.Bytes); Put(slopes, sendSlope); card.Send(extra, c => card.Copy(c, extra.Times, sendSlope, slope)); card.Wait(extra); var sloped = clock.Elapsed.TotalMilliseconds;
var (clippedWall, clippedCard) = Pass(clipped);
var fetchKept = card.ToFetch(kept.Bytes); card.Send(extra, c => card.Copy(c, extra.Times, kept, fetchKept)); card.Wait(extra); var keptBack = Get(fetchKept, 6 * cells);
var fetchTally = card.ToFetch(8); card.Send(extra, c => card.Copy(c, extra.Times, tally, fetchTally)); card.Wait(extra); var t = MemoryMarshal.Cast<float, uint>(Get(fetchTally, 2)).ToArray();
Console.WriteLine($"second pass, bit for bit: {Same(keptBack, shared.Kept)} of {6 * cells} values the same; left out {t[0]} and {shared.Rejected}, judged {t[1]} and {shared.Judged}");
Console.WriteLine($"ms for each frame     processor today {today.First / count,6:F1} + {today.Second / count,6:F1}   shared {shared.First / count,6:F1} + {shared.Second / count,6:F1}   card {momentsWall / count,6:F1} + {clippedWall / count,6:F1} (of it computing {momentsCard / count:F1} + {clippedCard / count:F1})");
Console.WriteLine($"once: sums back {fetched:F0} ms, slopes {sloped:F0} ms");

(double Wall, double OnCard) Pass(Vortice.Vulkan.VkPipeline program)
{
    var wall = Stopwatch.StartNew(); double onCard = none;
    for (var i = 0; i < count; i++)
    {
        var s = slots[i % slots.Length]; onCard += card.Wait(s.Slot);
        Put(frames[i], s.From); Put(skies[i], s.SkyFrom);
        var words = Words(i); var set = sets[i % slots.Length];
        card.Send(s.Slot, c => { card.Copy(c, 40, s.SkyFrom, s.Sky); card.Frame(c, s.Slot.Times, program, set, s.From, s.Raw, words); });
    }
    foreach (var s in slots) { onCard += card.Wait(s.Slot); }
    return (wall.Elapsed.TotalMilliseconds, onCard);
}

// Every step of the arithmetic for a million photosites, on the card and here: at which step do the two part first, and what would give the card's bits?
void Steps()
{
    const int Side = 1024, N = Side * Side; var program = card.Program(Compile("steps.comp")); var words = Words(1) with { CanvasW = Side, CanvasH = Side }; var s = slots[0];
    Put(frames[1], s.From); Put(skies[1], s.SkyFrom); card.Send(s.Slot, c => { card.Copy(c, 40, s.SkyFrom, s.Sky); card.Frame(c, s.Slot.Times, program, sets[0], s.From, s.Raw, words); }); card.Wait(s.Slot);
    var back = card.ToFetch(17 * (ulong)N * 4); card.Send(extra, c => card.Copy(c, extra.Times, sums, back)); card.Wait(extra); var got = Get(back, 17 * N); var f = Words(1);
    string[] names = ["xx as sent", "x0 as sent", "x * xx", "y * xy", "their sum", "+ x0", "landing x", "landing y", "among blocks", "sky", "raw value", "levelled", "covered x", "covered y", "area", "weighted", "squared"];
    var first = new long[17]; var same = new long[17]; var shown = 0; var guesses = new Dictionary<string, long>();
    for (var at = 0; at < N; at++)
    {
        int gx = at % Side, gy = at / Side, x = gx * 47 % w, y = gy * 53 % h, place = ((y & 1) << 1) | (x & 1);
        float across = x * f.XX, down = y * f.XY, both = across + down, px = landing(x, y, f.XX, f.XY, f.X0, 0f, 0f), py = landing(x, y, f.YX, f.YY, f.Y0, 0f, 0f);
        float sky = SkyShared(skies[1], f, place, px, py), v = levelled(frames[1][y * w + x], 480f, new[] { f.Multiply.X, f.Multiply.Y, f.Multiply.Z, f.Multiply.W }[place], sky);
        float dx = covered(px - HalfP, px + HalfP, firstCell(px - HalfP)), dy = covered(py - HalfP, py + HalfP, firstCell(py - HalfP)), area = dx * dy, weighted = v * area;
        float[] mine = [f.XX, f.X0, across, down, both, both + f.X0, px, py, amongBlocks(px, f.PerPixelX, columns), sky, frames[1][y * w + x], v, dx, dy, area, weighted, v * weighted];
        var found = false;
        for (var k = 0; k < 17; k++)
        {
            var theirs = got[k * N + at]; if (BitConverter.SingleToInt32Bits(theirs) == BitConverter.SingleToInt32Bits(mine[k])) { same[k]++; continue; }
            if (found) { continue; }
            found = true; first[k]++;
            if (shown++ < 6) { Console.WriteLine($"  x {x} y {y}: {names[k]} is {theirs:R} on the card and {mine[k]:R} here, {BitConverter.SingleToInt32Bits(theirs) - BitConverter.SingleToInt32Bits(mine[k])} steps of the last digit apart"); }
        }
        void Guess(string name, float value, int k) { if (BitConverter.SingleToInt32Bits(got[k * N + at]) == BitConverter.SingleToInt32Bits(value)) { guesses[name] = guesses.GetValueOrDefault(name) + 1; } }
        Guess("their sum: as written", both, 4); Guess("their sum: x*xx merged into it", MathF.FusedMultiplyAdd(x, f.XX, down), 4); Guess("their sum: y*xy merged into it", MathF.FusedMultiplyAdd(y, f.XY, across), 4);
        Guess("landing x: as written", px, 6); Guess("landing x: x*xx merged", MathF.FusedMultiplyAdd(x, f.XX, down) + f.X0, 6); Guess("landing x: y*xy merged", MathF.FusedMultiplyAdd(y, f.XY, across) + f.X0, 6);
        Guess("landing x: offset first, both merged", MathF.FusedMultiplyAdd(x, f.XX, MathF.FusedMultiplyAdd(y, f.XY, f.X0)), 6); Guess("landing x: offset first, the other way", MathF.FusedMultiplyAdd(y, f.XY, MathF.FusedMultiplyAdd(x, f.XX, f.X0)), 6);
        Guess("landing x: in double, rounded once", (float)((double)x * f.XX + (double)y * f.XY + f.X0), 6);
    }
    for (var k = 0; k < 17; k++) { Console.WriteLine($"{names[k],-14} the same {same[k],8} of {N}; the first to differ {first[k],8} times"); }
    foreach (var (name, n) in guesses.OrderBy(g => g.Key, StringComparer.Ordinal)) { Console.WriteLine($"  the card's bits, {name}: {n} of {N}"); }
}

// The values that move by more than a tenth of their noise: do they lie together or alone, and how near the line between kept and left out is the contribution that decides?
void Spots()
{
    var slopes = Slopes(today.Sums); var spots = new List<(double Moved, int C, int X, int Y, double Before, double After, double Noise, double KeptBefore, double KeptAfter, double OffTheLine, int Contributions)>();
    for (var i = 0; i < 3 * cells; i++)
    {
        double kb = today.Kept[2 * i + 1], ka = shared.Kept[2 * i + 1]; if (!(kb > 0) || !(ka > 0)) { continue; }
        double b = today.Kept[2 * i] / kb, a = shared.Kept[2 * i] / ka, n = today.Sums[3 * i + 1], m = today.Sums[3 * i] / n, sd = Math.Sqrt(Math.Max(0, today.Sums[3 * i + 2] / n - m * m) / n);
        if (!(sd > 0) || Math.Abs(a - b) / sd <= 0.1) { continue; }
        int c = i / cells, at = i % cells, xc = at % cw, yc = at / cw; double nearest = double.PositiveInfinity; var many = 0;
        for (var frame = 0; frame < count; frame++)
        {
            var words = Words(frame); var map = To(frame); float[] mul = [words.Multiply.X, words.Multiply.Y, words.Multiply.Z, words.Multiply.W]; var middle = Vector2.Transform(new Vector2(xc, yc), new Matrix3x2(words.IXX, words.IYX, words.IXY, words.IYY, words.IX0, words.IY0));
            for (var y = Math.Max(0, (int)middle.Y - 3); y <= Math.Min(h - 1, (int)middle.Y + 3); y++)
            {
                for (var x = Math.Max(0, (int)middle.X - 3); x <= Math.Min(w - 1, (int)middle.X + 3); x++)
                {
                    var place = ((y & 1) << 1) | (x & 1); var where = y * w + x; if (colours[place] != c || (bad[where >> 5] >> (where & 31) & 1u) != 0) { continue; }
                    var p = Vector2.Transform(new Vector2(x, y), map); float dy = covered(p.Y - HalfP, p.Y + HalfP, yc), dx = covered(p.X - HalfP, p.X + HalfP, xc); if (dx <= 0f || dy <= 0f) { continue; }
                    double v = levelled(frames[frame][where], 480f, mul[place], SkyToday(skies[frame], place, p.X, p.Y)), area = dx * dy, others = n - area, sum = today.Sums[3 * i] - v * area, mean = sum / others, spread = Math.Sqrt(Math.Max(0, (today.Sums[3 * i + 2] - v * v * area) / others - mean * mean));
                    many++; var off = v - mean; var line = (off > 0 ? High : Low) * spread + 2.0 * slopes[i]; nearest = Math.Min(nearest, Math.Abs(Math.Abs(off) / line - 1));
                }
            }
        }
        spots.Add((Math.Abs(a - b) / sd, c, xc, yc, b, a, sd, kb, ka, nearest, many));
    }
    spots.Sort((s, o) => o.Moved.CompareTo(s.Moved));
    var alone = spots.Count(s => !spots.Any(o => o.C == s.C && (o.X != s.X || o.Y != s.Y) && Math.Abs(o.X - s.X) <= 8 && Math.Abs(o.Y - s.Y) <= 8));
    Console.WriteLine($"{spots.Count} values moved by more than a tenth of their noise; {alone} of them have no other of their colour within 8 pixels");
    // A cell of one contribution, or of two alike, has no noise of its own but a rounding's rest, so what it moved by is said as it is.
    var few = spots.Where(s => s.Contributions <= 2 || s.Noise < 1e-6).ToList(); spots.RemoveAll(few.Contains);
    Console.WriteLine($"{few.Count} of them are cells of one or two contributions, with no noise to speak of: the most that one of them moved is {(few.Count == 0 ? 0 : few.Max(s => Math.Abs(s.Before - s.After))):E1}, on a scale where the sky's noise in one photo is about {(spots.Count == 0 ? 0 : spots.Average(s => s.Noise * Math.Sqrt(s.Contributions))):F3}");
    Console.WriteLine($"{spots.Count} others; the most that one of them moved is {(spots.Count == 0 ? 0 : spots.Max(s => s.Moved)):F2} times its noise");
    foreach (var limit in new[] { 1e-7, 1e-6, 1e-5, 1e-4, 1e-3 }) { Console.WriteLine($"  the deciding contribution lies within {limit:E0} of the line: {spots.Count(s => s.OffTheLine <= limit)}"); }
    foreach (var s in spots.Take(12)) { Console.WriteLine($"  colour {s.C} at {s.X},{s.Y}: {s.Before:F5} becomes {s.After:F5}, noise {s.Noise:F5}, {s.Moved:F2} times; weight kept {s.KeptBefore:F2} and {s.KeptAfter:F2} of {s.Contributions} contributions; off the line by {s.OffTheLine:E1}"); }
}

static bool Is(string name) => Environment.GetEnvironmentVariable(name) == "1";

FrameWords Words(int i)
{
    var m = To(i); Matrix3x2.Invert(m, out var back);
    return new FrameWords
    {
        XX = m.M11, XY = m.M21, X0 = m.M31, YX = m.M12, YY = m.M22, Y0 = m.M32, IXX = back.M11, IXY = back.M21, IX0 = back.M31, IYX = back.M12, IYY = back.M22, IY0 = back.M32,
        Subtract = subtract, Multiply = multiply[i], Width = w, Height = h, CanvasW = cw, CanvasH = ch, Columns = columns, Rows = rows, PerPixelX = columns / (float)cw, PerPixelY = rows / (float)ch, HalfP = HalfP,
        Reach = Math.Max(Math.Abs(back.M11) + Math.Abs(back.M21), Math.Abs(back.M12) + Math.Abs(back.M22)) * (0.5f + HalfP) + 0.01f, LowSigma = Low, HighSigma = High, Colours = 0u | (1u << 2) | (1u << 4) | (2u << 6),
    };
}

uint[] Compile(string name)
{
    var dir = AppContext.BaseDirectory; var source = "#version 450\n" + (Is("APART") ? "#define APART\n" : "") + File.ReadAllText(Path.Combine(dir, "common.glsl")).Replace("int colourOf", math + "\nint colourOf") + File.ReadAllText(Path.Combine(dir, name));
    if (Environment.GetEnvironmentVariable("PLANT") == "1") { var was = source; source = source.Replace("float p = across + down + offset;", "float p = across + (down + offset);"); Console.WriteLine($"{name}: planted, the same three numbers added in another order: {was != source}"); }
    using var compiler = new Compiler();
    var result = compiler.Compile(source, name, new CompilerOptions { TargetEnv = TargetEnvironmentVersion.Vulkan_1_1, ShaderStage = ShaderKind.ComputeShader });
    if (result.Status != CompilationStatus.Success) { File.WriteAllText(Path.Combine(dir, name + ".failed.glsl"), source); throw new InvalidOperationException(result.ErrorMessage); }
    var words = ToShader.WithoutMerging(MemoryMarshal.Cast<byte, uint>(result.Bytecode).ToArray(), out var marked);
    if (Is("MAY_MERGE")) { words = MemoryMarshal.Cast<byte, uint>(result.Bytecode).ToArray(); }
    Console.WriteLine($"{name}: {(Is("MAY_MERGE") ? "not marked" : "marked")}, {(Is("NO_RTE") ? "no rounding asked for" : "rounding asked for")}, products {(Is("APART") ? "kept apart" : "as they are")}");
    if (Is("NO_RTE")) { return words; }
    Console.WriteLine($"{name}: {words.Length * 4} bytes, {marked} float operations marked as not to be merged");
    return Rounding.ToNearest(words);
}

// The drizzle as the processor does it: strips of the canvas in parallel, the photosites row by row, each put down in the cells it covers.
(float[] Sums, float[] Kept, long Rejected, long Judged, double First, double Second) Processor(bool sharedMath)
{
    var s = new float[9 * cells]; var k = new float[6 * cells]; long rejected = 0, judged = 0;
    var clock = Stopwatch.StartNew(); for (var i = 0; i < count; i++) { Walk(i, null); } var first = clock.Elapsed.TotalMilliseconds;
    var slopes = Slopes(s); clock.Restart(); for (var i = 0; i < count; i++) { Walk(i, slopes); }
    return (s, k, rejected, judged, first, clock.Elapsed.TotalMilliseconds);

    void Walk(int frame, float[]? slopes)
    {
        var (raw, sky, words, m) = (frames[frame], skies[frame], Words(frame), To(frame)); Matrix3x2.Invert(m, out var back);
        var (mulX, mulY, mulZ, mulW) = (words.Multiply.X, words.Multiply.Y, words.Multiply.Z, words.Multiply.W); float[] mul = [mulX, mulY, mulZ, mulW];
        Parallel.For(0, (ch + 63) / 64, strip =>
        {
            int top = strip * 64, bottom = Math.Min(ch, top + 64); long r = 0, j = 0;
            float[] ys = [Vector2.Transform(new(0, top), back).Y, Vector2.Transform(new(cw, top), back).Y, Vector2.Transform(new(0, bottom), back).Y, Vector2.Transform(new(cw, bottom), back).Y];
            for (var y = Math.Max(0, (int)ys.Min() - 3); y < Math.Min(h, (int)ys.Max() + 4); y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var at = y * w + x; var value = raw[at];
                    if (float.IsNaN(value) || (bad[at >> 5] >> (at & 31) & 1u) != 0) { continue; }
                    float px, py;
                    if (sharedMath) { px = landing(x, y, words.XX, words.XY, words.X0, 0f, 0f); py = landing(x, y, words.YX, words.YY, words.Y0, 0f, 0f); }
                    else { var p = Vector2.Transform(new Vector2(x, y), m); (px, py) = (p.X, p.Y); }
                    int y0 = Math.Max(top, firstCell(py - HalfP)), y1 = Math.Min(bottom - 1, lastCell(py + HalfP)), x0 = Math.Max(0, firstCell(px - HalfP)), x1 = Math.Min(cw - 1, lastCell(px + HalfP));
                    if (y1 < y0 || x1 < x0) { continue; }
                    var place = ((y & 1) << 1) | (x & 1); var c = colours[place];
                    var v = levelled(value, 480f, mul[place], sharedMath ? SkyShared(sky, words, place, px, py) : SkyToday(sky, place, px, py));
                    for (var yc = y0; yc <= y1; yc++)
                    {
                        var dy = covered(py - HalfP, py + HalfP, yc); if (dy <= 0f) { continue; }
                        for (var xc = x0; xc <= x1; xc++)
                        {
                            var dx = covered(px - HalfP, px + HalfP, xc); if (dx <= 0f) { continue; }
                            var area = dx * dy; var plane = c * cells + yc * cw + xc; var from = 3 * plane;
                            if (slopes is null) { var weighted = v * area; s[from] += weighted; s[from + 1] += area; s[from + 2] += v * weighted; continue; }
                            j++;
                            if (!(sharedMath ? keeps(v, area, s[from], s[from + 1], s[from + 2], slopes[plane], Low, High, 4f, 2f) : KeepsToday(v, area, s[from], s[from + 1], s[from + 2], slopes[plane]))) { r++; continue; }
                            k[2 * plane] += v * area; k[2 * plane + 1] += area;
                        }
                    }
                }
            }
            Interlocked.Add(ref rejected, r); Interlocked.Add(ref judged, j);
        });
    }
}

float SkyShared(float[] sky, in FrameWords f, int place, float px, float py)
{
    float atX = amongBlocks(px, f.PerPixelX, columns), atY = amongBlocks(py, f.PerPixelY, rows); int column = blockBefore(atX, columns), row = blockBefore(atY, rows);
    int here = place * columns * rows + row * columns + column, right = columns == 1 ? 0 : 1, below = rows == 1 ? 0 : columns;
    return between(sky[here], sky[here + right], sky[here + below], sky[here + below + right], pastBlock(atX, column, columns), pastBlock(atY, row, rows));
}

float SkyToday(float[] sky, int place, float px, float py)
{
    (int, float) Between(float blocks, int n) { if (n == 1) { return (0, 0f); } var at = Math.Clamp(blocks, 0f, n) - 0.5f; var first = Math.Clamp((int)MathF.Floor(at), 0, n - 2); return (first, at - first); }
    var (column, across) = Between((px + 0.5f) * columns / cw, columns); var (row, down) = Between((py + 0.5f) * rows / ch, rows);
    int here = place * columns * rows + row * columns + column, right = columns == 1 ? 0 : 1, below = rows == 1 ? 0 : columns;
    var top = sky[here] + across * (sky[here + right] - sky[here]); var bottom = sky[here + below] + across * (sky[here + below + right] - sky[here + below]); return top + down * (bottom - top);
}

static bool KeepsToday(float value, float area, float sum, float weight, float squares, float slope)
{
    var otherWeight = (double)weight - area; if (otherWeight < 4f) { return true; }
    var otherSum = sum - (double)value * area; var otherSquares = squares - (double)value * value * area; var mean = otherSum / otherWeight; var variance = otherSquares / otherWeight - mean * mean;
    if (variance <= 0d) { return true; }
    var sd = Math.Sqrt(variance); var deviation = value - mean; var allowance = 2.0 * slope; return deviation <= High * sd + allowance && -deviation <= Low * sd + allowance;
}

float[] Slopes(float[] s)
{
    var result = new float[3 * cells];
    Parallel.For(0, 3 * ch, line =>
    {
        int c = line / ch, y = line % ch;
        for (var x = 0; x < cw; x++)
        {
            int at = c * cells + y * cw + x; if (!(s[3 * at + 1] > 0f)) { continue; }
            float m = s[3 * at] / s[3 * at + 1], most = 0f;
            void Look(bool inside, int next) { if (inside && s[3 * next + 1] > 0f) { most = MathF.Max(most, MathF.Abs(s[3 * next] / s[3 * next + 1] - m)); } }
            Look(x > 0, at - 1); Look(x < cw - 1, at + 1); Look(y > 0, at - cw); Look(y < ch - 1, at + cw); result[at] = most;
        }
    });
    return result;
}

static string Apart(float[] a, float[] b)
{
    long n = 0, first = -1, last = -1; var steps = new long[5]; double worst = 0;
    for (var i = 0; i < a.Length; i++)
    {
        var d = Math.Abs((long)BitConverter.SingleToInt32Bits(a[i]) - BitConverter.SingleToInt32Bits(b[i])); if (d == 0) { continue; }
        n++; if (first < 0) { first = i; } last = i; steps[d == 1 ? 0 : d <= 4 ? 1 : d <= 64 ? 2 : d <= 4096 ? 3 : 4]++; if (b[i] != 0) { worst = Math.Max(worst, Math.Abs((a[i] - b[i]) / b[i])); }
    }
    return n == 0 ? "none apart" : $"apart: from value {first} to {last}; by 1 step of the last digit {steps[0]}, 2 to 4 {steps[1]}, to 64 {steps[2]}, to 4096 {steps[3]}, more {steps[4]}; the most, as a part of the value, {worst:E1}";
}

static long Same(float[] a, float[] b) { long n = 0; for (var i = 0; i < a.Length; i++) { if (BitConverter.SingleToInt32Bits(a[i]) == BitConverter.SingleToInt32Bits(b[i])) { n++; } } return n; }

static unsafe void Put(float[] values, Card.Buffer to) => Parallel.For(0, 8, part =>
{
    int from = (int)((long)values.Length * part / 8), end = (int)((long)values.Length * (part + 1) / 8); values.AsSpan(from, end - from).CopyTo(new Span<float>((float*)to.Mapped + from, end - from));
});

static unsafe float[] Get(Card.Buffer from, int n) => new Span<float>((void*)from.Mapped, n).ToArray();

float Median(float[] f, int place) { var some = new List<float>(); for (var y = place >> 1; y < h; y += 14) { for (var x = place & 1; x < w; x += 14) { if (!float.IsNaN(f[y * w + x])) { some.Add(f[y * w + x]); } } } some.Sort(); return some[some.Count / 2]; }

static (List<float[]>, int, int) MadeUp(int side, int count)
{
    var r = new Random(1); var result = new List<float[]>();
    for (var i = 0; i < count; i++)
    {
        var f = new float[side * side];
        for (var at = 0; at < f.Length; at++) { f[at] = 1000f + (float)(Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Sin(2 * Math.PI * r.NextDouble())) * 60f + (r.Next(900) == 0 ? 3000f : 0f); }
        for (var at = 0; at < 20; at++) { f[r.Next(f.Length)] = float.NaN; }
        result.Add(f);
    }
    return (result, side, side);
}

static (List<float[]>, int, int) Lights(string folder, int count)
{
    var result = new List<float[]>(); int width = 0, height = 0;
    foreach (var path in Directory.GetFiles(folder, "*.fits").Order(StringComparer.OrdinalIgnoreCase).Take(count))
    {
        var bytes = File.ReadAllBytes(path); var cards = new Dictionary<string, string>(); var at = 0;
        for (; ; at += 80) { var line = System.Text.Encoding.ASCII.GetString(bytes, at, 80); if (line.StartsWith("END ")) { break; } if (line[8] == '=') { cards.TryAdd(line[..8].Trim(), line[10..].Split('/')[0].Trim()); } }
        var data = (at / 2880 + 1) * 2880; if (cards["BITPIX"] != "16") { throw new InvalidDataException(path); }
        (width, height) = (int.Parse(cards["NAXIS1"]), int.Parse(cards["NAXIS2"])); var f = new float[width * height];
        Parallel.For(0, height, y => { for (var x = 0; x < width; x++) { f[y * width + x] = BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(data + 2 * (y * width + x), 2)) + 32768f; } });
        result.Add(f);
    }
    return (result, width, height);
}
