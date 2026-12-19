using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// One field of a scored arm's <c>row.txt</c> (<c>Tar dark flat  78.2 left  21.3 core +0.25/+0.36/+0.54</c>), split
/// into its words and its numbers so arms can be lined up and sorted: <see cref="Label"/> is the words with a dot
/// where a number stood between them (<c>Tar dark flat · left · core</c>), <see cref="Values"/> the numbers likewise
/// (<c>78.2 · 21.3 · +0.25/+0.36/+0.54</c>), <see cref="SortValue"/> the first of them, and <see cref="Text"/> the field
/// as written.
/// </summary>
public sealed record ArmRowField(string Label, string Values, double? SortValue, string Text);

/// <summary>A scored arm's <c>row.txt</c>: its tag (the first field) and its fields.</summary>
public sealed record ArmRow(string Tag, ImmutableArray<ArmRowField> Fields);

/// <summary>One leaf of a <c>score.json</c>, named by its path with dots (<c>tarantula.glow.G.median</c>, an array's items
/// by their index): its number when it is one, and its text.</summary>
public readonly record struct ArmScoreLeaf(string Name, double? Number, string Text);

/// <summary>
/// Reads what <c>training/star-removal/score_whole.py</c> leaves in a tag's folder: <c>row.txt</c>, the one line the plan's
/// tables quote (its fields are explained in <c>training/README.md</c>, "What a row says"), and <c>score.json</c>, the
/// parsed numbers.
/// </summary>
public static partial class ArmScores
{
    private const string Separator = " · ";

    // A number as a row prints one: signed, decimal, a percent sign, or several joined by slashes (one per channel); a lone
    // dash is a value the check could not give. "1.5-3" (a radius range) and "BP17-19" are words.
    [GeneratedRegex(@"^(?:-|[-+]?(?:\d+(?:\.\d+)?|\.\d+)%?(?:/[-+]?(?:\d+(?:\.\d+)?|\.\d+)%?)*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberToken();

    /// <summary>The fields of one <c>row.txt</c> line (pipe-separated, the first the tag).</summary>
    public static ArmRow ParseRow(string line)
    {
        var parts = line.Split('|');
        var fields = ImmutableArray.CreateBuilder<ArmRowField>(Math.Max(0, parts.Length - 1));
        for (var i = 1; i < parts.Length; i++)
        {
            var text = parts[i].Trim();
            if (text.Length > 0)
            {
                fields.Add(ParseField(text));
            }
        }
        return new ArmRow(parts[0].Trim(), fields.ToImmutable());
    }

    private static ArmRowField ParseField(string text)
    {
        var labels = new List<string>();
        var values = new List<string>();
        var words = new List<string>();
        double? sort = null;
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "%" && values.Count > 0 && words.Count == 0)
            {
                values[^1] += " %";
            }
            else if (NumberToken().IsMatch(token))
            {
                if (words.Count > 0 || labels.Count == 0)
                {
                    labels.Add(string.Join(' ', words));
                    words.Clear();
                    values.Add(token);
                }
                else
                {
                    values[^1] += " " + token;
                }
                if (sort is null && FirstNumber(token) is { } number)
                {
                    sort = number;
                }
            }
            else
            {
                words.Add(token);
            }
        }
        if (words.Count > 0)
        {
            labels.Add(string.Join(' ', words));
        }
        return new ArmRowField(string.Join(Separator, labels.Where(l => l.Length > 0)), string.Join(Separator, values), sort, text);
    }

    private static double? FirstNumber(string token)
    {
        var first = token.Split('/')[0].TrimEnd('%');
        return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Every leaf of a <c>score.json</c>, in document order.</summary>
    public static ImmutableArray<ArmScoreLeaf> Flatten(JsonElement root)
    {
        var leaves = ImmutableArray.CreateBuilder<ArmScoreLeaf>();
        Walk(root, "", leaves);
        return leaves.ToImmutable();
    }

    private static void Walk(JsonElement element, string name, ImmutableArray<ArmScoreLeaf>.Builder leaves)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Walk(property.Value, name.Length == 0 ? property.Name : name + "." + property.Name, leaves);
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, name + "." + index.ToString(CultureInfo.InvariantCulture), leaves);
                    index++;
                }
                break;
            case JsonValueKind.Number:
                leaves.Add(new ArmScoreLeaf(name, element.GetDouble(), element.GetRawText()));
                break;
            case JsonValueKind.String:
                leaves.Add(new ArmScoreLeaf(name, null, element.GetString() ?? ""));
                break;
            case JsonValueKind.True or JsonValueKind.False:
                leaves.Add(new ArmScoreLeaf(name, null, element.ValueKind == JsonValueKind.True ? "true" : "false"));
                break;
            default:
                leaves.Add(new ArmScoreLeaf(name, null, ""));
                break;
        }
    }

    /// <summary>The name an arm is known by in each of its folders: <c>w-r25f_s0</c> (score_whole's tag) and
    /// <c>score-r25f_s0</c> (the arm step's reports) are both <c>r25f_s0</c>.</summary>
    public static string ArmName(string folderOrTag)
        => folderOrTag.StartsWith("score-", StringComparison.Ordinal) ? folderOrTag["score-".Length..]
            : folderOrTag.StartsWith("w-", StringComparison.Ordinal) ? folderOrTag["w-".Length..]
            : folderOrTag;
}
