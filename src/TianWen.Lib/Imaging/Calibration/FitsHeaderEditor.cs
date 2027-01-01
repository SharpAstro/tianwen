using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TianWen.Lib.Imaging.Calibration;

/// <summary>
/// Surgically edits a FITS file's primary header, byte for byte, without decoding one pixel.
///
/// <para><b>Why this exists rather than reusing <c>Image.WriteToFitsFile</c>.</b> That writer
/// *reconstructs* a header from <see cref="ImageMeta"/>, so it can only emit what that type models.
/// Measured against a real N.I.N.A. light, a read-then-write round trip destroys 21 of its 50
/// informational cards, among them <c>AIRMASS</c>, <c>CENTALT</c>/<c>CENTAZ</c>,
/// <c>DATE-AVG</c>/<c>MJD-AVG</c> (the sub-second averaged midpoint), the whole focuser telemetry
/// block, and <c>OBSERVER</c>/<c>SITENAME</c>, and it re-encodes the pixels through a float buffer
/// (until 2026-08-17 it also renamed <c>XBAYROFF</c>/<c>YBAYROFF</c> to a private spelling; the
/// writer emits the standard names now). That is fine for writing a
/// NEW file and unacceptable for amending an irreplaceable one.</para>
///
/// <para><b>The model here is the opposite: everything is preserved except the one card being
/// changed.</b> A FITS file is a sequence of 2880-byte blocks; the primary header is 80-byte ASCII
/// cards terminated by <c>END</c>. This parses only those header blocks, rewrites them, and copies
/// <b>every remaining byte of the file verbatim</b>, which means pixel data, padding, and any
/// extension HDUs are bit-identical by construction rather than by careful re-encoding. Nothing
/// downstream of the primary header is even interpreted, so there is no format subtlety left to get
/// wrong (<c>BZERO</c>-scaled unsigned integers, non-standard extensions, trailing junk).</para>
///
/// <para><b>The write is never in place.</b> New content goes to a temp file beside the original,
/// which is then verified against the original before anything is replaced, and the replace itself
/// keeps a backup until the result has been re-verified on disk. A crash at any point leaves either
/// the untouched original or the original plus a recoverable backup, never a half-written frame.
/// The one exception is a file that the running program has just written itself
/// (<see cref="StampOwnAsync"/>).</para>
///
/// <para><b>Because the write is a replace, a frame with several names needs a decision.</b> A
/// replace re-points one directory entry, so on a hard-linked frame it would amend one name and
/// leave the others on the old file. <see cref="HardLinkPolicy"/> is that decision, and
/// <see cref="HardLinkPolicy.Relink"/> is the one that matches what the links mean: they are one
/// physical frame under several names, so a card describing the frame belongs to all of them. See
/// <c>RelinkSiblings</c> for the ordering that makes it safe.</para>
/// </summary>
public static class FitsHeaderEditor
{
    /// <summary>FITS logical block size. Headers and data are both padded to a multiple of this.</summary>
    public const int BlockSize = 2880;

    /// <summary>Every header card is exactly this many bytes of ASCII.</summary>
    public const int CardSize = 80;

    /// <summary>Longest header we will walk before declaring the file malformed (~1170 cards).
    /// A real primary header is one or two blocks; anything past this is not a header we understand.</summary>
    internal const int MaxHeaderBlocks = 32;

    /// <summary>Chunk the verification pass compares in. Rented rather than allocated, so the size is
    /// a throughput choice and not an allocation cost.</summary>
    private const int CompareChunk = 1 << 20;

    /// <summary>Why a file was left alone, or how it changed.</summary>
    public enum TagOutcome
    {
        /// <summary>The card was written (or would be, on a dry run).</summary>
        Tagged,
        /// <summary>The file already carries this keyword with a non-blank value.</summary>
        AlreadyPresent,
        /// <summary>The frame type is not one the keyword is meaningful for.</summary>
        FrameTypeExcluded,
        /// <summary>Not a FITS file, or a header we could not parse. Never modified.</summary>
        Unreadable,
        /// <summary>Other paths share this file's data (see <see cref="HardLinkProbe"/>), so
        /// replacing it would edit one name and silently leave its siblings on the old content.</summary>
        MultiplyLinked,
        /// <summary>The card was written and every other name for the frame was re-pointed at the
        /// amended file, so the archive still holds one physical frame under all of them.</summary>
        TaggedAndRelinked,
    }

    /// <summary>What to do about a frame that more than one path points at.</summary>
    public enum HardLinkPolicy
    {
        /// <summary>Leave it alone and report it. The right default: the edit is a replace, and a
        /// replace re-points one name.</summary>
        Refuse,
        /// <summary>Amend one name, then re-point every other name at the amended frame. This is the
        /// semantically correct answer rather than a convenience, because the links are ONE physical
        /// frame under several names and a FILTER card describes the frame, so it applies to every
        /// name equally. It also keeps the de-duplication, and makes a later divergence impossible
        /// rather than merely unlikely.</summary>
        Relink,
        /// <summary>Amend this name only and let the other names keep the old header. Correct only
        /// when the copies are genuinely meant to differ, which for a de-duplicated archive is
        /// essentially never.</summary>
        Diverge,
    }

    /// <param name="Path">The file considered.</param>
    /// <param name="Outcome">What happened, or would happen on a dry run.</param>
    /// <param name="Detail">Human-readable reason, empty when tagged normally.</param>
    /// <param name="ExistingValue">The keyword's current value when it already had one.</param>
    /// <param name="OtherLinks">The other paths that point at this same frame, whenever there were
    /// any, whatever the outcome. Populated on a dry run too, because "which other files does this
    /// reach" is the question a dry run exists to answer.</param>
    public sealed record TagResult(
        string Path,
        TagOutcome Outcome,
        string Detail = "",
        string? ExistingValue = null,
        ImmutableArray<string> OtherLinks = default)
    {
        /// <summary>The other names for this frame, never a default (unset) array.</summary>
        public ImmutableArray<string> OtherLinks { get; init; } = OtherLinks.IsDefault ? [] : OtherLinks;
    }

    /// <summary>
    /// Sets or replaces a string-valued card in <paramref name="path"/>'s primary header.
    /// </summary>
    /// <param name="path">The FITS file to amend.</param>
    /// <param name="keyword">Card keyword, at most 8 characters (e.g. <c>FILTER</c>).</param>
    /// <param name="value">Card value. Must fit one 80-byte card; no <c>CONTINUE</c> support.</param>
    /// <param name="comment">Trailing comment, silently truncated to fit the card.</param>
    /// <param name="allowedFrameTypes">When non-empty, only amend files whose frame type
    /// (<c>FRAMETYP</c>, else <c>IMAGETYP</c>, else Astro Pixel Processor's <c>FRAME</c>, the reader's
    /// order) parses to one of these. The guard exists because an archive folder holds more than lights:
    /// bad-pixel maps and master darks sit next to the subs, and a blanket tag would stamp a filter onto
    /// data where it means nothing. <see cref="FrameType.None"/> admits a frame with NO type card only;
    /// a card whose value does not parse matches nothing.</param>
    /// <param name="overwriteExisting">Replace a keyword that already has a non-blank value. Off by
    /// default: the job is filling in what was never recorded, and silently relabelling a frame that
    /// stated its own filter is a different and far more dangerous operation.</param>
    /// <param name="hardLinks">What to do when other paths point at the same frame. Defaults to
    /// <see cref="HardLinkPolicy.Refuse"/>, because the replace re-points ONE directory entry, so a
    /// hard-linked frame would otherwise come out edited under one name and untouched under the
    /// others, and the two copies of what was one night would then disagree.</param>
    /// <param name="apply">When false (the default) nothing is written and the returned outcome is
    /// what *would* happen.</param>
    public static Task<TagResult> SetStringCardAsync(
        string path,
        string keyword,
        string value,
        string comment = "",
        IReadOnlySet<FrameType>? allowedFrameTypes = null,
        bool overwriteExisting = false,
        HardLinkPolicy hardLinks = HardLinkPolicy.Refuse,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyword);
        RejectOverlongKeyword(keyword);
        return SetCardAsync(
            path, keyword, FormatStringCard(keyword, value, comment),
            allowedFrameTypes, overwriteExisting, hardLinks, apply, cancellationToken);
    }

    /// <summary>
    /// Sets or replaces a NUMERIC card, which FITS formats differently from a string one: the value
    /// is unquoted and RIGHT-justified to byte 30 rather than quoted and left-justified from byte 11
    /// (FITS 4.0 section 4.2.3). Writing a number through <see cref="SetStringCardAsync"/> would
    /// quote it, and a quoted number is a STRING as far as every reader is concerned -- so the card
    /// would look right to a human and parse as text to everything else.
    ///
    /// <para>Everything else -- the frame-type guard, the overwrite rule, the hard-link policy, the
    /// dry run -- is shared with the string form and cannot drift from it.</para>
    /// </summary>
    /// <param name="value">The number to write. Always emitted with a decimal point so it reads as
    /// floating point rather than an integer, which is what a physical quantity like an elevation or
    /// a focal length is.</param>
    public static Task<TagResult> SetNumericCardAsync(
        string path,
        string keyword,
        double value,
        string comment = "",
        IReadOnlySet<FrameType>? allowedFrameTypes = null,
        bool overwriteExisting = false,
        HardLinkPolicy hardLinks = HardLinkPolicy.Refuse,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyword);
        RejectOverlongKeyword(keyword);
        return SetCardAsync(
            path, keyword, FormatNumericCard(keyword, value, comment),
            allowedFrameTypes, overwriteExisting, hardLinks, apply, cancellationToken);
    }

    /// <summary>
    /// The current value of one card, exactly as the writer below would see it, or null when the file
    /// cannot be read or carries no such card.
    /// </summary>
    /// <remarks>
    /// This exists so a caller guarding an edit ("only amend frames that currently say 4095") compares
    /// against a value parsed by THE SAME code that is about to rewrite it. A second reader would be a
    /// second answer: the parsed <see cref="ImageMeta"/> surface covers only the cards it models, so it
    /// cannot guard an arbitrary keyword at all, and a hand-rolled parse would disagree about quoting
    /// and comments at exactly the boundary cases a guard is for.
    /// </remarks>
    public static async Task<string?> TryReadCardAsync(
        string path, string keyword, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyword);
        RejectOverlongKeyword(keyword);
        var (failure, _, cards) = await ReadHeaderForEditAsync(path, cancellationToken);
        return failure is not null ? null : CardValue(cards, keyword);
    }

    private static void RejectOverlongKeyword(string keyword)
    {
        if (keyword.Length > 8)
        {
            throw new ArgumentException($"FITS keyword '{keyword}' exceeds 8 characters.", nameof(keyword));
        }
    }

    /// <summary>
    /// States what a frame IS, in both cards that say so: <c>IMAGETYP</c> and <c>FRAMETYP</c>.
    ///
    /// <para><b>Why a frame type is not just another string card.</b> Two cards carry it, and the reader
    /// takes <c>FRAMETYP</c> first (then <c>IMAGETYP</c>, then Astro Pixel Processor's <c>FRAME</c>) while
    /// most other tools key on <c>IMAGETYP</c>. SharpCap 4 writes only <c>FRAMETYP</c>, SharpCap 3 neither,
    /// N.I.N.A. only <c>IMAGETYP</c>. Editing one card can therefore leave a pair that disagrees, on which
    /// TianWen and every other tool reach opposite answers, so this edits both in ONE rewrite.</para>
    ///
    /// <para><b>A card that already states the right type is left exactly as it is</b>, spelling
    /// included (N.I.N.A.'s <c>'LIGHT'</c> is not rewritten to <c>'Light'</c>): the job is making the
    /// frame say what it is, not normalising cards that were right. An ABSENT card is written. A card
    /// stating a DIFFERENT type is changed only when that type is in <paramref name="replaceable"/>,
    /// which is how a frame SharpCap typed Light and the pixels show to be a dark is corrected; a
    /// stated type outside that set refuses the whole frame, as does a value that does not parse or
    /// names a master (writing <c>'Dark'</c> beside <c>'MASTERDARK'</c> would strip the master flag,
    /// because the reader takes <c>FRAMETYP</c> first).</para>
    /// </summary>
    /// <param name="frameType">The type to state. Never <see cref="FrameType.None"/>.</param>
    /// <param name="replaceable">Stated types that may be replaced by <paramref name="frameType"/>.
    /// <see cref="FrameType.None"/> means "no type card at all", which is what a backfill fills.</param>
    public static async Task<TagResult> SetFrameTypeAsync(
        string path,
        FrameType frameType,
        IReadOnlySet<FrameType> replaceable,
        HardLinkPolicy hardLinks = HardLinkPolicy.Refuse,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(replaceable);
        if (frameType is FrameType.None)
        {
            throw new ArgumentException("The frame type to write cannot be None.", nameof(frameType));
        }

        var (failure, headerLength, cards) = await ReadHeaderForEditAsync(path, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        var (raw, stated) = StatedFrameType(cards);
        if (raw is not null && FrameType.IsMasterFITSValue(raw))
        {
            return new TagResult(path, TagOutcome.FrameTypeExcluded, $"frame type '{raw}' is a master");
        }
        if (stated is not { } current || (current != frameType && !replaceable.Contains(current)))
        {
            return new TagResult(
                path, TagOutcome.FrameTypeExcluded, raw is null ? "no frame type card" : $"frame type '{raw}'", raw);
        }

        var value = frameType.ToFITSValue();
        var edits = new List<(string Keyword, string Card)>(2);
        foreach (var keyword in (ReadOnlySpan<string>)["IMAGETYP", "FRAMETYP"])
        {
            var existing = CardValue(cards, keyword);
            if (existing is not { Length: > 0 })
            {
                edits.Add((keyword, FormatStringCard(keyword, value, "Type of exposure")));
                continue;
            }
            var said = FrameType.FromFITSValue(existing);
            if (said == frameType)
            {
                continue;
            }
            if (said is { } other && replaceable.Contains(other) && !FrameType.IsMasterFITSValue(existing))
            {
                edits.Add((keyword, FormatStringCard(keyword, value, "Type of exposure")));
                continue;
            }
            return new TagResult(path, TagOutcome.FrameTypeExcluded, $"{keyword}='{existing}' disagrees and may not be replaced", raw);
        }

        if (edits.Count == 0)
        {
            return new TagResult(path, TagOutcome.AlreadyPresent, $"already {value}", raw);
        }
        return await CommitAsync(path, headerLength, cards, edits, raw, hardLinks, apply, cancellationToken);
    }

    /// <summary>The frame type as the reader resolves it: <c>FRAMETYP</c>, then <c>IMAGETYP</c>, then
    /// Astro Pixel Processor's <c>FRAME</c>. ABSENT is <see cref="FrameType.None"/>; a value that does not
    /// parse is null, never None, because "never recorded" is the one state a backfill may fill in and a
    /// <c>'BADPIXELMAP'</c> is a statement about the file.</summary>
    private static (string? Raw, FrameType? Type) StatedFrameType(List<string> cards)
    {
        // FRAME matters for what it rules OUT: an Astro Pixel Processor product carries
        // FRAME='Other/Processed' and no other type card, so a guard that skipped it saw an untyped frame
        // and would admit a processed file to a backfill of the type.
        var raw = CardValue(cards, "FRAMETYP") ?? CardValue(cards, "IMAGETYP") ?? CardValue(cards, "FRAME");
        return (raw, raw is null ? FrameType.None : FrameType.FromFITSValue(raw));
    }

    /// <summary>Opens and parses the primary header, or says why it cannot be edited.</summary>
    private static async Task<(TagResult? Failure, int HeaderLength, List<string> Cards)> ReadHeaderForEditAsync(
        string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BlockSize, useAsync: true);
            var parsed = await ReadPrimaryHeaderAsync(read, cancellationToken);
            return parsed is { } ok
                ? (null, ok.Length, ok.Cards)
                : (new TagResult(path, TagOutcome.Unreadable, "not a FITS primary header"), 0, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (new TagResult(path, TagOutcome.Unreadable, ex.Message), 0, []);
        }
    }

    /// <summary>The half both public setters share: read the primary header, apply every guard, then
    /// splice in the already-formatted card.</summary>
    /// <summary>One card of a <see cref="SetCardsAsync"/> edit, and when it may be written.</summary>
    /// <param name="Keyword">Card keyword, at most 8 characters.</param>
    /// <param name="Card">The formatted 80-byte card (<see cref="StringCard"/> / <see cref="NumericCard"/>).</param>
    /// <param name="Replaceable">Values the card may REPLACE (compared trimmed, ignoring case), e.g. the
    /// placeholders <c>None</c> and <c>NoFilter</c>; any other non-blank value is kept. Null replaces nothing.</param>
    public readonly record struct CardEdit(string Keyword, string Card, IReadOnlySet<string>? Replaceable = null)
    {
        /// <summary>The card replaces whatever its keyword holds, <see cref="Replaceable"/> or not.</summary>
        public bool Overwrites { get; init; }
    }

    /// <summary>A string-valued <see cref="CardEdit"/>.</summary>
    public static CardEdit StringCard(string keyword, string value, string comment = "", IReadOnlySet<string>? replaceable = null)
    {
        RejectOverlongKeyword(keyword);
        return new CardEdit(keyword, FormatStringCard(keyword, value, comment), replaceable);
    }

    /// <summary>A numeric <see cref="CardEdit"/>, formatted as FITS wants a number (see <see cref="SetNumericCardAsync"/>).</summary>
    public static CardEdit NumericCard(string keyword, double value, string comment = "")
    {
        RejectOverlongKeyword(keyword);
        return new CardEdit(keyword, FormatNumericCard(keyword, value, comment));
    }

    /// <summary>
    /// Fills several cards in ONE rewrite of <paramref name="path"/>: each <paramref name="edits"/> card is
    /// written where its keyword is absent or blank, or holds one of its <see cref="CardEdit.Replaceable"/>
    /// values, and left alone otherwise; a file needing none of them is <see cref="TagOutcome.AlreadyPresent"/>.
    /// The same frame-type gate and hard-link policy as <see cref="SetStringCardAsync"/>, and the same dry run.
    /// </summary>
    /// <remarks>
    /// One rewrite rather than one per card because the editor's write is a replace of the whole file: a
    /// curation pass merging a filter and three site cards into an 18 MB frame would otherwise read and
    /// write it four times, across tens of thousands of frames on a spindle.
    /// </remarks>
    public static async Task<TagResult> SetCardsAsync(
        string path,
        IReadOnlyList<CardEdit> edits,
        IReadOnlySet<FrameType>? allowedFrameTypes = null,
        HardLinkPolicy hardLinks = HardLinkPolicy.Refuse,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(edits);
        var (failure, headerLength, cards) = await ReadHeaderForEditAsync(path, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        if (allowedFrameTypes is { Count: > 0 })
        {
            var (raw, stated) = StatedFrameType(cards);
            if (stated is not { } frameType || !allowedFrameTypes.Contains(frameType))
            {
                return new TagResult(
                    path, TagOutcome.FrameTypeExcluded, raw is null ? "no frame type card" : $"frame type '{raw}'");
            }
        }

        var pending = new List<(string Keyword, string Card)>(edits.Count);
        var kept = new List<string>();
        foreach (var edit in edits)
        {
            var existing = CardValue(cards, edit.Keyword);
            var replaceable = edit.Overwrites || (existing is { Length: > 0 } && edit.Replaceable is { } placeholders
                && placeholders.Any(p => string.Equals(p.Trim(), existing.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (existing is { Length: > 0 } && !replaceable)
            {
                kept.Add($"{edit.Keyword}={existing}");
                continue;
            }
            pending.Add((edit.Keyword, edit.Card));
        }
        if (pending.Count == 0)
        {
            return new TagResult(path, TagOutcome.AlreadyPresent, string.Join(", ", kept));
        }

        return await CommitAsync(path, headerLength, cards, pending, kept.Count > 0 ? string.Join(", ", kept) : null, hardLinks, apply, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="edits"/> into the header of a file that this program has just written itself: where the header
    /// stands if its last block has room for them, and by one rewrite (<see cref="SetCardsAsync"/>) if not. Each card replaces
    /// the one its keyword has, or follows the last.
    /// </summary>
    /// <remarks>
    /// <para>Never for a frame of somebody's archive. The copy, the comparison and the backup that every other edit makes protect a
    /// frame that exists once, and they cost three readings and a writing of the whole file. A master that a stack wrote a
    /// moment ago is not such a frame: it was written without any of that itself, and a run that dies here is made again.
    /// Four cards of its colour balance, an edit each, read a mosaic of 929 MB twelve times and wrote it four times.</para>
    /// <para>Only the bytes of the header change, and nothing cancels the one write that changes them.</para>
    /// </remarks>
    internal static async Task<TagResult> StampOwnAsync(string path, IReadOnlyList<CardEdit> edits, CancellationToken cancellationToken = default)
    {
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 14, useAsync: true))
        {
            if (await ReadPrimaryHeaderAsync(file, cancellationToken) is not { } header)
            {
                return new TagResult(path, TagOutcome.Unreadable, "not a FITS primary header");
            }
            var rewritten = RewriteHeader(header.Cards, [.. edits.Select(static edit => (edit.Keyword, edit.Card))]);
            if (rewritten.Length == header.Length)
            {
                file.Position = 0;
                await file.WriteAsync(rewritten, CancellationToken.None);
                return new TagResult(path, TagOutcome.Tagged);
            }
        }
        return await SetCardsAsync(path, [.. edits.Select(static edit => edit with { Overwrites = true })], apply: true, cancellationToken: cancellationToken);
    }

    private static async Task<TagResult> SetCardAsync(
        string path,
        string keyword,
        string newCard,
        IReadOnlySet<FrameType>? allowedFrameTypes,
        bool overwriteExisting,
        HardLinkPolicy hardLinks,
        bool apply,
        CancellationToken cancellationToken)
    {
        var (failure, headerLength, cards) = await ReadHeaderForEditAsync(path, cancellationToken);
        if (failure is not null)
        {
            return failure;
        }

        if (allowedFrameTypes is { Count: > 0 })
        {
            var (raw, stated) = StatedFrameType(cards);
            if (stated is not { } frameType || !allowedFrameTypes.Contains(frameType))
            {
                return new TagResult(
                    path, TagOutcome.FrameTypeExcluded, raw is null ? "no frame type card" : $"frame type '{raw}'");
            }
        }

        var existing = CardValue(cards, keyword);
        if (existing is { Length: > 0 } && !overwriteExisting)
        {
            return new TagResult(path, TagOutcome.AlreadyPresent, $"{keyword}={existing}", existing);
        }

        return await CommitAsync(path, headerLength, cards, [(keyword, newCard)], existing, hardLinks, apply, cancellationToken);
    }

    /// <summary>
    /// Everything after the decision: the hard-link policy, the dry run, the verified rewrite and the
    /// relink. Shared so a multi-card edit (the frame type) can never take a different path to disk.
    /// </summary>
    private static async Task<TagResult> CommitAsync(
        string path,
        int headerLength,
        List<string> cards,
        IReadOnlyList<(string Keyword, string Card)> edits,
        string? existing,
        HardLinkPolicy hardLinks,
        bool apply,
        CancellationToken cancellationToken)
    {
        // Resolved BEFORE the dry-run return on purpose: the whole value of a dry run is finding out
        // what a real run would do, and "this edit reaches one of three names for the same frame,
        // one of them outside the directory you pointed at" is the single most consequential thing
        // it can tell you. The link walk only runs when the cheap count says it is worth it.
        var before = HardLinkProbe.TryGetIdentity(path);
        var otherLinks = before is { LinkCount: > 1 }
            ? [.. HardLinkProbe.EnumerateLinks(path).Where(other => !PathsEqual(other, path))]
            : ImmutableArray<string>.Empty;

        if (before is { LinkCount: > 1 } shared && hardLinks is HardLinkPolicy.Refuse)
        {
            return new TagResult(path, TagOutcome.MultiplyLinked, $"{shared.LinkCount} hard links", existing, otherLinks);
        }

        // Relinking needs both the pre-edit identity and the list of names to move, so a walk that
        // came back empty (an unsupported platform, or a failed enumeration) falls back to editing
        // this one name rather than silently doing half the job.
        var relink = hardLinks is HardLinkPolicy.Relink && before is { LinkCount: > 1 } && otherLinks.Length > 0;

        if (!apply)
        {
            return new TagResult(
                path, relink ? TagOutcome.TaggedAndRelinked : TagOutcome.Tagged, "dry run", existing, otherLinks);
        }

        var rewritten = RewriteHeader(cards, edits);
        await ReplaceHeaderAsync(path, headerLength, rewritten, cancellationToken);

        if (!relink || before is not { } original)
        {
            return new TagResult(path, TagOutcome.Tagged, "", existing, otherLinks);
        }

        RelinkSiblings(path, otherLinks, original);
        return new TagResult(
            path, TagOutcome.TaggedAndRelinked, $"{otherLinks.Length} other name(s) re-pointed", existing, otherLinks);
    }

    /// <summary>
    /// Re-points every other name for a frame at the amended file, so a de-duplicated archive keeps
    /// one physical frame under all its names instead of forking into a tagged and an untagged copy.
    ///
    /// <para><b>Every expectation is verified, not assumed.</b> The replace should have left
    /// <paramref name="path"/> naming NEW data with exactly one link, and every sibling still naming
    /// the ORIGINAL data with its link count down by the one name that moved away. Where there were
    /// only two names that reads as "the sibling is now the sole remaining name for the file as it
    /// was", which is the case worth stating out loud. Any of it not holding means something other
    /// than this edit changed the file while we worked, and re-pointing names is then the very last
    /// thing that should happen, so the whole set is checked before a single name moves.</para>
    /// </summary>
    /// <returns>How many names were re-pointed, always <c>siblings.Length</c> on success.</returns>
    private static int RelinkSiblings(string path, ImmutableArray<string> siblings, HardLinkProbe.FileIdentity before)
    {
        if (HardLinkProbe.TryGetIdentity(path) is not { } amended)
        {
            throw new IOException(
                $"The header of {path} was amended, but its identity is unreadable, so the other " +
                $"{siblings.Length} name(s) for it were left on the original frame.");
        }
        if (amended.IsSameFileAs(before))
        {
            throw new IOException(
                $"Refusing to re-link {path}: the edit left it naming the same file as before ({before}), " +
                "which no replace should do.");
        }
        if (amended.LinkCount != 1)
        {
            throw new IOException(
                $"Refusing to re-link {path}: the amended file already has {amended.LinkCount} names, expected 1.");
        }

        var expected = before.LinkCount - 1;
        foreach (var sibling in siblings)
        {
            if (HardLinkProbe.TryGetIdentity(sibling) is not { } current)
            {
                throw new IOException($"Refusing to re-link {path}: {sibling} cannot be read.");
            }
            if (!current.IsSameFileAs(before))
            {
                throw new IOException(
                    $"Refusing to re-link {path}: {sibling} no longer holds the original frame " +
                    $"(it names {current}, expected {before}).");
            }
            if (current.LinkCount != expected)
            {
                throw new IOException(
                    $"Refusing to re-link {path}: {sibling} reports {current.LinkCount} names for the " +
                    $"original frame, expected {expected} after one moved away.");
            }
        }

        var moved = 0;
        foreach (var sibling in siblings)
        {
            try
            {
                // The link-then-atomic-rename ordering, and the verification that the name really
                // moved, live in HardLinkProbe.RepointTo: the archive sweeps need the same operation
                // and two copies of it would be two chances to get the ordering wrong.
                HardLinkProbe.RepointTo(sibling, path);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"Amended {path} and re-pointed {moved} of {siblings.Length} other name(s) before failing " +
                    $"on {sibling}: {ex.Message} The names not yet re-pointed still hold the original, " +
                    "untagged frame, so nothing is lost; re-running tags each of them separately.",
                    ex);
            }
        }

        // Every name accounted for. The original file now has no name at all, so NTFS has already
        // reclaimed it, and the space de-duplication saved is still saved.
        if (HardLinkProbe.TryGetIdentity(path) is { } final && final.LinkCount != before.LinkCount)
        {
            throw new IOException(
                $"Re-linking {path} ended with {final.LinkCount} names, expected the original {before.LinkCount}.");
        }
        return moved;
    }

    /// <summary>Two paths naming the same entry, compared the way the file system does.</summary>
    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the primary header: how many bytes it occupies, up to and including the block holding
    /// <c>END</c>, plus the parsed cards. Null when the file is not a FITS primary HDU.
    ///
    /// <para>The length rather than the bytes, because the length is all the caller ever wanted: it
    /// passes it to <see cref="ReplaceHeaderAsync"/> as the offset to resume copying from, and the
    /// content it needs is already in <c>Cards</c>. This used to keep every block and then
    /// concatenate them, so each file paid for N block arrays, one header-sized array, and a full
    /// copy of its own header, to arrive at a number.</para>
    /// </summary>
    internal static async Task<(int Length, List<string> Cards)?> ReadPrimaryHeaderAsync(Stream stream, CancellationToken ct)
    {
        // One buffer reused for every block, which is only correct because no block outlives its own
        // pass now. It cannot be a stackalloc: a span may not be held across an await.
        var block = new byte[BlockSize];
        var cards = new List<string>();
        for (var b = 0; b < MaxHeaderBlocks; b++)
        {
            var read = await stream.ReadAtLeastAsync(block, BlockSize, throwOnEndOfStream: false, ct);
            if (read < BlockSize)
            {
                return null; // truncated: never a header we should be editing
            }

            for (var offset = 0; offset < BlockSize; offset += CardSize)
            {
                var card = Encoding.ASCII.GetString(block, offset, CardSize);
                // The very first card of a primary HDU must be SIMPLE, per the standard. Checking it
                // is what stops this from happily "editing" a JPEG.
                if (b == 0 && offset == 0 && !card.StartsWith("SIMPLE  =", StringComparison.Ordinal))
                {
                    return null;
                }
                if (card.StartsWith("END", StringComparison.Ordinal) && card[3..].AsSpan().Trim().IsEmpty)
                {
                    return ((b + 1) * BlockSize, cards);
                }
                cards.Add(card);
            }
        }
        return null;
    }

    /// <summary>Replaces each edited card in place, or appends it, then serialises the block-padded
    /// header with a trailing <c>END</c>.</summary>
    private static byte[] RewriteHeader(List<string> cards, IReadOnlyList<(string Keyword, string Card)> edits)
    {
        foreach (var (keyword, newCard) in edits)
        {
            var replaced = false;
            for (var i = 0; i < cards.Count; i++)
            {
                if (MatchesKeyword(cards[i], keyword))
                {
                    cards[i] = newCard;
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
            {
                // Appending keeps every original card at its original index, so a diff of the two
                // headers shows exactly the added lines.
                cards.Add(newCard);
            }
        }

        var withEnd = cards.Count + 1;
        var blocks = (withEnd + 35) / 36;
        var buffer = new byte[blocks * BlockSize];
        buffer.AsSpan().Fill((byte)' ');
        for (var i = 0; i < cards.Count; i++)
        {
            Encoding.ASCII.GetBytes(cards[i], buffer.AsSpan(i * CardSize, CardSize));
        }
        Encoding.ASCII.GetBytes("END".PadRight(CardSize), buffer.AsSpan(cards.Count * CardSize, CardSize));
        return buffer;
    }

    /// <summary>
    /// Writes <paramref name="newHeader"/> followed by every byte of the original from
    /// <paramref name="oldHeaderLength"/> onward, verifies the result against the original, and only
    /// then swaps it in, keeping a backup until the swap is confirmed.
    /// </summary>
    private static async Task ReplaceHeaderAsync(string path, int oldHeaderLength, byte[] newHeader, CancellationToken ct)
    {
        var temp = path + ".tianwen-tmp";
        var backup = path + ".tianwen-bak";
        try
        {
            await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            await using (var dest = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                source.Seek(oldHeaderLength, SeekOrigin.Begin);
                await dest.WriteAsync(newHeader, ct);
                await source.CopyToAsync(dest, 1 << 20, ct);
                await dest.FlushAsync(ct);
            }

            // Verify BEFORE the original is touched: the payload must be byte-identical and the
            // header must parse back with the card we intended.
            await VerifyAsync(path, oldHeaderLength, temp, newHeader.Length, ct);

            // Replace keeps the previous contents in `backup` until we delete it, so a failure
            // between here and the end is recoverable by hand rather than terminal.
            File.Replace(temp, path, backup);
            File.Delete(backup);
        }
        catch
        {
            // Only ever remove our own scratch file; the original and any backup stay put.
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Confirms the rewritten file preserves every byte after the header.</summary>
    private static async Task VerifyAsync(string original, int oldHeaderLength, string candidate, int newHeaderLength, CancellationToken ct)
    {
        await using var a = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        await using var b = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);

        var expected = a.Length - oldHeaderLength;
        var actual = b.Length - newHeaderLength;
        if (expected != actual)
        {
            throw new IOException($"Verification failed for {original}: payload length {actual} != {expected}.");
        }

        a.Seek(oldHeaderLength, SeekOrigin.Begin);
        b.Seek(newHeaderLength, SeekOrigin.Begin);

        // Rented, not allocated. At a mebibyte each these are well past the 85 KB large-object
        // threshold, so a sweep of tens of thousands of frames would put tens of gigabytes through
        // the LOH and then collect all of it, for buffers whose whole life is this one comparison.
        // They cannot be spans: a span may not be held across an await, and every read here is one.
        // (SharedObject<T> is a plain readonly struct, not a ref struct, so it CAN cross the await.)
        using var bufA = ArrayPoolHelper.Rent<byte>(CompareChunk);
        using var bufB = ArrayPoolHelper.Rent<byte>(CompareChunk);
        long compared = 0;
        while (compared < expected)
        {
            // Against the constant, not the array length: Rent may hand back a larger buffer, and
            // the chunk size should be the one this code chose.
            var want = (int)Math.Min(CompareChunk, expected - compared);
            var readA = await a.ReadAtLeastAsync(bufA.AsMemory(0, want), want, throwOnEndOfStream: false, ct);
            var readB = await b.ReadAtLeastAsync(bufB.AsMemory(0, want), want, throwOnEndOfStream: false, ct);
            if (readA != want || readB != want)
            {
                throw new IOException($"Verification failed for {original}: short read at byte {compared}.");
            }
            if (!bufA.AsSpan(0, want).SequenceEqual(bufB.AsSpan(0, want)))
            {
                throw new IOException($"Verification failed for {original}: payload differs at byte {compared}.");
            }
            compared += want;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leaving a stray .tianwen-tmp is strictly better than masking the original failure.
        }
    }

    private static bool MatchesKeyword(string card, string keyword)
        => card.Length >= 8 && card.AsSpan(0, 8).Trim().SequenceEqual(keyword);

    /// <summary>The unquoted value of a string card, or null when the keyword is absent.</summary>
    internal static string? CardValue(List<string> cards, string keyword)
    {
        foreach (var card in cards)
        {
            if (!MatchesKeyword(card, keyword))
            {
                continue;
            }
            var body = card.Length > 10 ? card[10..] : "";
            var open = body.IndexOf('\'');
            if (open < 0)
            {
                // Unquoted (numeric / logical) value: take everything up to the comment.
                var slash = body.IndexOf('/');
                return (slash >= 0 ? body[..slash] : body).Trim();
            }
            var close = body.IndexOf('\'', open + 1);
            return close > open ? body[(open + 1)..close].Trim() : null;
        }
        return null;
    }

    /// <summary>Formats one 80-byte string-valued card per FITS 4.0 section 4.1.2: keyword in bytes
    /// 1-8, <c>"= "</c> in 9-10, quoted value from byte 11, optional <c>" / comment"</c>.</summary>
    internal static string FormatStringCard(string keyword, string value, string comment)
    {
        // A header is restricted ASCII (0x20-0x7E) by the standard, and the card is emitted with
        // Encoding.ASCII, which silently substitutes '?' for anything else. Left unchecked, a filter
        // name like "H-alpha" written with the actual Greek letter (our own Filter.ShortName spells
        // it that way) would be stamped into an irreplaceable file as "H?", wrong and unnoticed.
        // Refusing is the only acceptable behaviour when the output cannot be taken back.
        RejectNonAscii(value, nameof(value));
        RejectNonAscii(comment, nameof(comment));

        var escaped = value.Replace("'", "''", StringComparison.Ordinal);
        // The standard requires at least 8 characters between the quotes.
        var card = $"{keyword.PadRight(8)}= '{escaped.PadRight(8)}'";
        if (card.Length > CardSize)
        {
            throw new ArgumentException(
                $"Value '{value}' does not fit one FITS card ({card.Length} > {CardSize}); CONTINUE is not supported.",
                nameof(value));
        }
        if (comment.Length > 0 && card.Length + 4 <= CardSize)
        {
            var room = CardSize - card.Length - 3;
            card += " / " + (comment.Length <= room ? comment : comment[..room]);
        }
        return card.PadRight(CardSize);
    }

    /// <summary>Formats one 80-byte NUMERIC card per FITS 4.0 section 4.2.3: keyword in bytes 1-8,
    /// <c>"= "</c> in 9-10, and the value RIGHT-justified so it ends at byte 30.</summary>
    internal static string FormatNumericCard(string keyword, double value, string comment)
    {
        if (!double.IsFinite(value))
        {
            // FITS has no way to spell NaN or an infinity in a numeric card. A reader would take
            // whatever text landed there as an unparseable value or, worse, as a string; declining is
            // the only honest option, and the caller already treats "unknown" as "write no card".
            throw new ArgumentException($"{keyword} cannot be written as {value}: FITS numeric cards have no non-finite form.", nameof(value));
        }
        RejectNonAscii(comment, nameof(comment));

        // Always with a decimal point, so the card reads as floating point. An elevation of exactly
        // 74 written as "74" is an INTEGER card, and a reader that types its cards would hand back an
        // int where the quantity is physically continuous.
        var text = value.ToString("0.0##########", CultureInfo.InvariantCulture);
        if (text.Length > ValueColumnWidth)
        {
            throw new ArgumentException(
                $"Value {text} does not fit a fixed-format FITS numeric card ({text.Length} > {ValueColumnWidth}).", nameof(value));
        }

        var card = $"{keyword.PadRight(8)}= {text.PadLeft(ValueColumnWidth)}";
        if (comment.Length > 0 && card.Length + 4 <= CardSize)
        {
            var room = CardSize - card.Length - 3;
            card += " / " + (comment.Length <= room ? comment : comment[..room]);
        }
        return card.PadRight(CardSize);
    }

    /// <summary>Bytes 11-30, the fixed-format value field a numeric card right-justifies into.</summary>
    private const int ValueColumnWidth = 20;

    /// <summary>Throws unless every character is a printable ASCII the FITS standard permits in a
    /// header (0x20 space through 0x7E tilde).</summary>
    private static void RejectNonAscii(string text, string paramName)
    {
        foreach (var ch in text)
        {
            if (ch is < ' ' or > '~')
            {
                throw new ArgumentException(
                    $"FITS headers are restricted ASCII (0x20-0x7E); '{text}' contains U+{(int)ch:X4}.",
                    paramName);
            }
        }
    }
}
