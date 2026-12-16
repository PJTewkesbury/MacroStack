using MacroStack.Camera.Models;

namespace MacroStack.Camera;

/// <summary>
/// Represents a persistent USB session with a connected Canon EOS camera.
/// </summary>
public interface ICameraSession : IAsyncDisposable
{
    bool IsConnected { get; }
    string Model { get; }
    string Port { get; }

    Task ConnectAsync(string? port = null, CancellationToken cancellationToken = default);
    Task<CameraWidgetInfo?> GetWidgetAsync(string widgetName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CameraWidgetInfo>> ListAllWidgetsAsync(CancellationToken cancellationToken = default);
    Task SetWidgetValueAsync(string widgetName, string value, CancellationToken cancellationToken = default);
    Task SetWidgetToggleAsync(string widgetName, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures a single Live View preview JPEG frame from the camera.
    /// Calling this on Canon EOS also engages Live View if not already active.
    /// </summary>
    Task<byte[]> CaptureLiveViewPreviewAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Triggers a shutter release and waits for all generated card files (e.g., .CR2 and .JPG)
    /// until capture completes.
    /// </summary>
    Task<IReadOnlyList<CameraFilePathInfo>> TriggerCaptureAndWaitAsync(
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a single file from the camera card to a local file path.
    /// </summary>
    Task DownloadFileAsync(CameraFilePathInfo remoteFile, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a single file from the camera card.
    /// </summary>
    Task DeleteFileAsync(CameraFilePathInfo remoteFile, CancellationToken cancellationToken = default);
}
