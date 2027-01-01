using TianWen.Lib.Imaging;

namespace TianWen.UI.Abstractions;

/// <summary>What happens to a live document's float planes after its load-time readers.</summary>
public enum PlaneResidency
{
    /// <summary>They stay resident.</summary>
    Keep,

    /// <summary>They are dropped and restored from the file on demand (<c>AstroImageDocument.EnsurePlanesAsync</c>).</summary>
    Release,
}

/// <summary>
/// Decides whether the float planes of the document on show are worth keeping resident once the card has them and its load-time
/// readers are done, or are dropped and read back from the file by whatever needs pixels next (<see cref="PlaneResidency.Release"/>).
/// </summary>
/// <remarks>
/// <para>The budget is on the image's own footprint rather than on free system memory: available memory is a number that
/// changes under you between the decision and the consequence, and a policy that flips based on what some other process is
/// doing makes the viewer behave differently on identical input.</para>
/// <para>It is asked about what is on show only. A document that is off the screen, the original behind an enhance, gives its planes
/// back whatever its size (<see cref="AstroImageDocument.LetPlanesGo"/>).</para>
/// </remarks>
public static class PlaneResidencyPolicy
{
    /// <summary>
    /// Largest image whose planes stay, in bytes. 128 MB admits a 3-channel 4K master (~95 MB), which is then read, measured
    /// and switched between its channels without a wait, and excludes the large-sensor mosaics, several hundred megabytes of
    /// what the card holds already.
    /// </summary>
    public const long BudgetBytes = 128L * 1024 * 1024;

    /// <summary>Bytes a document's linear image occupies as float planes.</summary>
    public static long FootprintBytes(Image image)
        => (long)image.Width * image.Height * image.ChannelCount * sizeof(float);

    /// <summary>Where the file cannot give the planes back, the budget yields and they stay.</summary>
    public static PlaneResidency Decide(Image image, bool canReload, long budgetBytes = BudgetBytes)
        => canReload && FootprintBytes(image) > budgetBytes ? PlaneResidency.Release : PlaneResidency.Keep;
}
