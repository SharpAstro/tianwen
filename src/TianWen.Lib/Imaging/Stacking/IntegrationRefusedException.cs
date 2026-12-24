using System;

namespace TianWen.Lib.Imaging.Stacking;

/// <summary>
/// The stack will not integrate these lights as it was asked to: a stated strategy cannot stack them, or no strategy, or not the one picked,
/// can run on this computer. The message says what to do instead, so a command line prints it alone; any other
/// <see cref="InvalidOperationException"/> is a fault and keeps its stack trace.
/// </summary>
public sealed class IntegrationRefusedException(string message) : InvalidOperationException(message);
