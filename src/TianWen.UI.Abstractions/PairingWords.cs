using LAN.Lib;
using TianWen.Hosting.Api;
using TianWen.RemoteClient;

namespace TianWen.UI.Abstractions;

/// <summary>
/// Why a pairing did not go on, said by the asking side from the HTTP status, one for each reason, or from the kind of
/// failure, never from a text that came from the other side: until both codes are right, what is on this screen is this
/// side's own (#2981). <c>rig</c> is the other side's name as <see cref="MachineNames.Shown"/> has it.
/// </summary>
public static class PairingWords
{
    /// <summary>The wire read before asking says which of the two needs the update. Null when they speak the same one.</summary>
    public static string? Versions(string rig, int rigWire) =>
        rigWire == NodeWire.Version ? null
        : rigWire < NodeWire.Version ? $"TianWen on {rig} needs the update to pair; this computer goes on watching it"
        : $"TianWen on this computer needs the update to pair with {rig}; it goes on watching it";

    /// <summary>Why a request of the pairing was not answered.</summary>
    public static string Of(PairingFailure failure, int status, string rig) => failure switch
    {
        PairingFailure.Unreachable => $"{rig} does not answer",
        PairingFailure.TimedOut => $"{rig} did not answer in time",
        PairingFailure.Unreadable => $"What answers for {rig} is not a TianWen this one can pair with",
        PairingFailure.AnotherKey => $"{rig} does not hold the key it was paired with: ask again to pair anew",
        PairingFailure.NotEncrypted => $"What answers for {rig} does not talk encrypted",
        _ => status switch
        {
            409 => $"Another request waits on {rig}: ask again in a moment",
            410 => $"The request lapsed on {rig}: ask again",
            426 => "TianWen on this computer needs the update to pair",
            429 => $"{rig} has given out as many pairing codes as it may for now: try again in a minute",
            500 => $"{rig} cannot use its own key: see its log",
            400 => $"{rig} cannot use the key this computer sent",
            _ => $"{rig} did not go on with the pairing (status {status})",
        },
    };

    /// <summary>Why this computer's half of a pairing did not go on.</summary>
    public static string Of(LanRefusal why, string rig) => why switch
    {
        LanRefusal.TooOften => "This computer has shown as many pairing codes as it may for now: try again in a minute",
        LanRefusal.Altered => $"What {rig} showed is not what it had said it would show, so somebody may be between the two machines",
        _ => $"{rig} pairs in a way this TianWen does not know ({why})",
    };
}
