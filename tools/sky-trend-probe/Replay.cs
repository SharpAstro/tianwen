using System.Globalization;
using System.Text;
using TianWen.Lib.Astrometry;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Grading;
using TianWen.Lib.Imaging.Stacking;

namespace SkyTrendProbe;

/// <summary>
/// Reads the <c>frames.csv</c> of an earlier run back as graded frames, so a changed rule is judged on every recorded night in seconds and with the frames
/// themselves gone. What the table does not hold is not judged: the sky's fitted surface (the expected sky), and the score is the star count.
/// </summary>
public static class Replay
{
    public static IReadOnlyList<Graded> Read(string csv)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(csv))) ?? csv;
        var lines = File.ReadAllLines(csv);
        var columns = Fields(lines[0]).Select((name, at) => (name, at)).ToDictionary(c => c.name, c => c.at, StringComparer.Ordinal);
        List<Graded> frames = [];
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var fields = Fields(line);
            string Text(string column) => fields[columns[column]];
            double Number(string column) => double.TryParse(Text(column), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;

            // "filter|object|30000ms|bin1|3008x3008": read from the end, where no name can hold the separator.
            var group = Text("group").Split('|');
            if (group.Length < 5 || group[^1].Split('x') is not [var width, var height])
            {
                continue;
            }
            var bin = int.Parse(group[^2].AsSpan(3), CultureInfo.InvariantCulture);
            var key = new LightGradeKey(int.Parse(width, CultureInfo.InvariantCulture), int.Parse(height, CultureInfo.InvariantCulture), SensorType.Monochrome,
                string.Join('|', group[..^4]), group[^4], long.Parse(group[^3].AsSpan(0, group[^3].Length - 2), CultureInfo.InvariantCulture), bin);
            var taken = DateTimeOffset.Parse(Text("date_obs"), CultureInfo.InvariantCulture);
            var (lat, lon) = (Number("lat"), Number("lon"));
            var meta = new ImageMeta("", taken, TimeSpan.FromSeconds(Number("exposure_s")), FrameType.Light, "", float.NaN, float.NaN, 0, 0, Filter.None, bin, bin,
                float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, (float)lat, (float)lon);
            var stars = (int)Number("stars");
            var astro = new SkyAstro(Number("sun_alt_deg"), Number("moon_alt_deg"), Number("moon_illum"), Number("moon_sep_deg"), Number("obj_alt_deg"), lat, lon, Text("site_source"));
            var grade = new LightGrade(key, new FrameMetrics(2f, 2f, 0.1f, stars), stars, (float)Number("patchiness"),
                double.IsFinite(lat) && double.IsFinite(lon) ? SolarAltitude.Twilight(taken, lat, lon) : null,
                (float)Number("sky"), LightGrading.NightOf(meta), taken, Text("rig"), lat, lon, Covariates: CovariatesOf(astro));
            frames.Add(new Graded(folder, Path.Combine(folder, Text("file")), Text("series"), Text("group"), Text("rig"), meta, grade, grade, (float)Number("flux50_median"), astro));
        }
        return frames;
    }

    /// <summary>Where a frame pointed and what the Moon did, as far as a table holds it.</summary>
    public static SkyCovariates CovariatesOf(SkyAstro astro)
        => new(double.NaN, double.NaN, double.NaN, astro.ObjAltDeg, double.NaN, double.NaN, false, double.NaN,
            astro.MoonAltDeg, astro.MoonIllum, astro.MoonSepDeg, double.NaN, double.NaN, double.NaN);

    /// <summary>The same frame saying nothing of where it pointed, so nothing of its sky is read as moonlight: the rule as it was before 2026-12-22.</summary>
    public static Graded WithoutTheMoon(Graded g) => g with
    {
        Viewer = g.Viewer is { } v ? v with { Covariates = default } : null,
        Live = g.Live is { } l ? l with { Covariates = default } : null,
    };

    /// <summary>One line per table: how many frames each measure called, without the Moon and with it.</summary>
    public static string Compare(string name, IReadOnlyList<FrameRow> before, IReadOnlyList<FrameRow> now)
    {
        string Both(Func<FrameRow, bool> called) => $"{before.Count(called)} / {now.Count(called)}";
        int GivenUp(IReadOnlyList<FrameRow> rows) => SkyTrendAnalysis.SeriesOf(rows).Sum(s => SkyTrendAnalysis.ReplayLive(s).Spells.Count(sp => sp.PassedTimeout));
        var moonUp = now.Count(r => r.MoonAltDeg > 0);
        return $"| {name} | {now.Count} | {moonUp} | {now.Count(r => r.MarkedCloud)} | {Both(r => r.VerdictCloud)} | {Both(r => r.VerdictCloud && r.MarkedCloud)} | {Both(r => r.TermNight)} | {Both(r => r.SkyRising)} | {Both(r => r.LiveCloud)} | {GivenUp(before)} / {GivenUp(now)} |";
    }

    public const string CompareHeader =
        "| table | frames | Moon up | marked cloud | called cloud, before / now | of them marked | too bright a sky | sky rising | called live | given up live |\n|---|---|---|---|---|---|---|---|---|---|";

    /// <summary>The fields of one CSV line, as <see cref="Report"/> writes them: a field with a comma or a quote is quoted, a quote in it doubled.</summary>
    public static List<string> Fields(string line)
    {
        List<string> fields = [];
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted && c == '"' && i + 1 < line.Length && line[i + 1] == '"')
            {
                field.Append('"');
                i++;
            }
            else if (c == '"')
            {
                quoted = !quoted;
            }
            else if (c == ',' && !quoted)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(c);
            }
        }
        fields.Add(field.ToString());
        return fields;
    }
}
