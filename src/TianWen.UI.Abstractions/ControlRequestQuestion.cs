using DIR.Lib;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The question a request for control of this computer's rig puts to whoever is at it (P6b of
/// docs/plans/hardware-in-the-server.md, decision 13, #1021 and #2981), drawn over everything as the quit question is: one
/// description for the GUI's card and the TUI's line. Allowing is typing the code the asking window shows; once it was right
/// the rig shows a second code to type in that window. No key declines by accident: an Enter on an empty field does nothing,
/// and Escape answers later, from the Home card's Sharing panel.
/// </summary>
public static class ControlRequestQuestion
{
    /// <summary>The card's title.</summary>
    public const string Title = "Control of this rig";

    /// <summary>Who asks, as the question names them: its computer's name, and where it asks from.</summary>
    public static string Who(PendingControlRequestDto request)
    {
        // Nothing of what the other side calls itself but a computer's name (#2981): beside a code, its words are not shown.
        var name = MachineNames.Shown(request.Label) is { } shown ? $"'{shown}'" : MachineNames.Unnamed;
        return request.Address is { } address ? $"{name} ({address})" : name;
    }

    /// <summary>What the request is, and what allowing it gives.</summary>
    public static string Message(PendingControlRequestDto request) =>
        $"{Who(request)} asks to control this rig. To allow it, type the code its screen shows. "
        + "Allowed, it can start and stop runs and move this rig's devices, until its grant is revoked on the Home card.";

    /// <summary>What a wrong code leaves, or null while none was typed.</summary>
    public static string? TriesLeft(ControlReply? reply) => reply is { SecondCode: null, GrantId: null, TriesLeft: > 0 }
        ? $"That is not the code on its screen: {reply.TriesLeft} {(reply.TriesLeft == 1 ? "try" : "tries")} left"
        : null;

    /// <summary>The keys, as the card says them.</summary>
    public const string KeyHint = "Enter: send the code   Escape: answer later, on the Home card";

    /// <summary>What the second code is for, above it.</summary>
    public const string SecondCodeMessage = "That code was right. Now type this code in the window that asks:";

    /// <summary>Below the second code: how long it stays.</summary>
    public const string SecondCodeStays = "It stays here until that window has connected, or until you close it.";

    /// <summary>The key of the second code's card.</summary>
    public const string SecondCodeKeyHint = "Escape: close";

    /// <summary>The whole question on one line, for the TUI's status bar.</summary>
    public static string OneLine(PendingControlRequestDto request, ControlReply? reply, string typed)
    {
        if (reply is { SecondCode: { } second })
        {
            return $"Type {second} in the window that asks  [Esc] Close";
        }
        var tries = TriesLeft(reply) is { } left ? $"{left}. " : "";
        var code = typed.Length > 0 ? typed : "______";
        return $"{tries}{Who(request)} asks to control this rig. Type its code: {code}  [Enter] Send  [D] Decline  [Esc] Later";
    }
}
