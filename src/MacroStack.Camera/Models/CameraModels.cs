namespace MacroStack.Camera.Models;

/// <summary>
/// Direction of relative Canon EOS manualfocusdrive focus movement.
/// </summary>
public enum FocusDirection
{
    Near = 0,
    Far = 1
}

/// <summary>
/// Canon EOS PTP discrete focus step magnitude (1 = smallest, 3 = largest).
/// </summary>
public enum FocusStepSize
{
    Small = 1,
    Medium = 2,
    Large = 3
}

/// <summary>
/// Identifies a camera detected over USB by libgphoto2.
/// </summary>
public sealed record DetectedCamera(string Model, string Port);

/// <summary>
/// Represents a file created on camera storage during capture.
/// </summary>
public sealed record CameraFilePathInfo(string Folder, string FileName)
{
    public string FullCardPath => Folder.EndsWith('/') ? $"{Folder}{FileName}" : $"{Folder}/{FileName}";
    public bool IsJpeg => FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                       || FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
    public bool IsRaw => FileName.EndsWith(".cr2", StringComparison.OrdinalIgnoreCase)
                      || FileName.EndsWith(".cr3", StringComparison.OrdinalIgnoreCase)
                      || FileName.EndsWith(".raw", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Metadata describing a camera configuration widget queried from libgphoto2.
/// </summary>
public sealed record CameraWidgetInfo(
    string Name,
    string Label,
    CameraWidgetType Type,
    string? StringValue,
    int? IntValue,
    float? FloatValue,
    IReadOnlyList<string> Choices);

public enum CameraWidgetType
{
    Window = 0,
    Section = 1,
    Text = 2,
    Range = 3,
    Toggle = 4,
    Radio = 5,
    Menu = 6,
    Button = 7,
    Date = 8
}

/// <summary>
/// Canon-specific capability & status snapshot queried when connecting.
/// </summary>
public sealed record CanonCameraStatus(
    string Model,
    string Port,
    string? BatteryLevel,
    string? CaptureTarget,
    string? ImageFormat,
    bool HasLiveViewWidget,
    bool HasManualFocusWidget,
    IReadOnlyList<string> ManualFocusChoices);

/// <summary>
/// Configuration for executing an automated focus-stack capture sequence.
/// </summary>
public sealed record StackCaptureOptions
{
    /// <summary>Total number of frames to capture.</summary>
    public int FrameCount { get; init; } = 20;

    /// <summary>Direction to move focus between frames.</summary>
    public FocusDirection Direction { get; init; } = FocusDirection.Far;

    /// <summary>Step pulse size (1 = finest, 2 = medium, 3 = coarse).</summary>
    public FocusStepSize StepSize { get; init; } = FocusStepSize.Small;

    /// <summary>Number of discrete focus pulses sent between adjacent frames.</summary>
    public int PulsesPerFrame { get; init; } = 1;

    /// <summary>
    /// Optional backlash pre-wind pulses: steps backward then forward by this count before Frame 0
    /// to take up lens helicoid/gear backlash when starting near a focus boundary.
    /// </summary>
    public int BacklashCompensationPulses { get; init; } = 0;

    /// <summary>Delay after stepping focus before triggering the shutter (ms) for USM + tripod settling.</summary>
    public int SettleDelayMs { get; init; } = 250;

    /// <summary>Delay between focus pulses when sending multiple pulses per frame (ms).</summary>
    public int InterPulseDelayMs { get; init; } = 60;

    /// <summary>Timeout waiting for camera capture + file events (ms).</summary>
    public int CaptureTimeoutMs { get; init; } = 15000;

    /// <summary>
    /// When true, ensures camera capture target is set to Memory card and keeps RAW files
    /// untouched on the camera CF/SD card, downloading only JPEG files to the Pi.
    /// </summary>
    public bool KeepRawOnCardDownloadJpegOnly { get; init; } = true;

    /// <summary>
    /// If true and the camera exposes an imageformat widget currently set to RAW-only,
    /// attempt to switch it to a RAW + Large Fine JPEG mode automatically.
    /// </summary>
    public bool AutoEnsureRawPlusJpeg { get; init; } = true;

    /// <summary>
    /// If true, delete downloaded JPEG files from the camera card after verifying transfer
    /// (RAW files are NEVER deleted). Default is false to preserve card backups.
    /// </summary>
    public bool DeleteDownloadedJpegFromCard { get; init; } = false;

    /// <summary>Output folder on the Raspberry Pi where downloaded JPEGs and stack.json are written.</summary>
    public required string OutputDirectory { get; init; }
}

/// <summary>
/// Records a single captured frame in a stack session.
/// </summary>
public sealed record CapturedFrameRecord(
    int FrameIndex,
    int CumulativePulses,
    string? LocalJpegPath,
    IReadOnlyList<string> CardFilePaths,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Persisted stack capture manifest written to stack.json for recovery and downstream merging.
/// </summary>
public sealed record StackManifest
{
    public string CameraModel { get; init; } = "";
    public string CameraPort { get; init; } = "";
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public FocusDirection Direction { get; init; }
    public FocusStepSize StepSize { get; init; }
    public int PulsesPerFrame { get; init; }
    public int PlannedFrames { get; init; }
    public List<CapturedFrameRecord> Frames { get; init; } = [];
    public string? MergedOutputPath { get; set; }
}

/// <summary>
/// Live progress update emitted during stack capture.
/// </summary>
public sealed record StackCaptureProgress(
    int CompletedFrames,
    int TotalFrames,
    string Message,
    CapturedFrameRecord? LatestFrame = null);
