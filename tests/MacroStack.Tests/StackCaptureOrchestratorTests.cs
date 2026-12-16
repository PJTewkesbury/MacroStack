using MacroStack.Camera;
using MacroStack.Camera.Models;

namespace MacroStack.Tests;

public sealed class StackCaptureOrchestratorTests
{
    private sealed class FakeCanonSession : ICameraSession
    {
        private int _shotIndex;
        public List<string> Operations { get; } = [];
        public List<CameraFilePathInfo> DownloadedFiles { get; } = [];
        public List<CameraFilePathInfo> DeletedFiles { get; } = [];

        public string CaptureTargetValue { get; set; } = "Internal RAM";
        public string ImageFormatValue { get; set; } = "RAW";
        public bool EmitRawAndJpeg { get; set; } = true;

        public bool IsConnected { get; private set; } = true;
        public string Model => "Canon EOS 5D Mark IV";
        public string Port => "usb:001,002";

        public Task ConnectAsync(string? port = null, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<CameraWidgetInfo?> GetWidgetAsync(string widgetName, CancellationToken cancellationToken = default)
        {
            CameraWidgetInfo? widget = widgetName switch
            {
                "capturetarget" => new CameraWidgetInfo(
                    "capturetarget", "Capture Target", CameraWidgetType.Radio,
                    CaptureTargetValue, null, null, ["Internal RAM", "Memory card"]),
                "imageformat" => new CameraWidgetInfo(
                    "imageformat", "Image Format", CameraWidgetType.Radio,
                    ImageFormatValue, null, null, ["RAW", "RAW + Large Fine JPEG", "Large Fine JPEG"]),
                "eosviewfinder" => new CameraWidgetInfo(
                    "eosviewfinder", "Canon EOS Viewfinder", CameraWidgetType.Toggle,
                    "0", 0, null, []),
                "manualfocusdrive" => new CameraWidgetInfo(
                    "manualfocusdrive", "Drive Focus", CameraWidgetType.Radio,
                    "None", null, null, ["Near 1", "Near 2", "Near 3", "None", "Far 1", "Far 2", "Far 3"]),
                _ => null
            };
            return Task.FromResult(widget);
        }

        public Task<IReadOnlyList<CameraWidgetInfo>> ListAllWidgetsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CameraWidgetInfo>>([]);

        public Task SetWidgetValueAsync(string widgetName, string value, CancellationToken cancellationToken = default)
        {
            Operations.Add($"set:{widgetName}={value}");
            if (widgetName == "capturetarget") CaptureTargetValue = value;
            if (widgetName == "imageformat") ImageFormatValue = value;
            return Task.CompletedTask;
        }

        public Task SetWidgetToggleAsync(string widgetName, bool enabled, CancellationToken cancellationToken = default)
        {
            Operations.Add($"toggle:{widgetName}={(enabled ? 1 : 0)}");
            return Task.CompletedTask;
        }

        public Task<byte[]> CaptureLiveViewPreviewAsync(CancellationToken cancellationToken = default)
        {
            Operations.Add("preview");
            return Task.FromResult(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        }

        public Task<IReadOnlyList<CameraFilePathInfo>> TriggerCaptureAndWaitAsync(
            int timeoutMs = 15000,
            CancellationToken cancellationToken = default)
        {
            _shotIndex++;
            Operations.Add($"capture:{_shotIndex}");

            var files = new List<CameraFilePathInfo>
            {
                new("/store_00020001/DCIM/100EOS5D", $"IMG_{_shotIndex:D4}.CR2")
            };
            if (EmitRawAndJpeg)
            {
                files.Add(new("/store_00020001/DCIM/100EOS5D", $"IMG_{_shotIndex:D4}.JPG"));
            }

            return Task.FromResult<IReadOnlyList<CameraFilePathInfo>>(files);
        }

        public async Task DownloadFileAsync(CameraFilePathInfo remoteFile, string destinationPath, CancellationToken cancellationToken = default)
        {
            DownloadedFiles.Add(remoteFile);
            Operations.Add($"download:{remoteFile.FileName}");
            await File.WriteAllBytesAsync(destinationPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }, cancellationToken);
        }

        public Task DeleteFileAsync(CameraFilePathInfo remoteFile, CancellationToken cancellationToken = default)
        {
            DeletedFiles.Add(remoteFile);
            Operations.Add($"delete:{remoteFile.FileName}");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CaptureStack_KeepsRawOnCard_DownloadsJpegOnly_AndSavesManifest()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"macrostack_test_{Guid.NewGuid():N}");
        try
        {
            await using var session = new FakeCanonSession();
            var orchestrator = new StackCaptureOrchestrator(session);

            var options = new StackCaptureOptions
            {
                FrameCount = 3,
                Direction = FocusDirection.Far,
                StepSize = FocusStepSize.Small,
                PulsesPerFrame = 2,
                BacklashCompensationPulses = 2,
                SettleDelayMs = 1,
                InterPulseDelayMs = 1,
                KeepRawOnCardDownloadJpegOnly = true,
                AutoEnsureRawPlusJpeg = true,
                DeleteDownloadedJpegFromCard = false,
                OutputDirectory = tempDir
            };

            StackManifest manifest = await orchestrator.CaptureStackAsync(options);

            // Configured memory card + RAW+Large Fine JPEG + Live View
            Assert.Equal("Memory card", session.CaptureTargetValue);
            Assert.Equal("RAW + Large Fine JPEG", session.ImageFormatValue);
            Assert.Contains("toggle:eosviewfinder=1", session.Operations);

            // Backlash pre-wind: 2 Near then 2 Far before frame 0
            int nearIdx = session.Operations.IndexOf("set:manualfocusdrive=Near 1");
            int cap1Idx = session.Operations.IndexOf("capture:1");
            Assert.True(nearIdx >= 0 && nearIdx < cap1Idx);

            // Only .JPG files were downloaded; .CR2 files were NEVER downloaded or deleted
            Assert.Equal(3, session.DownloadedFiles.Count);
            Assert.All(session.DownloadedFiles, f => Assert.True(f.IsJpeg));
            Assert.Empty(session.DeletedFiles);

            // Manifest saved & lists both CR2 and JPG card paths
            string manifestPath = Path.Combine(tempDir, "stack.json");
            Assert.True(File.Exists(manifestPath));
            StackManifest reloaded = await StackCaptureOrchestrator.LoadManifestAsync(manifestPath);
            Assert.Equal(3, reloaded.Frames.Count);
            Assert.Equal(0, reloaded.Frames[0].CumulativePulses);
            Assert.Equal(2, reloaded.Frames[1].CumulativePulses);
            Assert.Equal(4, reloaded.Frames[2].CumulativePulses);
            Assert.All(reloaded.Frames, f => Assert.Contains(f.CardFilePaths, p => p.EndsWith(".CR2")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CaptureStack_ThrowsHelpfulError_WhenNoJpegEmitted()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"macrostack_test_{Guid.NewGuid():N}");
        try
        {
            await using var session = new FakeCanonSession { EmitRawAndJpeg = false };
            var orchestrator = new StackCaptureOrchestrator(session);

            var options = new StackCaptureOptions
            {
                FrameCount = 2,
                SettleDelayMs = 0,
                OutputDirectory = tempDir
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.CaptureStackAsync(options));
            Assert.Contains("did not produce a JPEG", ex.Message);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
