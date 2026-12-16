using MacroStack.Camera.Interop;

namespace MacroStack.Camera;

/// <summary>
/// Exception thrown when libgphoto2 returns a negative GP_ERROR_* status code.
/// </summary>
public sealed class GPhoto2Exception : Exception
{
    public int ErrorCode { get; }

    public GPhoto2Exception(string operation, int errorCode)
        : base($"{operation} failed with libgphoto2 error {errorCode}: {LibGPhoto2Native.GetErrorString(errorCode)}")
    {
        ErrorCode = errorCode;
    }

    public GPhoto2Exception(string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = -1;
    }
}
