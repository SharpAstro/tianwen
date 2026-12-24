using System;
using System.IO;
using static ZWOptical.SDK.EAFFocuser;
using static ZWOptical.SDK.ASICamera2;
using static ZWOptical.SDK.EFWFilter;

namespace TianWen.Lib.Devices.ZWO;

public class ZWODriverException : Exception
{
    public ZWODriverException(ASI_ERROR_CODE errorCode, string message)
        : base($"ASI Error {errorCode}: {message}")
    {
        Data["Error Code"] = errorCode;
    }

    public ZWODriverException(EAF_ERROR_CODE errorCode, string message)
        : base($"EAF Error {errorCode}: {message}")
    {
        Data["Error Code"] = errorCode;
    }

    public ZWODriverException(EFW_ERROR_CODE errorCode, string message)
        : base($"EFW Error {errorCode}: {message}")
    {
        Data["Error Code"] = errorCode;
    }

    /// <summary>
    /// What a focuser's call that did not succeed is thrown as: an <see cref="IOException"/>, which a resilient call tries again
    /// (<c>docs/architecture/driver-resilience.md</c>), since a focuser that moves, went away, was closed or failed may answer the next time. Only a
    /// value out of range, or a call the focuser does not know, stays refused.
    /// </summary>
    internal static Exception ForRefused(EAF_ERROR_CODE errorCode, string message)
    {
        var refusal = new ZWODriverException(errorCode, message);
        return errorCode is EAF_ERROR_CODE.EAF_ERROR_INVALID_VALUE or EAF_ERROR_CODE.EAF_ERROR_NOT_SUPPORTED ? refusal : new IOException(refusal.Message, refusal);
    }

    /// <summary>As <see cref="ForRefused(EAF_ERROR_CODE, string)"/>, for a filter wheel's call.</summary>
    internal static Exception ForRefused(EFW_ERROR_CODE errorCode, string message)
    {
        var refusal = new ZWODriverException(errorCode, message);
        return errorCode is EFW_ERROR_CODE.EFW_ERROR_INVALID_VALUE or EFW_ERROR_CODE.EFW_ERROR_NOT_SUPPORTED ? refusal : new IOException(refusal.Message, refusal);
    }
}
