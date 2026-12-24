namespace TianWen.Lib.Devices.Discovery;

/// <summary>One serial port there is now, in use or not (<see cref="IExternal.ListSerialPorts"/>).</summary>
/// <param name="Port">Its name with the <c>serial:</c> prefix, as <see cref="IExternal.EnumerateAvailableSerialPorts"/> gives it.</param>
/// <param name="Identity">Its own identity, which stays with the device or the socket when the name does not.</param>
public readonly record struct ListedSerialPort(string Port, SerialPortIdentity Identity);
