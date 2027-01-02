using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Imaging.Calibration;
using TianWen.Lib.Imaging.Dataset;

namespace TianWen.Lib.Imaging.Stacking;

// What a group's lights are calibrated by, chosen by StackCalibration.
public sealed partial class StackingPipeline
{
    /// <summary>What lights that take the same masters are calibrated by.</summary>
    /// <param name="Masters">The masters.</param>
    /// <param name="KnownBad">The photosites that the dark and the flat know to be defective; null where they know none, or none are asked for. Read as their neighbours by star
    /// detection: a known defect sits at the same sensor position in every sub and in the reference, so as a "star" it registers a sub at the identity (52 of 154 subs did, on the
    /// SV605CC Sculptor flats' condensation rings).</param>
    /// <param name="Size">The size of the masters that say so.</param>
    private sealed record LightCalibration(Calibrator Masters, BitMatrix[]? KnownBad, (int Width, int Height) Size)
    {
        /// <summary>Which of the group's lights these are, for the log; null where they are all of them.</summary>
        public string? Whose { get; init; }
    }

    /// <summary>What each light of a group is calibrated by: the same for all of them, and in a mosaic for those of one night and camera setting (<see cref="LightSubGroup.Batches"/>).</summary>
    private sealed class GroupCalibration
    {
        private readonly Dictionary<string, int> _ofPath;

        private GroupCalibration(ImmutableArray<LightCalibration> all, Dictionary<string, int> ofPath) => (All, _ofPath) = (all, ofPath);

        /// <summary>For lights that are calibrated already.</summary>
        public static GroupCalibration None { get; } = Of([(new LightCalibration(Calibrator.NoMasters, KnownBad: null, default), [])]);

        /// <summary>Every one there is.</summary>
        public ImmutableArray<LightCalibration> All { get; }

        /// <summary>One for each set of lights that take the same masters.</summary>
        public static GroupCalibration Of(IReadOnlyList<(LightCalibration Calibration, IReadOnlyList<FrameInfo> Lights)> all)
        {
            var ofPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; all.Count > 1 && i < all.Count; i++)
            {
                foreach (var light in all[i].Lights)
                {
                    ofPath[light.Path] = i;
                }
            }
            return new GroupCalibration([.. all.Select(static each => each.Calibration)], ofPath);
        }

        /// <summary>What <paramref name="light"/> is calibrated by.</summary>
        public LightCalibration OfLight(FrameInfo light) => All[All.Length == 1 ? 0 : _ofPath[light.Path]];

        /// <summary>The masters that <paramref name="light"/> goes through.</summary>
        public Calibrator For(FrameInfo light) => OfLight(light).Masters;

        /// <summary>The same, and what lay on the sensor at <paramref name="covered"/> has no data in the lights that show it.</summary>
        public GroupCalibration WithoutDataAt(ImmutableArray<SensorPlace> covered)
            => new([.. All.Select(each => each with { Masters = each.Masters with { Covered = covered } })], _ofPath);

        /// <summary>One line for each dark on how much of its warmth its lights had (<see cref="DarkWarmth.Say"/>).</summary>
        /// <param name="logger">Where it is said.</param>
        /// <param name="lights">The lights.</param>
        /// <param name="parts">What each of them had, in the same order.</param>
        public void SayHowWarm(ILogger logger, IReadOnlyList<FrameInfo> lights, IReadOnlyList<float> parts)
        {
            foreach (var each in All)
            {
                DarkWarmth.Say(logger, [.. parts.Where((_, i) => ReferenceEquals(OfLight(lights[i]), each))], each.Masters.Warmth, each.Whose);
            }
        }
    }

    /// <summary>The masters that each light of <paramref name="group"/> goes through, by <see cref="StackCalibration.ChoicesFor"/>.</summary>
    private GroupCalibration CalibrationOf(
        LightSubGroup group,
        List<(MasterSet Set, Image Master)> darkMasters,
        List<(MasterSet Set, Image Master)> flatMasters,
        List<(MasterSet Set, Image Master)> biasMasters)
    {
        var choices = StackCalibration.ChoicesFor(group, SetsOf(darkMasters), SetsOf(flatMasters), SetsOf(biasMasters), options.RequireGainMatch);
        if (choices.Count > 1)
        {
            logger.LogInformation("  the lights are of {Count} nights or camera settings that take masters of their own", choices.Count);
        }
        var all = new List<(LightCalibration, IReadOnlyList<FrameInfo>)>(choices.Count);
        foreach (var (batch, choice) in choices)
        {
            var whose = choices.Count > 1 ? StackCalibration.NameOf(batch.Frames) : null;
            if (whose is not null)
            {
                logger.LogInformation("  {Count} lights of {Whose}:", batch.Frames.Count, whose);
            }
            all.Add((CalibrationOf(batch, choice, darkMasters, flatMasters, biasMasters) with { Whose = whose }, batch.Frames));
        }
        return GroupCalibration.Of(all);
    }

    // At which f-numbers the lights and their flat were taken, where that is worth a word: a folder contradicts its card, the lights are of two, or theirs is not the flat's.
    private void SayWhatFocalRatios(IReadOnlyList<FrameInfo> lights, FrameInfo flat)
    {
        foreach (var (whose, frames) in ((string, IReadOnlyList<FrameInfo>)[])[("the lights'", lights), ("the flat's", [flat])])
        {
            foreach (var frame in frames)
            {
                if (FocalRatio.InTheNamesOf(frame.Path) is { } named && FocalRatio.OnTheCardsOf(frame.Meta) is { } card && FocalRatio.Differ(named, card))
                {
                    logger.LogInformation("  {Whose} folder says {Named} and their card {Card}: the folder is believed, for a lens is stopped down by hand", whose, FocalRatio.Words(named), FocalRatio.Words(card));
                    break;
                }
            }
        }

        var ofLights = FocalRatio.AmongThem(lights);
        var ofFlat = FocalRatio.Of(flat);
        if (ofLights.Count > 1)
        {
            logger.LogWarning("  the lights were taken at {Lights} and take one flat, at {Flat}: the corners of those at another f-number are shaded differently from it",
                FocalRatio.Words(ofLights), ofFlat is { } own ? FocalRatio.Words(own) : "an f-number that is not stated");
        }
        else if (ofLights.Count == 1 && ofFlat is { } number && FocalRatio.Differ(ofLights[0], number))
        {
            logger.LogWarning("  the lights were taken at {Lights} and the flat at {Flat}: their corners are shaded differently, by a percent or two between f/2.8 and f/3.2",
                FocalRatio.Words(ofLights[0]), FocalRatio.Words(number));
        }
    }

    /// <summary>The masters of <paramref name="choice"/>, for the lights of <paramref name="batch"/>, with what the log says of them.</summary>
    private LightCalibration CalibrationOf(
        CalibrationBatch batch,
        GroupCalibrationChoice choice,
        List<(MasterSet Set, Image Master)> darkMasters,
        List<(MasterSet Set, Image Master)> flatMasters,
        List<(MasterSet Set, Image Master)> biasMasters)
    {
        var (calKey, lightList) = batch;
        // Calibration path. WITH a dark, bias is deliberately NOT passed: the master dark was built
        // from raw darks with no bias pre-subtraction, so the bias signal is already baked into it
        // and subtracting both would remove the pedestal twice. light - dark - flat is complete.
        //
        // WITHOUT a dark, the bias has to stand in, because otherwise NOTHING removes the pedestal
        // and the flat then divides a frame that still carries it. That is not merely a missing
        // step, it is the wrong ORDER: (signal + pedestal) / flat imprints the flat's inverse shape
        // onto what should be a constant offset. Measured on a SVBONY SV605CC set whose 30 s lights
        // have no dark at any temperature -- an 804 ADU pedestal divided by a flat spanning
        // 0.950-1.019 spreads to 789-846 ADU, a 57 ADU gradient across a frame whose real sky signal
        // is 948 ADU. Six percent, shaped exactly like inverse vignetting, so it reads as light
        // pollution and a later gradient correction would happily 'fix' it.
        //
        // The CALSTAT read guard (#466), the dataset bake's rule (CalibrationResolver.Choose): a correction
        // the lights' own software already applied is never applied again. A light that arrives with its
        // bias or dark already out has no pedestal left for a bias to stand in for.
        // The whole choice is StackCalibration.ChoicesFor's, which Calibrate's inspection asks too.
        var (preCalibrated, mixedCalStat) = (choice.PreCalibrated, choice.MixedCalStat);
        if (preCalibrated != CalibrationApplied.None)
        {
            logger.LogInformation("  lights arrive calibrated by their own software (CALSTAT={Letters}): none of that is applied again",
                PreCalibration.Letters(preCalibrated));
            if (mixedCalStat)
            {
                logger.LogWarning("  the lights' CALSTAT disagree; every correction any of them carries is skipped for all");
            }
        }
        var (dark, darkKey) = Picked(darkMasters, choice.Dark);
        var (flat, flatKey) = Picked(flatMasters, choice.Flat);
        var pedestalAlreadyOut = choice.PedestalAlreadyOut;
        var (bias, biasKey) = Picked(biasMasters, choice.Bias);
        logger.LogInformation("  dark master: {Dark}", darkKey is null ? "NONE" : darkKey.Slug());
        // A group that no dark can be subtracted from still has its camera's hot photosites, and another dark of that camera says which they are (#453).
        var (defectDark, defectDarkKey) = Picked(darkMasters, choice.DefectDark);
        if (defectDarkKey is not null)
        {
            logger.LogInformation("  no dark to subtract; which photosites are hot is read off {Dark}", defectDarkKey.Slug());
        }
        // And a photosite can have gone bad between that dark and the lights: one taken after the night knows it.
        var (acrossDark, acrossDarkKey) = Picked(darkMasters, choice.DefectDarkAcross);
        if (acrossDarkKey is not null)
        {
            logger.LogInformation("  which photosites went bad between the dark and the lights is read off {Dark}", acrossDarkKey.Slug());
        }
        Image[] hotDarks = [.. new[] { dark ?? defectDark, acrossDark }.OfType<Image>()];
        logger.LogInformation("  flat master: {Flat}", flatKey is null ? "NONE" : flatKey.Slug());
        if (choice.Flat >= 0)
        {
            var taken = flatMasters[choice.Flat].Set;
            logger.LogInformation("  the flat is {File}, shot {Days}{Finished}", taken.FileName,
                StackCalibration.DaysFrom(taken, lightList) is not { } days ? "on a date the cards do not state"
                    : days.Farthest - days.Nearest < 1 ? $"{days.Nearest:0.0} days from the lights" : $"{days.Nearest:0.0} to {days.Farthest:0.0} days from the lights, which are of several nights",
                taken.IsFinished ? $", another program's finished master ({Path.GetFileName(taken.Frames[0].Path)})" : "");
            SayWhatFocalRatios(lightList, taken.Frames[0]);
            // The least bad there is, and by the measure little better than none (CalibrationResolver.FlatRank): a person should know.
            if (CalibrationResolver.CalTrain.OpticalTrain(lightList[0]) is var through && !taken.Train.TrainCompatibleWith(through))
            {
                logger.LogWarning("  no flat of the lights' telescope ({Lights}) is here: they are divided by one of {Flat}, whose dust and shading are not theirs",
                    through.Describe(), taken.Train.Describe());
            }
        }
        else if (!preCalibrated.HasFlag(CalibrationApplied.Flat) && StackCalibration.FlatsOfOtherFilters(_plannedFlats, calKey) is { Count: > 0 } others)
        {
            logger.LogWarning("  no flat for the lights' filter ({Lights}), so they are divided by none: the flats here are for {Flats}, and another filter's dust and shading are not theirs. "
                + "If that is the same filter under another name, give one side the other's name: tianwen dataset tag-filter --path <folder> --filter <new name> --expect <old name> --overwrite-existing (a dry run until --apply)",
                calKey.FilterIdentity, string.Join(", ", others.Select(static flat => flat.Key.FilterIdentity)));
        }
        if (dark is null && !pedestalAlreadyOut)
        {
            logger.LogInformation("  bias master: {Bias} (no dark matched, so the bias carries the pedestal)",
                biasKey is null ? "NONE" : biasKey.Slug());
            if (biasKey is null && flat is not null)
            {
                logger.LogWarning(
                    "  no dark AND no bias matched, but a flat did: the flat will divide an "
                    + "un-pedestal-corrected frame and imprint its inverse shape as a gradient");
            }
        }
        // What is read off the masters themselves: each goes through them as a whole, and neither asks what the other finds.
        var (warmth, badPixelMask) = ((DarkWarmth?)null, (BitMatrix[]?)null);
        ParallelFor.Run(2, which =>
        {
            if (which == 0)
            {
                // A camera without a cooler was as warm as the night, and its dark as warm as another: each light says how much of the dark's warmth it has (DarkWarmth).
                warmth = dark is null ? null : DarkWarmth.Of(dark, lightList[0].Meta.SensorType is SensorType.RGGB);
            }
            else
            {
                badPixelMask = BadPixelDetection.BuildMaskFromMasters(hotDarks, flat, options.HotPixelSigma, logger);
            }
        });
        var calibrator = new Calibrator(Bias: bias, Dark: dark, Flat: flat, Pedestal: 0f) { Warmth = warmth };
        // The defective photosites the dark knows, whatever the strategy turns out to be. A drizzle leaves them out of its
        // deposit; a stack that demosaics repairs them in every frame first (FrameRegistration.AdoptOntoCanvasAsync, and
        // TilePipelinedStrategy for its own frames; #453). Never written into the calibrated frame as NaN: a demosaic spreads
        // it through its kernel, and detection reads the holes as geometry. Until #453 only the drizzle read the mask, on
        // the ground that a clip across the frames takes a hot photosite out. It cannot where the sky hardly moves between
        // them: the same photosite lands on the same stars every time, and no frame disagrees.
        //
        // The FLAT's defects join it (BadPixelDetection.BuildMaskFromMasters, the one call the dataset registrar
        // makes too): a photosite far off its own colour's neighbours in the flat is something that was on the
        // sensor while the flats were taken, and dividing by it writes its inverse into every light.
        if (badPixelMask is not null)
        {
            logger.LogInformation("  calibration bad-pixel mask (dark + flat): {Count} px flagged at sigma={Sigma:F1}",
                BadPixelDetection.CountMaskedPixels(badPixelMask), options.HotPixelSigma);
        }
        return new LightCalibration(calibrator, badPixelMask, (hotDarks.FirstOrDefault() ?? flat) is { } master ? (master.Width, master.Height) : default);
    }
}
