using System.Diagnostics;
using System.Numerics;
const int W = 3008, H = 3008, Margin = 16; int cw = W + 2 * Margin, ch = H + 2 * Margin;
var rng = new Random(3); var plane = new float[W * H];
for (var i = 0; i < plane.Length; i++) { var (x, y) = (i % W, i / W); plane[i] = MathF.Round(1000f + 0.05f * x + 0.02f * y + (float)(Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Sin(2 * Math.PI * rng.NextDouble())) * 60f); }
for (var s = 0; s < 4000; s++) { var (sx, sy, a, r) = (rng.Next(W), rng.Next(H), MathF.Exp((float)rng.NextDouble() * 6f + 4f), 1.2f + (float)rng.NextDouble()); for (var y = Math.Max(0, sy - 9); y < Math.Min(H, sy + 10); y++) { for (var x = Math.Max(0, sx - 9); x < Math.Min(W, sx + 10); x++) { plane[y * W + x] = MathF.Min(65535f, plane[y * W + x] + MathF.Round(a * MathF.Exp(-((x - sx) * (x - sx) + (y - sy) * (y - sy)) / (2 * r * r)))); } } }
for (var i = 0; i < 300; i++) { plane[rng.Next(plane.Length)] = float.NaN; }
var level = new Level([480f, 478f, 481f, 479f], [0.5f / 520f, 0.5f / 522f, 0.5f / 519f, 0.5f / 521f]); var toCanvas = Matrix3x2.CreateRotation(0.0035f, new Vector2(W / 2f, H / 2f)) * Matrix3x2.CreateTranslation(Margin + 1.37f, Margin + 0.23f);
var deltas = new Deltas(new(0.31f, -0.22f), Vector2.Zero, new(-0.27f, 0.18f)); int[] colours = [0, 1, 1, 2]; var grid = Grid.For(cw, ch, 32); var scale = MathF.Sqrt(MathF.Abs(toCanvas.GetDeterminant())); var enough = grid.ColumnWidth * grid.RowHeight / (scale * scale) / 16f;
Console.WriteLine(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")); Console.WriteLine($"{grid.Columns} x {grid.Rows} blocks, one thread, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, Vector256 in hardware: {System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated}");
var (old, fresh) = (Run(new Samples()), Run(new Faster())); (old, fresh) = (Run(new Samples()), Run(new Faster()));
long same = 0, all = 0; for (var i = 0; i < old.Values.Length; i++) { all++; if (BitConverter.SingleToInt32Bits(old.Values[i]) == BitConverter.SingleToInt32Bits(fresh.Values[i])) { same++; } }
Console.WriteLine($"the same to the bit: {same} of {all}");
Console.WriteLine($"a whole frame would take one thread, ms: old {old.Gather + old.Fit:F0} (gather {old.Gather:F0}, fit {old.Fit:F0}); new {fresh.Gather + fresh.Fit:F0} (gather {fresh.Gather:F0}, fit {fresh.Fit:F0}); medians looked for nearby {Faster.Looked}, not found there {Faster.Missed}, {Faster.Kept / (double)Math.Max(1, Faster.Looked):F0} values sorted each");
if (Faster.Ticks[0] > 0) { string[] names = ["first medians", "residuals", "shares", "sums", "medians of the rounds"]; for (var k = 0; k < 5; k++) { Console.WriteLine($"  {names[k]}: {Faster.Ticks[k] / (double)Stopwatch.Frequency * 1000 / 2 * 95 / 24:F0} ms"); } }

(float[] Values, double Gather, double Fit) Run(Samples samples)
{
    // Every fourth row of blocks: a quarter of the frame, its edges with it.
    var values = new List<float>(); var gather = new Stopwatch(); var fit = new Stopwatch(); var rows = 0;
    for (var row = 0; row < grid.Rows; row += 4)
    {
        rows++;
        for (var column = 0; column < grid.Columns; column++)
        {
            gather.Start(); samples.Gather(plane, W, H, level, colours, toCanvas, deltas, grid, column, row, scale, 4); gather.Stop();
            fit.Start(); for (var p = 0; p < 4; p++) { var (a, b, c, d) = samples.Read(p, enough); values.AddRange([a, b, c, d]); } fit.Stop();
        }
    }
    var whole = grid.Rows / (double)rows; return ([.. values], gather.Elapsed.TotalMilliseconds * whole, fit.Elapsed.TotalMilliseconds * whole);
}
