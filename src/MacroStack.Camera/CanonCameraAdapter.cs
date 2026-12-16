using MacroStack.Camera.Models;

namespace MacroStack.Camera;

/// <summary>
/// Canon EOS capability and focus/capture helper that handles widget differences
/// across Canon 7D Mk II (DIGIC 6) and Canon 5D Mk IV (DIGIC 6+).
/// </summary>
public sealed class CanonCameraAdapter
{
    private static readonly string[] ImageFormatWidgetNames = ["imageformat", "imageformatsd", "imageformatcf"];
    private static readonly string[] LiveViewWidgetNames = ["eosviewfinder", "viewfinder"];

    private readonly ICameraSession _session;

    public CanonCameraAdapter(ICameraSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public async Task<CanonCameraStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var battery = await _session.GetWidgetAsync("batterylevel", cancellationToken).ConfigureAwait(false);
        var captureTarget = await _session.GetWidgetAsync("capturetarget", cancellationToken).ConfigureAwait(false);
        var imageFormat = await FindFirstWidgetAsync(ImageFormatWidgetNames, cancellationToken).ConfigureAwait(false);
        var liveView = await FindFirstWidgetAsync(LiveViewWidgetNames, cancellationToken).ConfigureAwait(false);
        var manualFocus = await _session.GetWidgetAsync("manualfocusdrive", cancellationToken).ConfigureAwait(false);

        return new CanonCameraStatus(
            _session.Model,
            _session.Port,
            battery?.StringValue,
            captureTarget?.StringValue,
            imageFormat?.StringValue,
            liveView is not null,
            manualFocus is not null,
            manualFocus?.Choices ?? []);
    }

    /// <summary>
    /// Ensures Live View is active so Canon EOS accepts manualfocusdrive commands
    /// and holds the mirror up to minimize macro vibration.
    /// </summary>
    public Task EnableLiveViewAsync(CancellationToken cancellationToken = default) =>
        EnableLiveViewAsync(wakeWithPreview: true, cancellationToken);

    /// <summary>
    /// Re-arms Live View between frames. Canon EOS bodies (notably 7D Mk II) drop LV
    /// after an eosremoterelease capture; without re-enabling it, the next release
    /// silently no-ops and manualfocusdrive becomes a no-op too.
    /// </summary>
    public async Task EnableLiveViewAsync(bool wakeWithPreview, CancellationToken cancellationToken = default)
    {
        var lvWidget = await FindFirstWidgetAsync(LiveViewWidgetNames, cancellationToken).ConfigureAwait(false);
        bool toggledOn = false;
        if (lvWidget is not null)
        {
            if (lvWidget.Type == CameraWidgetType.Toggle)
            {
                if (lvWidget.IntValue != 1)
                {
                    await _session.SetWidgetToggleAsync(lvWidget.Name, true, cancellationToken).ConfigureAwait(false);
                    toggledOn = true;
                }
            }
            else if (lvWidget.Choices.Count > 0)
            {
                string? onChoice = lvWidget.Choices.FirstOrDefault(c =>
                    c.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                    c.Contains("on", StringComparison.OrdinalIgnoreCase) ||
                    c.Contains("pc", StringComparison.OrdinalIgnoreCase));
                if (onChoice is not null &&
                    !string.Equals(lvWidget.StringValue, onChoice, StringComparison.OrdinalIgnoreCase))
                {
                    await _session.SetWidgetValueAsync(lvWidget.Name, onChoice, cancellationToken).ConfigureAwait(false);
                    toggledOn = true;
                }
            }
        }

        // Canon needs a beat after eosviewfinder=1 before the preview endpoint is ready.
        if (toggledOn)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        if (!wakeWithPreview)
        {
            return;
        }

        // Capturing one preview frame wakes the Canon EOS mirror/LV pipeline.
        // The first attempt right after toggling LV occasionally returns -7 (I/O problem);
        // treat the wake-up as best-effort with a short retry.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                _ = await _session.CaptureLiveViewPreviewAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (GPhoto2Exception) when (attempt < 2)
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Ensures capturetarget is set to the camera's Memory card so RAW files remain on CF/SD cards.
    /// </summary>
    public async Task EnsureMemoryCardTargetAsync(CancellationToken cancellationToken = default)
    {
        var widget = await _session.GetWidgetAsync("capturetarget", cancellationToken).ConfigureAwait(false);
        if (widget is null)
        {
            return;
        }

        string? cardChoice = widget.Choices.FirstOrDefault(c =>
            c.Contains("card", StringComparison.OrdinalIgnoreCase));

        if (cardChoice is not null &&
            !string.Equals(widget.StringValue, cardChoice, StringComparison.OrdinalIgnoreCase))
        {
            await _session.SetWidgetValueAsync(widget.Name, cardChoice, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Verifies that the camera will produce JPEG files (e.g. RAW + Large Fine JPEG),
    /// optionally switching from RAW-only if requested and supported by the widget.
    /// </summary>
    public async Task<string?> EnsureJpegEnabledAsync(bool autoSwitchRawPlusJpeg, CancellationToken cancellationToken = default)
    {
        var widget = await FindFirstWidgetAsync(ImageFormatWidgetNames, cancellationToken).ConfigureAwait(false);
        if (widget is null)
        {
            return null;
        }

        string current = widget.StringValue ?? string.Empty;
        if (FormatProducesJpeg(current))
        {
            return current;
        }

        if (!autoSwitchRawPlusJpeg)
        {
            throw new InvalidOperationException(
                $"Camera image format '{current}' does not appear to produce JPEG files. Set camera to RAW + Large Fine JPEG.");
        }

        string? preferred = SelectPreferredRawPlusJpegChoice(widget.Choices);
        if (preferred is null)
        {
            throw new InvalidOperationException(
                $"Camera image format '{current}' does not produce JPEG files and no RAW+JPEG choice was found in [{string.Join(", ", widget.Choices)}].");
        }

        await _session.SetWidgetValueAsync(widget.Name, preferred, cancellationToken).ConfigureAwait(false);
        return preferred;
    }

    /// <summary>
    /// Sends one or more discrete manualfocusdrive steps in the active Live View session.
    /// Note: Lens AF/MF switch MUST be set to AF.
    /// </summary>
    public async Task StepFocusAsync(
        FocusDirection direction,
        FocusStepSize stepSize,
        int pulseCount = 1,
        int interPulseDelayMs = 60,
        CancellationToken cancellationToken = default)
    {
        if (pulseCount <= 0)
        {
            return;
        }

        var widget = await _session.GetWidgetAsync("manualfocusdrive", cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Camera does not expose 'manualfocusdrive'. Ensure Live View is active and a Canon EOS camera is connected.");

        string choice = ResolveFocusChoice(widget.Choices, direction, stepSize);

        for (int i = 0; i < pulseCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _session.SetWidgetValueAsync("manualfocusdrive", choice, cancellationToken).ConfigureAwait(false);

            if (i + 1 < pulseCount && interPulseDelayMs > 0)
            {
                await Task.Delay(interPulseDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static bool FormatProducesJpeg(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return format.Contains("JPEG", StringComparison.OrdinalIgnoreCase)
            || format.Contains("JPG", StringComparison.OrdinalIgnoreCase)
            || format.Contains("+ L", StringComparison.OrdinalIgnoreCase)
            || format.Contains("+ M", StringComparison.OrdinalIgnoreCase)
            || format.Contains("+ S", StringComparison.OrdinalIgnoreCase)
            || format.Contains("Fine", StringComparison.OrdinalIgnoreCase)
            || format.Contains("Normal", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? SelectPreferredRawPlusJpegChoice(IReadOnlyList<string> choices)
    {
        // Prefer RAW + Large Fine JPEG (keeping RAW on card, merging full-res JPEG on Pi)
        string? rawLargeFine = choices.FirstOrDefault(c =>
            c.Contains("RAW", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("Large", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("Fine", StringComparison.OrdinalIgnoreCase));
        if (rawLargeFine is not null)
        {
            return rawLargeFine;
        }

        string? rawPlusL = choices.FirstOrDefault(c =>
            c.Contains("RAW", StringComparison.OrdinalIgnoreCase) &&
            (c.Contains("+ L", StringComparison.OrdinalIgnoreCase) || c.Contains("+L", StringComparison.OrdinalIgnoreCase)));
        if (rawPlusL is not null)
        {
            return rawPlusL;
        }

        return choices.FirstOrDefault(c =>
            c.Contains("RAW", StringComparison.OrdinalIgnoreCase) && FormatProducesJpeg(c));
    }

    internal static string ResolveFocusChoice(
        IReadOnlyList<string> availableChoices,
        FocusDirection direction,
        FocusStepSize stepSize)
    {
        string expected = $"{(direction == FocusDirection.Near ? "Near" : "Far")} {(int)stepSize}";
        string? match = availableChoices.FirstOrDefault(c =>
            string.Equals(c, expected, StringComparison.OrdinalIgnoreCase));

        return match ?? expected;
    }

    private async Task<CameraWidgetInfo?> FindFirstWidgetAsync(string[] names, CancellationToken cancellationToken)
    {
        foreach (string name in names)
        {
            var widget = await _session.GetWidgetAsync(name, cancellationToken).ConfigureAwait(false);
            if (widget is not null)
            {
                return widget;
            }
        }
        return null;
    }
}
