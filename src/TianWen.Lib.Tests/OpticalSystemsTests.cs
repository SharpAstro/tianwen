using Shouldly;
using TianWen.Lib.Imaging.Dataset;
using Xunit;

namespace TianWen.Lib.Tests
{
    /// <summary>
    /// Coverage for <see cref="OpticalSystems"/>: the coarse refractor-vs-Newtonian-vs-camera-lens
    /// classification the PSF report annotates each (train, filter) section with. The interesting
    /// edges are the two absences: no TELESCOP at all is a bare-lens rig by construction, while an
    /// unknown NAME must stay unclassified rather than be guessed at.
    /// </summary>
    public class OpticalSystemsTests
    {
        [Theory]
        [InlineData("SH61 EDPH", OpticalSystem.Refractor)]
        [InlineData("WO ZS61", OpticalSystem.Refractor)]
        [InlineData("WO RC51", OpticalSystem.Refractor)]
        [InlineData("Samyang 135 f/2 ED", OpticalSystem.CameraLens)]
        // The raw header spelling classifies via TelescopeAliases, so a classification never has to
        // be entered twice for one physical lens.
        [InlineData("SAMYANG 135mm", OpticalSystem.CameraLens)]
        // No TELESCOP = a camera behind a bare photographic lens; that IS the classification.
        [InlineData("", OpticalSystem.CameraLens)]
        [InlineData("   ", OpticalSystem.CameraLens)]
        // The owner's SW Quattro 8: three 2026-02-20 QHY294C masters say SWQ8 at 600 mm (read off their headers 2026-12-13).
        [InlineData("SWQ8", OpticalSystem.Newtonian)]
        [InlineData("swq8", OpticalSystem.Newtonian)]
        [InlineData("SW8", OpticalSystem.Newtonian)]
        // A name nobody entered stays unclassified rather than being guessed at.
        [InlineData("SAMYANG 35mm", OpticalSystem.CameraLens)]
        [InlineData("SV 545 f4.5", OpticalSystem.Unclassified)]
        [InlineData("Some Unlisted Scope", OpticalSystem.Unclassified)]
        public void Classify_KnowsTheArchiveAndRefusesToGuess(string telescope, OpticalSystem expected)
            => OpticalSystems.Classify(telescope).ShouldBe(expected);

        [Theory]
        [InlineData("ZWO ASI533MC Pro / Samyang 135 f/2 ED @ 130mm", OpticalSystem.CameraLens)]
        [InlineData("SVBONY SV605CC / SH61 EDPH @ 270mm", OpticalSystem.Refractor)]
        // A bare-lens label has no telescope slot at all, which parses to an empty telescope.
        [InlineData("ZWO ASI585MC Pro @ 24mm", OpticalSystem.CameraLens)]
        // An unparseable label is NOT a camera-lens claim: we could not read the telescope slot.
        [InlineData("", OpticalSystem.Unclassified)]
        public void ClassifyLabel_ReadsTheTelescopeSlotOfATrainLabel(string label, OpticalSystem expected)
            => OpticalSystems.ClassifyLabel(label).ShouldBe(expected);

        [Theory]
        [InlineData(OpticalSystem.Refractor, "refractor")]
        [InlineData(OpticalSystem.CameraLens, "camera lens")]
        [InlineData(OpticalSystem.Newtonian, "Newtonian")]
        [InlineData(OpticalSystem.Unclassified, "(unclassified)")]
        public void Label_IsTheWordsTheReportPrints(OpticalSystem kind, string expected)
            => kind.Label.ShouldBe(expected);
    }
}
