using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TianWen.Lib.Stat;

namespace TianWen.Lib.Imaging.StarRemoval.Giants;

/// <summary>
/// The law a giant's glow follows far from it, per colour: light over distance squared, a part that falls faster, and one round
/// haze where the photo shows one (thin cloud, a filter's scatter). None of the three is ever below zero.
/// </summary>
/// <param name="Square">The light at 100 px that falls as 1 over distance squared.</param>
/// <param name="Cube">The light at 100 px that falls as 1 over distance cubed.</param>
/// <param name="Haze">The haze's height in its middle.</param>
/// <param name="HazePx">The haze's size; 0 for none.</param>
internal readonly record struct HaloLaw(double Square, double Cube, double Haze, double HazePx)
{
    // Nearer than this the law is not asked for, and must not run off to infinity.
    private const double NearestPx = 20;

    /// <summary>The glow at <paramref name="r"/> px from the star.</summary>
    public double At(double r)
    {
        var near = 100 / Math.Max(r, NearestPx);
        var haze = HazePx > 0 ? Haze * Math.Pow(1 + (r * r / (HazePx * HazePx)), -1.5) : 0;
        return (Square * near * near) + (Cube * near * near * near) + haze;
    }
}

/// <summary>
/// Finds the <see cref="HaloLaw"/> of a giant and the ground it stands on, together, from everything 45 to 540 px out that is
/// no star. The ground is a surface of the fourth degree and stays in the photo: what is not round about the star is never
/// taken for its light, so a nebula beside it stays.
/// </summary>
internal sealed class RoundLight
{
    /// <summary>The ground's degree and the distance its terms are measured in.</summary>
    public const int GroundDegree = 4;

    /// <inheritdoc cref="GroundDegree"/>
    public const double GroundScalePx = 300;

    private const int CellPx = 8;
    private const int CellNeeds = 30;
    private const double FromPx = 45, ToPx = 540, FarPx = 400;

    // The laws tried, the plainest first; one with more parts has to fit that much better to be taken.
    private static readonly (bool Cube, double HazePx, double Gain)[] Laws =
    [
        (false, 0, 1), (true, 0, .99),
        (false, 60, .97), (false, 90, .97), (false, 130, .97), (false, 180, .97),
        (true, 60, .96), (true, 90, .96), (true, 130, .96), (true, 180, .96),
    ];

    private readonly int _width;
    private readonly int[] _cells;
    private readonly double[] _r;
    private readonly double[][] _ground;
    private readonly bool[] _leftOut;

    /// <param name="window">The whole window.</param>
    /// <param name="leftOut">What is a star's or has no data.</param>
    public RoundLight(GiantWindow window, bool[] leftOut)
    {
        var width = window.Side;
        _width = width;
        _leftOut = leftOut;
        var across = width / CellPx;
        var cells = new List<int>();
        for (var row = 0; row < across; row++)
        {
            for (var column = 0; column < across; column++)
            {
                var corner = (row * CellPx * width) + (column * CellPx);
                var (x, y) = MiddleOf(corner, window);
                var r = Math.Sqrt((x * x) + (y * y));
                if (r > FromPx && r < ToPx && Seen(corner) > CellNeeds)
                {
                    cells.Add(corner);
                }
            }
        }
        _cells = [.. cells];
        _r = new double[_cells.Length];
        _ground = new double[GiantMath.SurfaceTerms(GroundDegree)][];
        for (var k = 0; k < _ground.Length; k++)
        {
            _ground[k] = new double[_cells.Length];
        }
        Span<double> terms = stackalloc double[_ground.Length];
        for (var i = 0; i < _cells.Length; i++)
        {
            var (x, y) = MiddleOf(_cells[i], window);
            _r[i] = Math.Sqrt((x * x) + (y * y));
            GiantMath.Surface(x / GroundScalePx, y / GroundScalePx, GroundDegree, terms);
            for (var k = 0; k < terms.Length; k++)
            {
                _ground[k][i] = terms[k];
            }
        }
    }

    private static (double X, double Y) MiddleOf(int corner, GiantWindow window)
        => ((corner % window.Side) + ((CellPx - 1) / 2.0) - window.X, (corner / window.Side) + ((CellPx - 1) / 2.0) - window.Y);

    private int Seen(int corner)
    {
        var seen = 0;
        for (var y = 0; y < CellPx; y++)
        {
            for (var x = 0; x < CellPx; x++)
            {
                seen += _leftOut[corner + (y * _width) + x] ? 0 : 1;
            }
        }
        return seen;
    }

    /// <summary>
    /// The glow's law and the ground under it, per colour. The colours share the law's parts, each with heights of its own, because
    /// the telescope and the haze spread them alike: a haze taken out of two colours and not the third leaves its colour all over
    /// the window. No light and no ground where the window shows too little to tell the two apart.
    /// </summary>
    /// <param name="planes">The photo less what is known already (rays, reflection, spikes, small stars), per colour.</param>
    /// <param name="sigma">The sky's noise, per colour.</param>
    public (HaloLaw Law, double[] Ground)[] Fit(float[][] planes, double[] sigma)
    {
        var fits = new (HaloLaw Law, double[] Ground, double Cost)?[planes.Length][];
        Parallel.For(0, planes.Length, c => fits[c] = FitLaws(planes[c], sigma[c]));

        var best = Array.ConvertAll(planes, static _ => (Law: default(HaloLaw), Ground: new double[GiantMath.SurfaceTerms(GroundDegree)]));
        var least = double.PositiveInfinity;
        for (var law = 0; law < Laws.Length; law++)
        {
            // How much better a law fits is a share of what it leaves in each colour, so no colour outweighs the others.
            var chosen = new (HaloLaw Law, double[] Ground)[planes.Length];
            var cost = 0.0;
            for (var c = 0; c < chosen.Length; c++)
            {
                if (fits[c][law] is { } fitted)
                {
                    chosen[c] = (fitted.Law, fitted.Ground);
                    cost += Math.Log(Math.Max(fitted.Cost, double.Epsilon) / Laws[law].Gain);
                }
                else
                {
                    cost = double.PositiveInfinity;
                }
            }
            if (cost < least)
            {
                (best, least) = (chosen, cost);
            }
        }
        return best;
    }

    /// <summary>The ground alone, one colour's, where the giant's light is known and taken off.</summary>
    /// <param name="plane">The photo less that light and all else that is known.</param>
    /// <param name="sigma">The sky's noise.</param>
    public double[] FitGround(ReadOnlySpan<float> plane, double sigma)
    {
        var evenly = new double[_cells.Length];
        Array.Fill(evenly, 1 / sigma);
        return GiantMath.SolveRobust(_ground, CellMiddles(plane), evenly)?.Unknowns ?? new double[_ground.Length];
    }

    // The middle light of every cell.
    private double[] CellMiddles(ReadOnlySpan<float> plane)
    {
        var values = new double[_cells.Length];
        var cell = new float[CellPx * CellPx];
        for (var i = 0; i < values.Length; i++)
        {
            var count = 0;
            for (var y = 0; y < CellPx; y++)
            {
                for (var x = 0; x < CellPx; x++)
                {
                    var at = _cells[i] + (y * _width) + x;
                    if (!_leftOut[at])
                    {
                        cell[count++] = plane[at];
                    }
                }
            }
            values[i] = StatisticsHelper.MedianFast(cell.AsSpan(0, count));
        }
        return values;
    }

    // The cells the far ground's level is read off: all past FarPx, and the outermost where a photo cut close about the giant ends before.
    private List<int> FarCells()
    {
        const int enough = 100;
        if (_r.Length == 0)
        {
            return [];
        }
        var outermost = StatisticsHelper.NthSmallest(_r.AsSpan().ToArray(), Math.Max(_r.Length - enough, 0));
        var far = new List<int>();
        for (var i = 0; i < _r.Length; i++)
        {
            if (_r[i] > FarPx || _r[i] >= outermost)
            {
                far.Add(i);
            }
        }
        return far;
    }

    // Every law fitted to one colour; none where the window shows nothing far out or a law cannot be told from the ground.
    private (HaloLaw Law, double[] Ground, double Cost)?[] FitLaws(float[] plane, double sigma)
    {
        var values = CellMiddles(plane);

        // A cell's error: a quarter of the noise, and more where the light stands high over the far ground.
        if (FarCells() is not { Count: > 0 } far)
        {
            return new (HaloLaw Law, double[] Ground, double Cost)?[Laws.Length];
        }
        var level = GiantMath.Median(far.ConvertAll(i => values[i]));
        var inverseError = new double[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var (floor, share) = (.25 * sigma, .06 * Math.Abs(values[i] - level));
            inverseError[i] = 1 / Math.Sqrt((floor * floor) + (share * share));
        }

        // A photo cut close about the giant says too little to choose a law without the cubed part, and near a strong giant what the first
        // pass gets wrong stays: the rings and the ground under them trade light freely there. So only the laws with that part are offered;
        // where it comes out below zero it is dropped and the law fitted again, so each still holds the plainer one.
        var cutClose = !Array.Exists(_r, static r => r > FarPx);
        return Array.ConvertAll(Laws, law => cutClose && !law.Cube ? null : FitLaw(values, inverseError, law.Cube, law.HazePx));
    }

    // One law: its parts fitted with the ground, a part that comes out below zero left out and the rest fitted again.
    private (HaloLaw Law, double[] Ground, double Cost)? FitLaw(double[] values, double[] inverseError, bool cube, double hazePx)
    {
        var parts = new List<int> { 0 };
        if (cube)
        {
            parts.Add(1);
        }
        if (hazePx > 0)
        {
            parts.Add(2);
        }
        ReadOnlySpan<HaloLaw> units = [new HaloLaw(1, 0, 0, 0), new HaloLaw(0, 1, 0, 0), new HaloLaw(0, 0, 1, hazePx)];
        var light = new double[3][];
        foreach (var part in parts)
        {
            light[part] = new double[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                light[part][i] = units[part].At(_r[i]);
            }
        }
        while (true)
        {
            var columns = new double[_ground.Length + parts.Count][];
            _ground.CopyTo(columns, 0);
            for (var k = 0; k < parts.Count; k++)
            {
                columns[_ground.Length + k] = light[parts[k]];
            }
            if (GiantMath.SolveRobust(columns, values, inverseError) is not { } solved)
            {
                return null;
            }
            var below = parts.FindIndex(part => solved.Unknowns[_ground.Length + parts.IndexOf(part)] < 0);
            if (below >= 0)
            {
                parts.RemoveAt(below);
                continue;
            }
            var height = new double[3];
            for (var k = 0; k < parts.Count; k++)
            {
                height[parts[k]] = solved.Unknowns[_ground.Length + k];
            }
            var cost = 0.0;
            foreach (var misfit in solved.Misfit)
            {
                cost += Math.Min(misfit, 4.5);
            }
            return (new HaloLaw(height[0], height[1], height[2], height[2] > 0 ? hazePx : 0), solved.Unknowns[.._ground.Length], cost / values.Length);
        }
    }
}
