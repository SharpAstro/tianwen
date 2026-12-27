using System;

namespace TianWen.Lib.Sequencing;

/// <summary>Whether the node running a session is answering (<see cref="NodeContact"/>).</summary>
public enum NodeContactState
{
    /// <summary>The node answered its latest poll, or the session runs in this process and there is no node to ask.</summary>
    Answering,

    /// <summary>No poll has come back yet: a rig just connected, which is neither answering nor silent.</summary>
    Connecting,

    /// <summary>The node did not answer its latest poll, so what a view shows is only what it last said.</summary>
    NotAnswering,
}

/// <summary>
/// Why a rig whose key this computer holds was not talked to (#2981): something took the connection and did not prove the
/// key, so nothing was sent to it.
/// </summary>
public enum NodeContactRefusal
{
    /// <summary>Nothing was refused.</summary>
    None,

    /// <summary>What answered does not hold the key: the rig was set up anew, or another machine has its address.</summary>
    AnotherKey,

    /// <summary>What answered does not talk encrypted: a server older than the pairing, or another machine at its address.</summary>
    NotEncrypted,

    /// <summary>This computer is paired with the rig and its key cannot be read, so no connection was opened.</summary>
    NoKey,
}

/// <summary>
/// Whether the node running a session is answering, and when it last did (<see cref="ISessionTelemetry.Contact"/>, P5b
/// part 6 of docs/plans/hardware-in-the-server.md). A view of a rig that has gone quiet says so, since everything else on
/// it is the last thing the node said and would otherwise read as live.
/// </summary>
/// <param name="State">Answering, still connecting, or not answering.</param>
/// <param name="LastAnsweredUtc">When the node last answered; null for one that has not answered since it was connected
/// to, and for a session in this process.</param>
/// <param name="Refusal">Why nothing was sent to it, for a node that is <see cref="NodeContactState.NotAnswering"/>.</param>
public readonly record struct NodeContact(NodeContactState State, DateTimeOffset? LastAnsweredUtc, NodeContactRefusal Refusal = NodeContactRefusal.None)
{
    /// <summary>A session in this process, which is always there to ask.</summary>
    public static NodeContact InProcess => default;
}
