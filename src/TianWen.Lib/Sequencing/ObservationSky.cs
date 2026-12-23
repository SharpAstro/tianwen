using System.Collections.Immutable;
using TianWen.Lib.Imaging.Grading;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// What a run has seen of the sky over one observation, by telescope: the judge of its lights, and the clearest of them, which is what a pause for cloud
/// waits to see again.
/// </summary>
/// <param name="Observation">What the lights are of. A spare that stands in for a target is itself here, though the run counts it under the target's index.</param>
/// <param name="Index">The index the run counted it under.</param>
internal sealed record ObservationSky(ScheduledObservation Observation, int Index, ImmutableArray<LiveCloudJudge> Judges, ImmutableArray<ClearSky> Clearest);
