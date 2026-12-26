using DIR.Lib;
using TianWen.Hosting.Api;
using TianWen.Hosting.Dto;

namespace TianWen.UI.Abstractions;

/// <summary>
/// The question a request for control of this computer's rig puts to whoever is at it (P6b of
/// docs/plans/hardware-in-the-server.md, decision 13, #1021 and #2981), drawn over everything as the quit question is: one
/// description for the GUI's card and the TUI's line. Allowing is typing the code the asking window shows (with
/// <c>tianwen node allow</c> until the card has its field); the default is to decline, since an Enter pressed for something
/// else must not hand the rig to another computer, and Escape answers later, from the Home card's Sharing panel.
/// </summary>
public static class ControlRequestQuestion
{
    /// <summary>The card's title.</summary>
    public const string Title = "Control of this rig";

    /// <summary>Who asks, as the question names them: its computer's name, and where it asks from.</summary>
    public static string Who(PendingControlRequestDto request)
    {
        var name = request.Label == MachineNames.Unnamed ? request.Label : $"'{request.Label}'";
        return request.Address is { } address ? $"{name} ({address})" : name;
    }

    /// <summary>What the request is, and what allowing it gives.</summary>
    public static string Message(PendingControlRequestDto request) =>
        $"{Who(request)} asks to control this rig. To allow it, type the code its screen shows: 'tianwen node allow <code>' in a terminal here. "
        + "Allowed, it can start and stop runs and move this rig's devices, until its grant is revoked on the Home card.";

    /// <summary>The keys, as the card says them.</summary>
    public const string KeyHint = "Enter: Decline   Escape: answer later, on the Home card";

    /// <summary>The whole question on one line, for the TUI's status bar.</summary>
    public static string OneLine(PendingControlRequestDto request) =>
        $"{Who(request)} asks to control this rig. 'tianwen node allow <code>'  [Enter] Decline  [Esc] Later";
}
