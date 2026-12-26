using System;

namespace TianWen.Lib.Devices.Skywatcher;

/// <summary>
/// A command that a Synta motor board did not take, sent several times: the mount does not do what it was asked.
/// </summary>
/// <remarks>
/// <para>Raised by <c>SendCommandVerifiedAsync</c>, by which every command goes out but these: the <c>:K</c> of a stop
/// that is waited for, since the wait looks whether the axis stands and sends it again; and those a board may not know
/// or may refuse where that harms nothing, which are logged (<c>:P</c>, the ST-4 port's speed; <c>:F</c>, looked at
/// afterwards; a stop of an axis that stands). A goto's refusal is thrown by a park, which is asked for by some who do
/// not look again. Elsewhere it is logged, since the poll that finds the mount short of its target sends the goto again.
/// The park of a safety limit (<c>MountLimitAction</c>) is asked once and only logs the failure: with no run the mount
/// then stands where it is, and in a run the limit ends it, whose finaliser parks.</para>
///
/// <para><b>Why a lost command is thrown and not only logged.</b> Those that stop an axis or restore its rate fail BACKWARD:
/// the mount is left running in a way the driver believes it has already cancelled. An unrestored <c>:I1</c> tracks
/// RA at up to 2x sidereal for the rest of the night, and a safety limit whose <c>:K1</c> was lost took a mount that
/// turned for one that stood. Until 2026-12-26 only those of a guide pulse were thrown. The others were held to fail FORWARD, a
/// pulse or a move lost and made again on the next frame. That is true of a pulse, and of nothing else: a jog ran at a sixteenth
/// of its rate, a sync was taken for done, tracking did not start, and nobody was told (<c>SkywatcherLinkFaultTests</c>).
/// A single hiccup is no fault, of a pulse neither: that is what sending it again is for.</para>
///
/// <para>A pulse's fault reaches the session through the guider: it propagates out of
/// <c>StartPulseGuideAsync</c>, out of the guide loop, and is turned into a <c>GuidingErrorEvent</c> by
/// <c>BuiltInGuiderDriver</c>, which the session drains, logs by name and answers by restarting the
/// guider. There is deliberately no new plumbing for it. Any other is thrown to whoever asked for the move.</para>
/// </remarks>
public sealed class SkywatcherDriverException : Exception
{
    internal SkywatcherDriverException(char cmd, char axis, string? lastResponse, int attempts)
        : base($"Skywatcher command :{cmd}{axis} was not acknowledged after {attempts} attempts "
             + $"(last response: {Describe(lastResponse)}). {MeaningOf(cmd, axis)}")
    {
        IsRefusal = lastResponse is ['!', ..];
        Data["Command"] = $":{cmd}{axis}";
        Data["Response"] = Describe(lastResponse);
        Data["Attempts"] = attempts;
    }

    /// <summary>The board answered, and said no. Otherwise it said nothing that can be read, and may have done as it was told all the same.</summary>
    internal bool IsRefusal { get; }

    /// <summary>What it means for the mount, for whoever reads the message and does not know the protocol.</summary>
    private static string MeaningOf(char cmd, char axis)
    {
        var name = axis == '1' ? "RA" : "Dec";
        return cmd switch
        {
            'K' or 'L' => $"The {name} axis may still be running.",
            'I' => $"The {name} axis may be running at another rate.",
            'G' or 'H' or 'M' or 'J' => $"The {name} axis did not start.",
            'E' => $"The {name} axis did not take its position.",
            'F' => $"The {name} axis is not initialised.",
            'O' => "The camera's shutter may not be as it should be.",
            _ => "It did not take effect."
        };
    }

    /// <summary>
    /// Render an acknowledgement for a human. A <c>null</c> read is a TIMEOUT, not an empty answer,
    /// and the two mean different things when reading a log: no answer says the board never
    /// replied (or the line is desynced), while <c>!2</c> says it replied and refused.
    /// </summary>
    private static string Describe(string? response) => response switch
    {
        null or "" => "no answer",
        _ => $"\"{response.TrimEnd('\r')}\""
    };
}
