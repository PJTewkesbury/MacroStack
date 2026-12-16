using System.Reflection;
using Cocona;
using MacroStack.Camera;
using MacroStack.Camera.Models;
using MacroStack.Imaging.Stacking;

PrintStartupBanner();

var builder = CoconaLiteApp.CreateBuilder();
var app = builder.Build();

static void PrintStartupBanner()
{
    var asm = Assembly.GetEntryAssembly();
    string name = "MacroStack CLI";
    string version = "0.0.0";
    string commit = "unknown";

    if (asm is not null)
    {
        string informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? version;
        int plus = informational.IndexOf('+');
        if (plus >= 0)
        {
            version = informational[..plus];
            commit = informational[(plus + 1)..];
        }
        else
        {
            version = informational;
        }

        if (commit.Length > 12) commit = commit[..12];
    }

    Console.WriteLine($"{name} v{version} ({commit})");
}

app.AddCommand("detect", async (CoconaAppContext ctx) =>
{
    var cameras = await LibGPhoto2CameraSession.DetectCamerasAsync(ctx.CancellationToken);
    if (cameras.Count == 0)
    {
        Console.WriteLine("No cameras detected. Check USB cable, camera power, and ensure gvfs-gphoto2 is disabled.");
        return;
    }

    Console.WriteLine($"Detected {cameras.Count} camera(s):");
    foreach (var cam in cameras)
    {
        Console.WriteLine($"  - {cam.Model} ({cam.Port})");
    }
});

app.AddCommand("info", async (
    [Option('p', Description = "Optional libgphoto2 port (e.g. usb:001,004)")] string? port,
    CoconaAppContext ctx) =>
{
    await using var session = new LibGPhoto2CameraSession();
    await session.ConnectAsync(port, ctx.CancellationToken);
    var canon = new CanonCameraAdapter(session);
    var status = await canon.GetStatusAsync(ctx.CancellationToken);

    Console.WriteLine($"Model:            {status.Model}");
    Console.WriteLine($"Port:             {status.Port}");
    Console.WriteLine($"Battery:          {status.BatteryLevel ?? "N/A"}");
    Console.WriteLine($"Capture Target:   {status.CaptureTarget ?? "N/A"}");
    Console.WriteLine($"Image Format:     {status.ImageFormat ?? "N/A"}");
    Console.WriteLine($"Live View Widget: {status.HasLiveViewWidget}");
    Console.WriteLine($"Manual Focus:     {status.HasManualFocusWidget} [{string.Join(", ", status.ManualFocusChoices)}]");
});

app.AddCommand("liveview", async (
    CoconaAppContext ctx,
    [Option('o', Description = "Output JPEG path for Live View preview")] string output = "liveview.jpg",
    [Option('p', Description = "Optional libgphoto2 port")] string? port = null) =>
{
    await using var session = new LibGPhoto2CameraSession();
    await session.ConnectAsync(port, ctx.CancellationToken);
    var canon = new CanonCameraAdapter(session);
    await canon.EnableLiveViewAsync(ctx.CancellationToken);

    byte[] jpg = await session.CaptureLiveViewPreviewAsync(ctx.CancellationToken);
    await File.WriteAllBytesAsync(output, jpg, ctx.CancellationToken);
    Console.WriteLine($"Saved Live View frame ({jpg.Length} bytes) to {output}");
});

app.AddCommand("jog", async (
    CoconaAppContext ctx,
    [Option('d', Description = "Focus direction: near or far")] string direction = "far",
    [Option('s', Description = "Step size: 1 (small), 2 (medium), 3 (large)")] int size = 1,
    [Option('c', Description = "Number of focus pulses")] int count = 1,
    [Option('p', Description = "Optional libgphoto2 port")] string? port = null,
    [Option(Description = "Optional JPEG path to save a Live View preview after jogging")] string? preview = null) =>
{
    FocusDirection dir = ParseDirection(direction);
    FocusStepSize stepSize = ParseStepSize(size);

    await using var session = new LibGPhoto2CameraSession();
    await session.ConnectAsync(port, ctx.CancellationToken);
    var canon = new CanonCameraAdapter(session);
    await canon.EnableLiveViewAsync(ctx.CancellationToken);

    Console.WriteLine($"Stepping {dir} (size {(int)stepSize}) x {count} on {session.Model}...");
    await canon.StepFocusAsync(dir, stepSize, count, interPulseDelayMs: 60, ctx.CancellationToken);

    if (!string.IsNullOrWhiteSpace(preview))
    {
        await Task.Delay(150, ctx.CancellationToken);
        byte[] jpg = await session.CaptureLiveViewPreviewAsync(ctx.CancellationToken);
        await File.WriteAllBytesAsync(preview, jpg, ctx.CancellationToken);
        Console.WriteLine($"Saved preview to {preview}");
    }
});

app.AddCommand("capture", async (
    CoconaAppContext ctx,
    [Option('n', Description = "Total frames to capture")] int frames = 20,
    [Option('d', Description = "Focus direction: near or far")] string direction = "far",
    [Option('s', Description = "Step size: 1 (small), 2 (medium), 3 (large)")] int size = 1,
    [Option('k', Description = "Focus pulses between frames")] int stepsPerFrame = 1,
    [Option('b', Description = "Backlash pre-wind pulses before frame 0")] int backlash = 0,
    [Option('w', Description = "Settle delay (ms) after focus step")] int settleMs = 250,
    [Option('o', Description = "Output directory for downloaded JPEGs and stack.json")] string outDir = "./stacks/latest",
    [Option('p', Description = "Optional libgphoto2 port")] string? port = null,
    [Option(Description = "Automatically switch RAW-only to RAW+Large Fine JPEG if needed")] bool autoFormat = true) =>
{
    var options = new StackCaptureOptions
    {
        FrameCount = frames,
        Direction = ParseDirection(direction),
        StepSize = ParseStepSize(size),
        PulsesPerFrame = stepsPerFrame,
        BacklashCompensationPulses = backlash,
        SettleDelayMs = settleMs,
        KeepRawOnCardDownloadJpegOnly = true,
        AutoEnsureRawPlusJpeg = autoFormat,
        OutputDirectory = outDir
    };

    await using var session = new LibGPhoto2CameraSession();
    await session.ConnectAsync(port, ctx.CancellationToken);

    var orchestrator = new StackCaptureOrchestrator(session);
    var progress = new Progress<StackCaptureProgress>(p =>
        Console.WriteLine($"[{p.CompletedFrames}/{p.TotalFrames}] {p.Message}"));

    StackManifest manifest = await orchestrator.CaptureStackAsync(options, progress, ctx.CancellationToken);
    Console.WriteLine($"Capture complete: {manifest.Frames.Count} JPEGs saved in {outDir} (RAW files retained on camera card).");
});

app.AddCommand("merge", async (
    CoconaAppContext ctx,
    [Option('i', Description = "Input directory of JPEGs or path to stack.json")] string input,
    [Option('o', Description = "Output stacked JPEG path")] string? output = null,
    [Option(Description = "Disable focus-breathing alignment")] bool noAlign = false,
    [Option(Description = "Disable automatic border cropping")] bool noCrop = false,
    [Option('q', Description = "Output JPEG quality (1-100)")] int quality = 95,
    [Option(Description = "Working tile size (default 512)")] int tileSize = 512) =>
{
    List<string> jpegs = await ResolveInputJpegsAsync(input, ctx.CancellationToken);
    string resolvedOut = output ?? Path.Combine(
        File.Exists(input) ? Path.GetDirectoryName(Path.GetFullPath(input))! : Path.GetFullPath(input),
        "stacked.jpg");

    var engine = new FocusStackEngine();
    var options = new FocusStackOptions
    {
        AlignFrames = !noAlign,
        AutoCropValidBorders = !noCrop,
        OutputJpegQuality = quality,
        TileSize = tileSize
    };

    var progress = new Progress<string>(msg => Console.WriteLine(msg));
    FocusStackResult result = await engine.MergeAsync(jpegs, resolvedOut, options, progress, ctx.CancellationToken);
    Console.WriteLine($"Merged {result.InputFrameCount} frames -> {result.OutputPath} ({result.OutputWidth}x{result.OutputHeight})");
    if (result.ProvenancePath is not null)
    {
        Console.WriteLine($"Tile provenance: {result.ProvenancePath}");
    }
});

app.AddCommand("run", async (
    CoconaAppContext ctx,
    [Option('n', Description = "Total frames to capture")] int frames = 20,
    [Option('d', Description = "Focus direction: near or far")] string direction = "far",
    [Option('s', Description = "Step size: 1 (small), 2 (medium), 3 (large)")] int size = 1,
    [Option('k', Description = "Focus pulses between frames")] int stepsPerFrame = 1,
    [Option('b', Description = "Backlash pre-wind pulses before frame 0")] int backlash = 0,
    [Option('w', Description = "Settle delay (ms) after focus step")] int settleMs = 250,
    [Option('o', Description = "Output directory for session")] string outDir = "./stacks/latest",
    [Option('p', Description = "Optional libgphoto2 port")] string? port = null,
    [Option('q', Description = "Output JPEG quality (1-100)")] int quality = 95) =>
{
    var captureOptions = new StackCaptureOptions
    {
        FrameCount = frames,
        Direction = ParseDirection(direction),
        StepSize = ParseStepSize(size),
        PulsesPerFrame = stepsPerFrame,
        BacklashCompensationPulses = backlash,
        SettleDelayMs = settleMs,
        KeepRawOnCardDownloadJpegOnly = true,
        AutoEnsureRawPlusJpeg = true,
        OutputDirectory = outDir
    };

    StackManifest manifest;
    await using (var session = new LibGPhoto2CameraSession())
    {
        await session.ConnectAsync(port, ctx.CancellationToken);
        var orchestrator = new StackCaptureOrchestrator(session);
        var capProgress = new Progress<StackCaptureProgress>(p =>
            Console.WriteLine($"[Capture {p.CompletedFrames}/{p.TotalFrames}] {p.Message}"));
        manifest = await orchestrator.CaptureStackAsync(captureOptions, capProgress, ctx.CancellationToken);
    }

    var jpegs = manifest.Frames
        .Select(f => f.LocalJpegPath)
        .Where(p => !string.IsNullOrEmpty(p))
        .Cast<string>()
        .ToList();

    string stackedPath = Path.Combine(outDir, "stacked.jpg");
    var engine = new FocusStackEngine();
    var mergeProgress = new Progress<string>(msg => Console.WriteLine($"[Merge] {msg}"));
    FocusStackResult result = await engine.MergeAsync(
        jpegs,
        stackedPath,
        new FocusStackOptions { OutputJpegQuality = quality },
        mergeProgress,
        ctx.CancellationToken);

    manifest.MergedOutputPath = result.OutputPath;
    await StackCaptureOrchestrator.SaveManifestAsync(Path.Combine(outDir, "stack.json"), manifest, ctx.CancellationToken);
    Console.WriteLine($"Done! Stacked output: {result.OutputPath} ({result.OutputWidth}x{result.OutputHeight})");
});

await app.RunAsync();

static FocusDirection ParseDirection(string value) =>
    value.Trim().ToLowerInvariant() switch
    {
        "near" or "n" => FocusDirection.Near,
        "far" or "f" => FocusDirection.Far,
        _ => throw new ArgumentException($"Invalid direction '{value}'. Use 'near' or 'far'.")
    };

static FocusStepSize ParseStepSize(int size) =>
    size switch
    {
        1 => FocusStepSize.Small,
        2 => FocusStepSize.Medium,
        3 => FocusStepSize.Large,
        _ => throw new ArgumentException($"Invalid step size {size}. Use 1, 2, or 3.")
    };

static async Task<List<string>> ResolveInputJpegsAsync(string input, CancellationToken ct)
{
    if (File.Exists(input) && input.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
        StackManifest manifest = await StackCaptureOrchestrator.LoadManifestAsync(input, ct);
        return manifest.Frames
            .Select(f => f.LocalJpegPath)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Cast<string>()
            .ToList();
    }

    if (!Directory.Exists(input))
    {
        throw new DirectoryNotFoundException($"Input directory or manifest not found: {input}");
    }

    List<string> files = Directory.EnumerateFiles(input)
        .Where(f => (f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                 && !Path.GetFileName(f).Equals("stacked.jpg", StringComparison.OrdinalIgnoreCase))
        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (files.Count == 0)
    {
        throw new InvalidOperationException($"No JPEG frames found in {input}");
    }

    return files;
}
