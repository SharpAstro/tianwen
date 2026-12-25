using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Dataset;

namespace TianWen.AI.Imaging;

public static partial class TrainingDataCheck
{
    /// <summary>How many times the reference's a set's light, its share of heavy draws and its glow round bright cores may be.</summary>
    /// <remarks>
    /// Measured on every cell of the exports on disk, the shipped model's being the reference (its light 0.0204, heavy draws 6.0 %, glow
    /// 0.0090). Three others whose models kept their nebulae read 0.97 to 1.00, 0.95 to 0.97 and 0.96 to 0.98 times it. R25's, whose models
    /// ate Orion and the Helix, reads 1.48, 1.95 and 2.44, and R18's, the first with <c>--burnt-core-star</c>, 1.22, 1.63 and 1.76. With
    /// its giants cut down R25's reads 1.10, 0.78 and 1.18 and its model is nearly clean (one seed). So a fifth over is let through and no more.
    /// Every cell is read and never a sample: a few tiles carry these numbers, and 220 of 757 cells read the reference's glow as 0.0054.
    /// </remarks>
    public const double Limit = 1.2;

    /// <summary>The least light the draws without a giant may ask for, times the reference's: under it stars are missing from the inputs, and the
    /// model learns to leave them.</summary>
    /// <remarks>
    /// Of the draws without a giant (<see cref="Measures.OrdinaryLight"/>), because the few that one fills carry 30 % of the shipped model's light and
    /// say nothing of the other stars (#2953). The rounds since R25 put another draw of the same place where one asks for more than
    /// <see cref="HeavyDraw"/>. R27b's data asks for 0.77 times the light in all and for as much as the shipped model's without the giants, and its
    /// four models leave fewer faint stars behind than the shipped one. The upper bound is <see cref="MostOrdinaryLight"/>.
    /// </remarks>
    public const double LeastLight = 0.8;

    /// <summary>The most light the draws without a giant may ask for, times the reference's.</summary>
    /// <remarks>
    /// The bound over all draws does not hold the other stars where a round leaves the giants out: with the shipped model's 0.0203 in all and 0.0152
    /// without them, such data passed it with its other stars asking 1.6 times as much (#2953). Wider than <see cref="Limit"/>, because R25's data
    /// with its giants taken out reads 1.30 here and its model is nearly clean. That is the most any set that trained well reads; no set is known
    /// that failed on this number alone, so where between 1.30 and 1.6 the bound lies is a judgement.
    /// </remarks>
    public const double MostOrdinaryLight = 1.4;

    /// <summary>Under this many times the reference's share of heavy draws the check says so. It does not stop the training: giants are taken out by
    /// measurement before the model (<c>GiantStarRemoval</c>), and a round may leave them out on purpose.</summary>
    public const double FewGiants = 0.5;

    /// <summary>How many more of the bright stars than the reference's may have a hole, or a spot, in the answer under them: a share.</summary>
    public const double OffAnswerMargin = 0.05;

    /// <summary>How far from the reference's the middle star's answer may lie, in the spread of the answer round it. The drawn stars' exports
    /// read -0.05 to -0.02, the real photos' answers, known to be dug, -0.16.</summary>
    public const double UnderStarsMargin = 0.05;

    /// <summary>How far under the reference's the share of draws with star catalogue planes may fall.</summary>
    public const double CatalogueMargin = 0.05;

    /// <summary>A session with under this share of the cells it has in the reference has lost rows.</summary>
    public const double CellShare = 0.5;

    /// <summary>One line of the check: what was looked at, whether it stops the training, and what it says in plain words.</summary>
    public sealed record Finding(string What, bool Fails, string Words);

    /// <summary>What the two sets are held to beside their tiles.</summary>
    /// <param name="Sessions">The session list the data was made for; empty where none was given.</param>
    /// <param name="HeldOut">Sessions that must not be trained on (a bake's test split, or the scores' guards); empty where none was given.</param>
    /// <param name="Stacks">Stacks the data was cut from, each with its <see cref="PixelPatternGrain"/> and its <see cref="PixelStripes"/>.</param>
    /// <param name="Options">The data's degrade options, and <paramref name="ReferenceOptions"/> the reference's; null where not known.</param>
    public sealed record Around(
        ImmutableArray<string> Sessions, ImmutableArray<string> HeldOut, ImmutableArray<(string Name, double Grain, PixelStripes.Reading Stripes)> Stacks,
        ImmutableDictionary<string, string>? Options, ImmutableDictionary<string, string>? ReferenceOptions)
    {
        public static Around Nothing { get; } = new([], [], [], null, null);
    }

    /// <summary>Holds <paramref name="data"/> against <paramref name="reference"/>, the data of a model known to be good. The data may be
    /// trained on when no finding <see cref="Finding.Fails"/>.</summary>
    public static ImmutableArray<Finding> Judge(Measures data, Measures reference, Around around)
    {
        var findings = ImmutableArray.CreateBuilder<Finding>();
        void Say(string what, bool fails, FormattableString words) => findings.Add(new Finding(what, fails, FormattableString.Invariant(words)));

        Say("tiles", data.Broken > 0, data.Broken > 0
            ? (FormattableString)$"{data.Broken} tiles cannot be used. The first: {data.FirstBroken}."
            : $"all {data.Cells + data.Draws} can be used.");
        AddRows(data, reference, around, Say);

        var light = data.Light / reference.Light;
        Say("light to take", !(light <= Limit),
            $"a tile asks for {data.Light:F4} of light on average, {light:F2} times the reference's {reference.Light:F4} (at most {Limit:F2} times).{(light <= Limit ? "" : " The model is taught to take too much." + Most(data, static s => s.Light))}");
        var ordinary = data.OrdinaryLight / reference.OrdinaryLight;
        var tooMuch = ordinary > MostOrdinaryLight;
        Say("stars without the giants", !(ordinary >= LeastLight) || tooMuch,
            $"a tile that no giant fills asks for {data.OrdinaryLight:F4} of light on average, {ordinary:F2} times the reference's {reference.OrdinaryLight:F4} ({LeastLight:F2} to {MostOrdinaryLight:F2} times).{(tooMuch ? " The model is taught to take too much." : ordinary >= LeastLight ? "" : " Stars are missing from the inputs: the model is taught to leave them.")}");
        var heavy = data.HeavyShare / Math.Max(reference.HeavyShare, 0.01);
        Say("giants", !(heavy <= Limit),
            $"{data.HeavyShare:P1} of the tiles ask for more than {HeavyDraw} of light, against the reference's {reference.HeavyShare:P1} (at most {Limit:F2} times).{(heavy < FewGiants && reference.HeavyShare > 0.01 ? " Far fewer: right where they were left out on purpose, and then the model has to be run behind the giant step." : heavy <= Limit ? "" : " A few tile-filling stars will outweigh all the others in the loss.")}");

        if (data.CoreDraws == 0)
        {
            Say("glow round bright cores", reference.CoreDraws > 0, reference.CoreDraws > 0
                ? (FormattableString)$"no answer keeps a bright core; {reference.CoreDraws} of the reference's tiles do. The model never sees one it must leave alone."
                : $"no answer keeps a bright core, and none of the reference's does.");
        }
        else
        {
            // Over a reference that asks for next to none, a step of fp16 is no finding.
            var most = reference.CoreDraws > 0 ? Math.Max(Limit * reference.CoreGlow, reference.CoreGlow + 0.001) : double.NaN;
            Say("glow round bright cores", data.CoreGlow > most,
                $"round a bright core the answer keeps, a tile asks for {data.CoreGlow:F4} of light to be taken, against the reference's {reference.CoreGlow:F4} (at most {most:F4}; {data.CoreDraws} tiles).{(data.CoreGlow > most ? " The model is taught to eat the glow round a nebula's or a galaxy's bright core." + Most(data, static s => s.CoreGlow) : "")}");
        }

        AddUnderStars("holes in the answers", data.DugShare, reference.DugShare, -1, "The answers are dug where stars stood: the model is taught to dig.", data, reference, Say);
        AddUnderStars("spots in the answers", data.SpotShare, reference.SpotShare, 1, "The answers keep light where stars stood: the model is taught to leave spots.", data, reference, Say);

        if (!double.IsNaN(reference.CatalogueShare))
        {
            var fails = !(data.CatalogueShare >= reference.CatalogueShare - CatalogueMargin);
            Say("star catalogue", fails,
                $"{(double.IsNaN(data.CatalogueShare) ? 0 : data.CatalogueShare):P0} of the tiles come with the catalogue's stars, against the reference's {reference.CatalogueShare:P0}.{(fails ? " Too many are blank, so the model learns to do without it." : "")}");
        }
        AddGrain(data, around, Say);
        AddStripes(data, around, Say);
        AddOptions(around, Say);
        return findings.ToImmutable();
    }

    private delegate void Sayer(string what, bool fails, FormattableString words);

    private static void AddRows(Measures data, Measures reference, Around around, Sayer say)
    {
        var held = data.Sessions.Select(static s => s.SessionId).ToHashSet(StringComparer.Ordinal);
        if (around.Sessions.Length > 0)
        {
            var missing = around.Sessions.Where(s => !held.Contains(s)).ToList();
            var extra = held.Except(around.Sessions, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            say("sessions", missing.Count + extra.Count > 0, missing.Count + extra.Count > 0
                ? (FormattableString)$"{missing.Count} of the {around.Sessions.Length} listed sessions have no tile{Named(missing)}; {extra.Count} are there unlisted{Named(extra)}."
                : $"all {around.Sessions.Length} listed sessions have tiles, and no other does.");
        }
        var cells = reference.Sessions.ToDictionary(static s => s.SessionId, static s => s.Cells, StringComparer.Ordinal);
        var thin = data.Sessions.Where(s => cells.TryGetValue(s.SessionId, out var n) && s.Cells < CellShare * n)
            .Select(s => FormattableString.Invariant($"{s.SessionId} ({s.Cells} of {cells[s.SessionId]})")).ToList();
        say("cells", thin.Count > 0 || data.ShortCells > 0, thin.Count > 0 || data.ShortCells > 0
            ? (FormattableString)$"{data.ShortCells} cells have fewer inputs than the others, and {thin.Count} sessions under half the cells they have in the reference{Named(thin)}."
            : $"{data.Cells} cells, every one with all its inputs.");
        if (around.HeldOut.Length > 0)
        {
            var groups = around.HeldOut.Select(DatasetSplitWriter.GroupIdOf).ToHashSet(StringComparer.Ordinal);
            var inReference = cells.Keys.Select(DatasetSplitWriter.GroupIdOf).ToHashSet(StringComparer.Ordinal);
            var used = held.Where(s => groups.Contains(DatasetSplitWriter.GroupIdOf(s))).Order(StringComparer.Ordinal).ToList();
            var fresh = used.Where(s => !inReference.Contains(DatasetSplitWriter.GroupIdOf(s))).ToList();
            say("held-out sessions", fresh.Count > 0, used.Count == 0 ? $"none is trained on."
                : fresh.Count > 0 ? (FormattableString)$"{fresh.Count} sessions the model is to be judged on are in its training data{Named(fresh)}. Their scores would mean nothing."
                : $"{used.Count} are trained on, as the reference's already were{Named(used)}. Their scores say how well it remembers, not how well it does.");
        }
    }

    private static void AddUnderStars(string what, double share, double of, int side, string taught, Measures data, Measures reference, Sayer say)
    {
        if (data.Stars == 0 || reference.Stars == 0)
        {
            // No star to take where the reference has some is data that teaches nothing, not data with no hole in it.
            var none = data.Stars == 0 && reference.Stars > 0;
            say(what, none, $"not read: {data.Stars} bright stars to take here, {reference.Stars} in the reference.{(none ? " The model is shown no bright star to take." : "")}");
            return;
        }
        var fails = share > of + OffAnswerMargin || side * (data.UnderStars - reference.UnderStars) > UnderStarsMargin;
        say(what, fails,
            $"under {share:P1} of {data.Stars} bright stars, against the reference's {of:P1} (at most {of + OffAnswerMargin:P1}); the middle star's answer is {data.UnderStars:+0.00;-0.00} off its surroundings, against {reference.UnderStars:+0.00;-0.00}.{(fails ? " " + taught : "")}");
    }

    private static void AddGrain(Measures data, Around around, Sayer say)
    {
        var grids = data.Sessions.Where(static s => s.Grain >= PixelPatternGrain.Bar).Select(static s => (Name: s.SessionId, s.Grain))
            .Concat(around.Stacks.Where(static m => m.Grain >= PixelPatternGrain.Bar).Select(static m => (Name: "the stack " + m.Name, m.Grain)))
            .Select(static g => FormattableString.Invariant($"{g.Name} ({g.Grain:F2})")).ToList();
        say("grain", grids.Count > 0, grids.Count > 0
            ? (FormattableString)$"{grids.Count} repeat every second pixel, the sensor's colour grid showing through{Named(grids)}. Real sky does not."
            : $"no tile's{(around.Stacks.Length > 0 ? FormattableString.Invariant($" nor any of {around.Stacks.Length} stacks'") : "")} repeats every second pixel.");
    }

    private static void AddStripes(Measures data, Around around, Sayer say)
    {
        var striped = data.Sessions.Where(static s => s.Stripes.IsStriped).Select(static s => (Name: s.SessionId, s.Stripes))
            .Concat(around.Stacks.Where(static m => m.Stripes.IsStriped).Select(static m => (Name: "the stack " + m.Name, m.Stripes)))
            .Select(static s => $"{s.Name}, {s.Stripes}").ToList();
        say("stripes", striped.Count > 0, striped.Count > 0
            ? (FormattableString)$"{striped.Count} have every second row, column or field of pixels at another level{Named(striped)}. Stack them again (dataset build --rebuild-session)."
            : $"no answer{(around.Stacks.Length > 0 ? FormattableString.Invariant($" nor any of {around.Stacks.Length} stacks") : "")} has every second row, column or field of pixels at another level.");
    }

    private static void AddOptions(Around around, Sayer say)
    {
        if (around.Options is not { } mine || around.ReferenceOptions is not { } theirs)
        {
            say("options", false, $"not compared: the command of {(around.Options is null ? "this data" : "the reference")} is not known (give it).");
            return;
        }
        var changed = mine.Keys.Union(theirs.Keys).Order(StringComparer.Ordinal).Where(k => mine.GetValueOrDefault(k) != theirs.GetValueOrDefault(k))
            .Select(k => !theirs.ContainsKey(k) ? $"{k} {mine[k]} (new)".Replace("  ", " ", StringComparison.Ordinal)
                : !mine.ContainsKey(k) ? $"{k} {theirs[k]} (gone)".Replace("  ", " ", StringComparison.Ordinal)
                : $"{k} {mine[k]} (was {theirs[k]})").ToList();
        // Stated, never judged: a round changes options on purpose. What it must not do is change more than it says (R25 changed eleven).
        say("options", false, changed.Count == 0 ? $"the same as the reference's."
            : (FormattableString)$"{changed.Count} differ from the reference's: {string.Join("; ", changed)}.");
    }

    private static string Named(List<string> names) =>
        names.Count == 0 ? "" : ": " + string.Join(", ", names.Take(5)) + (names.Count > 5 ? string.Create(CultureInfo.InvariantCulture, $" and {names.Count - 5} more") : "");

    private static string Most(Measures data, Func<SessionMeasures, double> of) =>
        " Most in " + string.Join(", ", data.Sessions.Where(s => double.IsFinite(of(s))).OrderByDescending(of).Take(3)
            .Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.SessionId} ({of(s):F4})"))) + ".";

    // Where the data is read from and written to, and how the work was shared out: not what is drawn.
    internal static readonly ImmutableHashSet<string> NotTheRecipe =
        ["--bake", "--plates", "--out", "-o", "--session", "--sessions", "--force", "--cells-at-once", "--psf-store", "--keep-nuclei", "--extra-cells",
            "--measure-shape", "--measure-injection", "--measure-zero-point", "--catalogue"];

    /// <summary>
    /// The options of the degrade commands in <paramref name="path"/> by name, each with its values: a text file of one command
    /// line, or a file of JSON lists of arguments (one, or one a line, as the degrade verb leaves in its export). What says only where the data
    /// lives is left out, but whether star catalogue planes were drawn at all is kept.
    /// </summary>
    /// <exception cref="InvalidDataException">Two commands in the file differ in their options, so the data is two recipes mixed.</exception>
    public static ImmutableDictionary<string, string> ReadOptions(string path)
    {
        ImmutableDictionary<string, string>? first = null;
        foreach (var arguments in Commands(File.ReadAllText(path)))
        {
            var options = OptionsOf(arguments);
            if (first is not null && (options.Count != first.Count || options.Any(o => first.GetValueOrDefault(o.Key) != o.Value)))
            {
                var which = options.Keys.Union(first.Keys).Where(k => options.GetValueOrDefault(k) != first.GetValueOrDefault(k)).Order(StringComparer.Ordinal);
                throw new InvalidDataException($"{path} holds commands with different options ({string.Join(", ", which)}): this data is two recipes mixed");
            }
            first ??= options;
        }
        return first ?? throw new InvalidDataException($"{path} holds no command");
    }

    private static IEnumerable<ImmutableArray<string>> Commands(string text)
    {
        text = text.Trim();
        if (!text.StartsWith('['))
        {
            if (text.Length > 0)
            {
                yield return SplitLine(text);
            }
            yield break;
        }
        // One list over many lines, or a list a line: a list is read to its end either way.
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        for (var at = 0; at < bytes.Length;)
        {
            using var list = NextList(bytes, ref at);
            while (at < bytes.Length && char.IsWhiteSpace((char)bytes[at]))
            {
                at++;
            }
            yield return [.. list.RootElement.EnumerateArray().Select(static a => a.GetString() ?? "")];
        }
    }

    private static JsonDocument NextList(byte[] bytes, ref int at)
    {
        var reader = new Utf8JsonReader(bytes.AsSpan(at));
        try
        {
            var list = JsonDocument.ParseValue(ref reader);
            at += (int)reader.BytesConsumed;
            return list;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"a command's list of arguments cannot be read: {ex.Message}", ex);
        }
    }

    private static ImmutableArray<string> SplitLine(string line)
    {
        var parts = ImmutableArray.CreateBuilder<string>();
        var part = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in line)
        {
            if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (part.Length > 0)
                {
                    parts.Add(part.ToString());
                    part.Clear();
                }
            }
            else
            {
                part.Append(ch);
            }
        }
        if (part.Length > 0)
        {
            parts.Add(part.ToString());
        }
        return parts.ToImmutable();
    }

    private static ImmutableDictionary<string, string> OptionsOf(ImmutableArray<string> arguments)
    {
        var options = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        string? name = null;
        foreach (var argument in arguments)
        {
            if (argument.StartsWith('-') && !double.TryParse(argument.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                name = argument;
                options.TryAdd(name, "");
            }
            else if (name is not null)
            {
                options[name] = options[name].Length == 0 ? argument : options[name] + " " + argument;
            }
        }
        foreach (var key in NotTheRecipe.Where(options.ContainsKey))
        {
            if (key == "--catalogue")
            {
                options[key] = "";
            }
            else
            {
                options.Remove(key);
            }
        }
        return options.ToImmutable();
    }
}
