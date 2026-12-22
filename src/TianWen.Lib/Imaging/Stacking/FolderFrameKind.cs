using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// What a folder's name says the frames in it are: <c>darks</c>, <c>Flats_2026-10-12</c>, <c>Dark Flats 2s</c>. It is asked only of a
/// file that says nothing of itself (no <c>IMAGETYP</c>), by the one scan the stack and the capture detection share
/// (<see cref="StackingPipeline.ScanFramesAsync"/>), so what the import page says such a file is, is what the stack takes it for.
/// </summary>
/// <remarks>
/// <para><b>Whole words.</b> <c>Darks_2026</c> says darks; <c>Flatland</c> says nothing.</para>
/// <para><b>A dark flat is two words side by side, the first in the singular</b> (<c>Dark Flats</c>, <c>flat-darks</c>), or one word
/// (<c>DarkFlats</c>). They are read before the single words, or <c>Dark Flats 2s</c> would say darks.</para>
/// <para><b>A name with two kinds in it says neither</b> (<c>Darks and Flats</c>, <c>Darks for the lights</c>): each file in such a folder
/// is one only a person can settle, and a folder above it does not answer for it.</para>
/// <para><b>Two words are common in names that say no kind.</b> <c>Gain 100 Offset 30</c> names a camera's setting and not bias frames, and
/// <c>Dark Shark</c> is a nebula: a night of lights filed under one is not to become the night's darks.</para>
/// </remarks>
internal static class FolderFrameKind
{
    private static readonly char[] WordEnds = [' ', '_', '-', '.', ',', '+', '&', '(', ')', '[', ']'];

    // What follows "dark" in the names of the sky's dark clouds: the kind of thing they are, and the ones known by a name of their own.
    private static readonly FrozenSet<string> DarkClouds = new[] { "nebula", "nebulae", "cloud", "clouds", "shark", "doodad", "horse", "tower", "wolf", "river" }
        .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The kind the folders of <paramref name="place"/> say, with the folder that says it: the deepest one that names a kind. Null where
    /// none does, or where the deepest that does names two.
    /// </summary>
    /// <param name="place">A file's place inside the capture folder (<see cref="FrameReassignment.PlaceOf"/>). The capture folder's own name is no part of it.</param>
    public static (FrameType Kind, string Folder)? Of(string place)
    {
        var folders = (Path.GetDirectoryName(place.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = folders.Length - 1; i >= 0; i--)
        {
            var kinds = KindsIn(folders[i]);
            if (kinds.Count > 0)
            {
                return kinds.Count == 1 ? (kinds.First(), folders[i]) : null;
            }
        }

        return null;
    }

    private static HashSet<FrameType> KindsIn(string folder)
    {
        var words = folder.Split(WordEnds, StringSplitOptions.RemoveEmptyEntries).Select(static word => word.ToLowerInvariant()).ToArray();
        var kinds = new HashSet<FrameType>();
        for (var i = 0; i < words.Length; i++)
        {
            var pair = i + 1 < words.Length ? (words[i], words[i + 1]) : default;
            if (pair is ("dark", "flat" or "flats") or ("flat", "dark" or "darks"))
            {
                kinds.Add(FrameType.DarkFlat);
                i++;
                continue;
            }

            var next = i + 1 < words.Length ? words[i + 1] : string.Empty;
            if ((words[i] == "offset" && next.Length > 0 && next.All(char.IsAsciiDigit)) || (words[i] == "dark" && DarkClouds.Contains(next)))
            {
                continue;
            }

            if (KindOf(words[i]) is { } kind)
            {
                kinds.Add(kind);
            }
        }

        return kinds;
    }

    private static FrameType? KindOf(string word) => word switch
    {
        "light" or "lights" => FrameType.Light,
        "dark" or "darks" => FrameType.Dark,
        "flat" or "flats" or "flatfield" or "flatfields" => FrameType.Flat,
        "bias" or "biases" or "offset" or "offsets" => FrameType.Bias,
        "darkflat" or "darkflats" or "flatdark" or "flatdarks" => FrameType.DarkFlat,
        _ => null,
    };
}
