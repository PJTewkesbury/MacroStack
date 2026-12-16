using System.Text.Json;
using MacroStack.Camera.Models;

namespace MacroStack.Camera;

/// <summary>
/// Orchestrates an automated focus-stack capture run over a persistent camera session:
/// engages Live View, enforces card retention for RAW + JPEG downloads, compensates lens
/// backlash, steps focus between frames, and persists stack.json incrementally.
/// </summary>
public sealed class StackCaptureOrchestrator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly ICameraSession _session;
    private readonly CanonCameraAdapter _canon;

    public StackCaptureOrchestrator(ICameraSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _canon = new CanonCameraAdapter(session);
    }

    public async Task<StackManifest> CaptureStackAsync(
        StackCaptureOptions options,
        IProgress<StackCaptureProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.FrameCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameCount must be at least 1.");
        }
        if (options.PulsesPerFrame < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "PulsesPerFrame cannot be negative.");
        }

        Directory.CreateDirectory(options.OutputDirectory);

        if (options.KeepRawOnCardDownloadJpegOnly)
        {
            await _canon.EnsureMemoryCardTargetAsync(cancellationToken).ConfigureAwait(false);
            await _canon.EnsureJpegEnabledAsync(options.AutoEnsureRawPlusJpeg, cancellationToken).ConfigureAwait(false);
        }

        await _canon.EnableLiveViewAsync(cancellationToken).ConfigureAwait(false);

        if (options.BacklashCompensationPulses > 0)
        {
            FocusDirection opposite = options.Direction == FocusDirection.Far
                ? FocusDirection.Near
                : FocusDirection.Far;

            progress?.Report(new StackCaptureProgress(0, options.FrameCount,
                $"Applying backlash pre-wind ({options.BacklashCompensationPulses} pulses)..."));

            await _canon.StepFocusAsync(
                opposite,
                options.StepSize,
                options.BacklashCompensationPulses,
                options.InterPulseDelayMs,
                cancellationToken).ConfigureAwait(false);

            await Task.Delay(Math.Max(100, options.SettleDelayMs), cancellationToken).ConfigureAwait(false);

            await _canon.StepFocusAsync(
                options.Direction,
                options.StepSize,
                options.BacklashCompensationPulses,
                options.InterPulseDelayMs,
                cancellationToken).ConfigureAwait(false);

            if (options.SettleDelayMs > 0)
            {
                await Task.Delay(options.SettleDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        var manifest = new StackManifest
        {
            CameraModel = _session.Model,
            CameraPort = _session.Port,
            StartedAtUtc = DateTimeOffset.UtcNow,
            Direction = options.Direction,
            StepSize = options.StepSize,
            PulsesPerFrame = options.PulsesPerFrame,
            PlannedFrames = options.FrameCount
        };

        string manifestPath = Path.Combine(options.OutputDirectory, "stack.json");
        await SaveManifestAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);

        int cumulativePulses = 0;

        for (int i = 0; i < options.FrameCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (i > 0)
            {
                // Canon EOS disables Live View after an eosremoterelease capture, so
                // manualfocusdrive would silently no-op. Re-wake LV (preview capture
                // is what actually restarts the buffer stream) before the focus step.
                await _canon.EnableLiveViewAsync(wakeWithPreview: true, cancellationToken).ConfigureAwait(false);

                if (options.PulsesPerFrame > 0)
                {
                    await _canon.StepFocusAsync(
                        options.Direction,
                        options.StepSize,
                        options.PulsesPerFrame,
                        options.InterPulseDelayMs,
                        cancellationToken).ConfigureAwait(false);

                    cumulativePulses += options.PulsesPerFrame;

                    if (options.SettleDelayMs > 0)
                    {
                        await Task.Delay(options.SettleDelayMs, cancellationToken).ConfigureAwait(false);
                    }
                }

                // The focus-drive itself tends to kill the LV buffer stream again on
                // the 7D Mk II; kick a fresh preview right before the trigger so the
                // shot actually fires.
                await _canon.EnableLiveViewAsync(wakeWithPreview: true, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(new StackCaptureProgress(i, options.FrameCount,
                $"Capturing frame {i + 1}/{options.FrameCount} (pulse offset {cumulativePulses})..."));

            IReadOnlyList<CameraFilePathInfo> generatedFiles =
                await _session.TriggerCaptureAndWaitAsync(options.CaptureTimeoutMs, cancellationToken)
                    .ConfigureAwait(false);

            CameraFilePathInfo? jpegFile = generatedFiles.FirstOrDefault(f => f.IsJpeg);
            if (jpegFile is null)
            {
                string found = string.Join(", ", generatedFiles.Select(f => f.FullCardPath));
                throw new InvalidOperationException(
                    $"Frame {i + 1} did not produce a JPEG file (camera emitted: [{found}]). " +
                    "Ensure camera is set to RAW + Large Fine JPEG (or JPEG) with capturetarget=Memory card.");
            }

            string localJpegPath = Path.Combine(options.OutputDirectory, $"frame_{i:D4}.jpg");
            await _session.DownloadFileAsync(jpegFile, localJpegPath, cancellationToken).ConfigureAwait(false);

            // Keep RAW (.CR2/.CR3) untouched on the camera CF/SD card.
            if (options.DeleteDownloadedJpegFromCard && !jpegFile.IsRaw)
            {
                await _session.DeleteFileAsync(jpegFile, cancellationToken).ConfigureAwait(false);
            }

            var record = new CapturedFrameRecord(
                FrameIndex: i,
                CumulativePulses: cumulativePulses,
                LocalJpegPath: localJpegPath,
                CardFilePaths: generatedFiles.Select(f => f.FullCardPath).ToArray(),
                CapturedAtUtc: DateTimeOffset.UtcNow);

            manifest.Frames.Add(record);
            await SaveManifestAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);

            progress?.Report(new StackCaptureProgress(i + 1, options.FrameCount,
                $"Saved {Path.GetFileName(localJpegPath)} (RAW retained on card)",
                record));
        }

        manifest.CompletedAtUtc = DateTimeOffset.UtcNow;
        await SaveManifestAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);
        return manifest;
    }

    public static async Task SaveManifestAsync(string manifestPath, StackManifest manifest, CancellationToken cancellationToken = default)
    {
        string tempPath = manifestPath + ".tmp";
        string json = JsonSerializer.Serialize(manifest, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, manifestPath, overwrite: true);
    }

    public static async Task<StackManifest> LoadManifestAsync(string manifestPath, CancellationToken cancellationToken = default)
    {
        string json = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<StackManifest>(json, JsonOptions)
            ?? throw new InvalidDataException($"Could not deserialize manifest at {manifestPath}");
    }
}
