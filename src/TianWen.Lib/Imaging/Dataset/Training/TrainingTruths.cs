using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// What a training source's truth is made of: the question a reviewer asks first of any tile, since a truth on its own
/// cannot be judged (owner, 2026-12-21: "its hard to tell which tiles are synthetic and which are not").
/// </summary>
public enum TruthSky
{
    /// <summary>Its own files do not say (a cache records no background).</summary>
    NotRecorded,

    /// <summary>The truth is the stacked photo itself: a bake, or a noise or blur export whose target is the master.</summary>
    Photo,

    /// <summary>Real sky with its stars taken out: our starless plate of the photo (<c>--background plate</c>, <c>repaired</c>,
    /// <c>real</c>).</summary>
    StarlessPlate,

    /// <summary>A sky the exporter made (<c>--background synthetic</c>).</summary>
    SyntheticSky,
}

/// <summary>What a source's draws (or subs) are against its truth.</summary>
public enum DrawKind
{
    /// <summary>Its own files do not say.</summary>
    NotRecorded,

    /// <summary>Stars the exporter drew onto the truth: synthetic.</summary>
    DrawnStars,

    /// <summary>The photo's own cell, its real stars and all (<c>--background real</c>, real pairs).</summary>
    RealStars,

    /// <summary>The truth with drawn noise (<c>--mode noise</c>).</summary>
    Noise,

    /// <summary>The truth blurred by a drawn PSF, then noised (<c>--mode blur</c>).</summary>
    Blur,

    /// <summary>Real frames of the night: a bake's subs.</summary>
    RealSubs,
}

/// <summary>A source's truth and draws, and the plain words a page labels them with.</summary>
public readonly record struct TruthFinding(TruthSky Sky, DrawKind Draws)
{
    /// <summary>Nothing recorded.</summary>
    public static TruthFinding NotRecorded => new(TruthSky.NotRecorded, DrawKind.NotRecorded);

    /// <summary>Whether the truth is real sky (the photo, or the photo less its stars).</summary>
    public bool IsReal => Sky is TruthSky.Photo or TruthSky.StarlessPlate;

    /// <summary>The truth in words: "photo (stacked master)", "starless plate of the photo", "synthetic sky" or "not recorded".</summary>
    public string SkyWords => Sky switch
    {
        TruthSky.Photo => "photo (stacked master)",
        TruthSky.StarlessPlate => "starless plate of the photo",
        TruthSky.SyntheticSky => "synthetic sky",
        _ => "not recorded",
    };

    /// <summary>
    /// The truth's badge, a word or two a page sets beside its picture (<see cref="TruthLabel"/> says the rest): "real" for the
    /// photo, "real sky" for our starless plate of the photo (real sky with its stars taken out, never synthetic: the review
    /// design's first draft called it so), "synthetic" for a sky the exporter made, "not recorded" where its files do not say.
    /// </summary>
    public string SkyBadge => Sky switch
    {
        TruthSky.Photo => "real",
        TruthSky.StarlessPlate => "real sky",
        TruthSky.SyntheticSky => "synthetic",
        _ => "not recorded",
    };

    /// <summary>Whether the truth's badge is the synthetic kind (a page colours it so).</summary>
    public bool SkyIsSynthetic => Sky == TruthSky.SyntheticSky;

    /// <summary>The draws' badge: "synthetic" for anything the exporter drew, "real" for the photo's own stars or a night's subs,
    /// "not recorded" where its files do not say.</summary>
    public string DrawBadge => Draws switch
    {
        DrawKind.DrawnStars or DrawKind.Noise or DrawKind.Blur => "synthetic",
        DrawKind.RealStars or DrawKind.RealSubs => "real",
        _ => "not recorded",
    };

    /// <summary>A truth frame's label: "truth: starless plate of the photo", or "truth" where nothing is recorded.</summary>
    public string TruthLabel => Sky == TruthSky.NotRecorded ? "truth" : $"truth: {SkyWords}";

    /// <summary>A draw's label, 1-based: "draw 1: drawn stars on the truth (synthetic)" and so on.</summary>
    public string DrawLabel(int oneBased) => Draws switch
    {
        DrawKind.DrawnStars => $"draw {oneBased}: drawn stars on the truth (synthetic)",
        DrawKind.RealStars => $"draw {oneBased}: the photo's own stars (real)",
        DrawKind.Noise => $"draw {oneBased}: drawn noise on the truth (synthetic)",
        DrawKind.Blur => $"draw {oneBased}: drawn blur and noise on the truth (synthetic)",
        DrawKind.RealSubs => $"sub {oneBased} (real frame)",
        _ => $"draw {oneBased}",
    };
}

/// <summary>Reading what a source's own files say its truth is.</summary>
public static class TrainingTruths
{
    /// <summary>The file an export appends its <c>tianwen dataset degrade</c> command line to, one JSON array a run.</summary>
    public const string DegradeCommandsFileName = "degrade-commands.jsonl";

    /// <summary>The folder a bake keeps one stacked master per session in.</summary>
    public const string SessionMastersDirectoryName = "session-masters";

    /// <summary>
    /// A session id as a file stem: each of <c>/ \ | : * ? " &lt; &gt;</c> becomes <c>_</c>. The one rule behind every
    /// session's file name (a bake's session master, an export's tile folder).
    /// </summary>
    public static string SessionStem(string sessionId)
    {
        var buf = sessionId.ToCharArray();
        for (var i = 0; i < buf.Length; i++)
        {
            if (buf[i] is '/' or '\\' or '|' or ':' or '*' or '?' or '"' or '<' or '>')
            {
                buf[i] = '_';
            }
        }
        return new string(buf);
    }

    /// <summary>
    /// A session's object in words, from its id (<c>camera/filter/Object-Name/date|camera|target|filter</c>) or from its folder
    /// name (<see cref="SessionStem"/>, every <c>/</c> and <c>|</c> made <c>_</c>), its dashes read as spaces: the third part of
    /// the path when the date comes after it (the archive's layout), the first when the path is shorter (<c>Vela SNR/2024-02-03</c>,
    /// <c>Vela SNR/Vela SNR P6 120s/2024-02-10</c>, <c>Eta Car SII NB/2024-03-02</c>). The date anchors it, so an underscore in
    /// a camera, target or filter after the date moves nothing. An id with no date in its path is named by its target (the
    /// third field), else by its third part. The target is the capture's own OBJECT card ("M83 OSC 135mm ASI533mc", a camera
    /// serial on one QSI), so the archive's folder name comes first: on the three full exports of 2026-09 and 2026-10 this
    /// gives 64 to 65 objects over about 200 folders and no date, camera or serial.
    /// </summary>
    public static string SessionObject(string sessionOrStem)
    {
        var fields = sessionOrStem.Split('|');
        var parts = fields.Length > 1 || fields[0].Contains('/') ? fields[0].Split('/') : sessionOrStem.Split('_');
        var dateAt = Array.FindIndex(parts, p => DateOnly.TryParseExact(p, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        if (dateAt >= 1)
        {
            return parts[dateAt >= 3 ? 2 : 0].Replace('-', ' ');
        }
        if (fields.Length >= 3)
        {
            return fields[2];
        }
        return (parts.Length >= 3 ? parts[2] : sessionOrStem).Replace('-', ' ');
    }

    /// <summary>Where a bake keeps a session's stacked master.</summary>
    public static string SessionMasterPath(string bakeRoot, string sessionId)
        => Path.Combine(bakeRoot, SessionMastersDirectoryName, SessionStem(sessionId) + ".fits");

    /// <summary>
    /// What one <see cref="DegradeCommandsFileName"/> line (a JSON array of the command's arguments) says: its <c>--mode</c>
    /// (noise when absent, the CLI's default) and, for stars, its <c>--background</c> (plate when absent). A line that is not
    /// such an array, or names a mode or background this does not know, records nothing.
    /// </summary>
    public static TruthFinding FromDegradeCommandLine(ReadOnlySpan<byte> jsonLine)
    {
        if (OptionsOf(jsonLine) is not { } options)
        {
            return TruthFinding.NotRecorded;
        }
        return (options.Mode?.ToLowerInvariant() ?? "noise") switch
        {
            "noise" => new TruthFinding(TruthSky.Photo, DrawKind.Noise),
            "blur" => new TruthFinding(TruthSky.Photo, DrawKind.Blur),
            "stars" => (options.Background ?? "plate") switch
            {
                "plate" or "repaired" => new TruthFinding(TruthSky.StarlessPlate, DrawKind.DrawnStars),
                "real" => new TruthFinding(TruthSky.StarlessPlate, DrawKind.RealStars),
                "synthetic" => new TruthFinding(TruthSky.SyntheticSky, DrawKind.DrawnStars),
                _ => TruthFinding.NotRecorded,
            },
            _ => TruthFinding.NotRecorded,
        };
    }

    /// <summary>
    /// The bake one <see cref="DegradeCommandsFileName"/> line cut its cells from: its <c>--bake</c> as the command was given
    /// it, or null when the line names none. A cell's origin is a pixel of that bake's masters and of no other bake's: another
    /// bake of the same session may have registered it onto another frame.
    /// </summary>
    public static string? BakeOfDegradeCommandLine(ReadOnlySpan<byte> jsonLine) => OptionsOf(jsonLine)?.Bake;

    // The options read of a degrade command line (a JSON array of its arguments); null when the line is not such an array.
    private static (string? Mode, string? Background, string? Bake)? OptionsOf(ReadOnlySpan<byte> jsonLine)
    {
        string? mode = null;
        string? background = null;
        string? bake = null;
        try
        {
            var reader = new Utf8JsonReader(jsonLine);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return null;
            }
            string? previous = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.String)
                {
                    reader.Skip();
                    previous = null;
                    continue;
                }
                var value = reader.GetString();
                if (previous == "--mode")
                {
                    mode = value;
                }
                else if (previous == "--background")
                {
                    background = value;
                }
                else if (previous == "--bake")
                {
                    bake = value;
                }
                previous = value;
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return (mode, background, bake);
    }

    /// <summary>
    /// What a teacher cache's draws are: real subs when it is not injected; else by its goal, the stars drawn for a star
    /// remover, noise for a denoiser, blur for a deconvolver, and not recorded where the goal is unknown.
    /// </summary>
    public static TruthFinding FromCache(bool injected, TrainingGoal goal) => new(TruthSky.NotRecorded, !injected ? DrawKind.RealSubs : goal switch
    {
        TrainingGoal.StarRemoval => DrawKind.DrawnStars,
        TrainingGoal.Denoise => DrawKind.Noise,
        TrainingGoal.Deconvolution => DrawKind.Blur,
        _ => DrawKind.NotRecorded,
    });

    /// <summary>
    /// What an export made before it kept its degrade commands says by the <c>Mode</c> of its degradation rows
    /// (<see cref="TrainingGoals.ModeOfDegradationRow"/>): noise and blur train against the photo itself; stars were drawn,
    /// on a sky the rows do not name.
    /// </summary>
    public static TruthFinding FromDegradationMode(string? mode) => mode switch
    {
        "Noise" => new TruthFinding(TruthSky.Photo, DrawKind.Noise),
        "Blur" => new TruthFinding(TruthSky.Photo, DrawKind.Blur),
        "Stars" => new TruthFinding(TruthSky.NotRecorded, DrawKind.DrawnStars),
        _ => TruthFinding.NotRecorded,
    };

    /// <summary>The last non-empty line of a small UTF-8 text, as bytes (a JSONL file's newest record).</summary>
    public static ReadOnlySpan<byte> LastLine(ReadOnlySpan<byte> text)
    {
        var body = text.TrimEnd("\r\n"u8);
        var start = body.LastIndexOf((byte)'\n') + 1;
        return body[start..].TrimEnd((byte)'\r');
    }
}
