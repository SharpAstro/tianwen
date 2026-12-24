using SharpAstro.Serial;

namespace TianWen.Lib.Devices.Discovery;

/// <summary>
/// A stored device was not opened: no port has the key it was found with, and the port name it had is another device's now
/// (<see cref="StoredSerialPort"/>). Its message is for the user, so a driver lets it through instead of wrapping it. An
/// I/O fault like every other <see cref="SerialException"/>: a retry succeeds once the device is plugged in again.
/// </summary>
public sealed class SerialPortTakenException(string portName, string message) : SerialException(portName, message);
