# MacroStack Architecture

How the code is organised and why. The field manual lives in [CLI_USER_GUIDE.md](CLI_USER_GUIDE.md); this document is for people who want to read or change the code.

---

## 1. Projects

```
src/
  MacroStack.Camera/      Canon EOS USB driver + stack-capture orchestration
  MacroStack.Imaging/     Out-of-core focus-stacking engine + alignment + EXIF
  MacroStack.Cli/         Cocona command-line front end (entry point)
tests/
  MacroStack.Tests/       xUnit coverage of the Canon adapter and imaging code
scripts/
  publish-arm64.ps1       Version-bumping, commit-stamping linux-arm64 publish
  setup-pi-zero-2w.sh     One-shot Pi Zero 2W host prep
version.txt               MAJOR.MINOR.PATCH.BUILD, bumped by publish-arm64.ps1
```

Nothing in `MacroStack.Imaging` talks to `libgphoto2`; nothing in `MacroStack.Camera` talks to SkiaSharp. The CLI composes them.

---

## 2. MacroStack.Camera

### 2.1 `LibGPhoto2Native` — the P/Invoke surface

Direct `DllImport` bindings for the subset of `libgphoto2` / `libgphoto2_port` that MacroStack uses. A static `NativeLibrary.SetDllImportResolver` resolves `libgphoto2` → `libgphoto2.so.6` on the Pi and `libgphoto2_port` → `libgphoto2_port.so.12`. Error-code strings go through `gp_result_as_string`, which lives in `libgphoto2` (not the port library — getting that wrong raises `EntryPointNotFoundException` instead of a useful message).

Negative return codes are converted to `GPhoto2Exception` via `ThrowIfError(result, operation)` so the stack trace always names the C call that failed.

### 2.2 `LibGPhoto2CameraSession` — the one USB session

A single `LibGPhoto2CameraSession` holds the `gp_context` + `gp_camera` for the lifetime of a CLI command. Every USB call is serialised by a `SemaphoreSlim _usbLock` because `libgphoto2` is not thread-safe per camera and we also want Live View preview, focus drive, and shutter release to interleave deterministically.

Key operations:

| Public method | What it does over PTP |
|---|---|
| `DetectCamerasAsync` | `gp_camera_autodetect` into a `CameraList` |
| `ConnectAsync` | `gp_camera_new`, optional `gp_camera_set_port_info`, then `gp_camera_init` |
| `GetWidgetAsync` / `ListAllWidgetsAsync` | `gp_camera_get_single_config` with a full-tree fallback via `gp_camera_get_config` |
| `SetWidgetValueAsync` | type-aware `gp_widget_set_value*` + `gp_camera_set_single_config` |
| `CaptureLiveViewPreviewAsync` | `gp_camera_capture_preview` → copy bytes out of the returned `CameraFile` |
| `TriggerCaptureAndWaitAsync` | fire the shutter and collect the resulting `FILE_ADDED` events |
| `DownloadFileAsync` / `DeleteFileAsync` | `gp_camera_file_get` / `gp_camera_file_delete` |

### 2.3 Canon release path — why we don't use `gp_camera_trigger_capture`

On Canon EOS bodies with Live View running, `gp_camera_trigger_capture` collides with the LV bulk stream and returns `-110 GP_ERROR_IO_IN_PROGRESS`. The driver prefers the Canon-native `eosremoterelease` widget instead and falls back to `gp_camera_trigger_capture` only on bodies that don't expose it.

`TryTriggerEosRemoteRelease` walks the `eosremoterelease` choice list and picks, in order of preference:

1. **`Press Full` → `Release Full`** — fires the shutter **without running autofocus**. This is the right path for focus stacking because we drive focus manually and AF either stalls for tens of seconds in a macro scene or silently fails.
2. **`Immediate`** — press + release with AF. Only used if the Press/Release pair isn't exposed.

Behaviour notes we had to code around:

- **Canon drops Live View after every capture.** On the 7D Mk II you *must* re-enable `eosviewfinder` **and** issue a `gp_camera_capture_preview` between frames. Toggling the widget alone is a no-op because `libgphoto2`'s cached widget state reports LV as "on" while Canon's real state is dormant. Only the preview call kicks the bulk stream back into flowing, which `manualfocusdrive` and the next `Press Full` both rely on. The orchestrator calls `EnableLiveViewAsync(wakeWithPreview: true)` before every frame after the first.
- **No `CAPTURE_COMPLETE` on some bodies (incl. 7D Mk II).** The wait loop short-circuits on `FILE_ADDED` with an 800 ms drain window to catch a trailing RAW event, so successful frames don't burn the full 15 s timeout.
- **`MACROSTACK_TRACE=1`** turns on per-event trace logging during the wait loop — useful for diagnosing new camera bodies.

### 2.4 `CanonCameraAdapter` — the domain layer over the session

Canon bodies differ in widget names (`imageformat` vs `imageformatsd`/`imageformatcf`, `eosviewfinder` vs `viewfinder`). The adapter encapsulates:

- `EnsureMemoryCardTargetAsync` — set `capturetarget` to a `card` choice so `.CR2`/`.CR3` RAWs stay on the camera.
- `EnsureJpegEnabledAsync(autoSwitch)` — verify the image format produces JPEGs, optionally switching a RAW-only camera to the preferred `RAW + Large Fine JPEG`.
- `EnableLiveViewAsync(wakeWithPreview)` — toggle `eosviewfinder=1` if needed (with a 500 ms settle after a fresh toggle) and optionally kick the stream with a retrying best-effort preview.
- `StepFocusAsync(direction, size, pulses, delay)` — issue N `manualfocusdrive` pulses (`Near 1/2/3`, `Far 1/2/3`). Requires Live View to be streaming; the lens physical AF/MF switch must be on **AF** for the motor to move.

### 2.5 `StackCaptureOrchestrator` — one focus-stack run

```
EnsureMemoryCardTargetAsync       (RAW stays on card)
EnsureJpegEnabledAsync            (confirm or switch to RAW+JPEG)
EnableLiveViewAsync (wake preview) (first wake)
optional backlash pre-wind        (step opposite, settle, step forward)

for i in 0..FrameCount-1:
    if i > 0:
        EnableLiveViewAsync (wake preview)   # re-arm LV, which capture killed
        StepFocusAsync(PulsesPerFrame)
        Task.Delay(SettleDelayMs)
    TriggerCaptureAndWaitAsync             # Press Full + Release Full
    pick the JPEG event, download to frame_XXXX.jpg
    optionally delete the on-card JPEG (RAW is always retained)
    append CapturedFrameRecord to stack.json (written incrementally)
```

`stack.json` is persisted after every frame so a crash mid-stack leaves a usable partial manifest.

---

## 3. MacroStack.Imaging

### 3.1 `TiledFrameCache` — the memory budget

Loading twenty-five 30 MP JPEGs as `SKBitmap` instances would allocate ~2 GB. Instead, `TiledFrameCache.IngestFramesAsync`:

1. Decodes each JPEG once with SkiaSharp.
2. Applies EXIF orientation.
3. Writes the raw RGB24 pixels to a per-frame file under the OS temp directory (`TempCacheDirectory`).
4. Builds a `ProxyLongEdge`-pixel grayscale proxy and keeps *only* the proxies in RAM.

At merge time, `ReadWarpedTile(frame, transform, x, y, w, h, R, G, B)` opens the frame file, seeks to the four corners of the warped tile, and reads only the pixels the tile covers. Peak RAM stays under ~120 MB on 30 MP frames.

The cache's temp directory is removed on `Dispose`.

### 3.2 Alignment (`PyramidEccAligner`)

Focus breathing on a macro lens changes the image scale subtly between frames. The aligner estimates a 4-DOF similarity transform (scale, rotation, tx, ty) from each proxy to the middle reference proxy using a three-level Gaussian pyramid ECC (enhanced correlation coefficient) iteration. Each transform is scaled from proxy-space to full-space via `ProxyToFullScale` and returned as a `SimilarityTransform`.

If `AlignFrames = false` (or `FrameCount == 1`), transforms are all identity.

`SimilarityTransform.ComputeCommonValidBounds` intersects the warped bounding boxes of every frame to find the largest rectangle valid in all frames — that's what `AutoCropValidBorders` crops to.

### 3.3 Focus measure (`FocusMeasure`)

For each tile:

1. `ComputeLuminance(R, G, B, luma)` — standard Rec. 709 weighting.
2. `ComputeModifiedLaplacianEnergy(luma, w, h, energy, scratch, radius)` — Sum-Modified-Laplacian (SML) response, box-blurred by `FocusSmoothRadius` so pixel-level noise doesn't win.
3. `CleanupDepthMap(rawWinners, cleanWinners, w, h, n)` — median filter over the per-pixel winner frame index to remove salt-and-pepper mis-assignments.

### 3.4 Pyramid blending (`LaplacianPyramidBlender`)

For each contributing frame in a tile:

1. Build a soft mask: `cleanWinners[p] == i ? 1 : 0`, box-blurred by `MaskFeatherRadius` so transitions don't pixelate.
2. `AccumulateFrame` — add the frame's Laplacian pyramid, weighted by the mask's Gaussian pyramid, to an accumulator pyramid, and the mask pyramid to a weight-sum pyramid.
3. After all contributing frames: `Collapse(accumPyr, weightSumPyr)` — divide by weights at every level and collapse to a single RGB tile.

Only the core region of each tile (without the 64 px overlap border) is copied to the output canvas. The overlap pad gives the pyramid blender context so tile seams don't create visible transitions.

### 3.5 `FocusStackEngine.MergeAsync` — the full pipeline

```
IngestFramesAsync         (decode → proxy + disk cache)
PyramidEccAligner         (per-proxy similarity transform)
ComputeCommonValidBounds  (crop rectangle if aligning)

for each tile over the output canvas:
    for each frame:
        ReadWarpedTile → luma → SML energy → update per-pixel winner
    CleanupDepthMap
    for each contributing frame:
        build + feather mask, ReadWarpedTile again
        LaplacianPyramidBlender.AccumulateFrame
    Collapse accumulator → copy core region to output bitmap
    record provenance for the tile  (if WriteProvenance)

encode JPEG at OutputJpegQuality
ExifCopier.CopyExifAsync from frames[n / 2]
write <output>.provenance.json      (if WriteProvenance)
```

### 3.6 Tile provenance (`<output>.provenance.json`)

For each output tile the engine counts, over the central core only, how many pixels each input frame "won" the focus measure for. The JSON lets you answer "which frame contributed this patch?" without re-running the stack:

```json
{
  "outputFile": "stacked.jpg",
  "width": 5432,
  "height": 3620,
  "tileSize": 512,
  "frames": [
    { "index": 0, "path": "...\\frame_0000.jpg" },
    { "index": 1, "path": "...\\frame_0001.jpg" }
  ],
  "tiles": [
    {
      "x": 0, "y": 0, "width": 512, "height": 512,
      "dominantFrameIndex": 2,
      "contributions": [
        { "frameIndex": 2, "frameName": "frame_0002.jpg", "pixelCount": 240128, "fractionPercent": 91.605 },
        { "frameIndex": 3, "frameName": "frame_0003.jpg", "pixelCount": 22016, "fractionPercent": 8.395 }
      ]
    }
  ]
}
```

`contributions` is sorted most-to-least, so `contributions[0].frameIndex == dominantFrameIndex`. Opt out with `FocusStackOptions.WriteProvenance = false`.

### 3.7 EXIF (`ExifCopier`)

The middle frame (`frames[n / 2]`) is treated as the reference. `ExifCopier.CopyExifAsync` copies its EXIF tags to the stacked JPEG (camera model, lens, exposure, timestamps) and rewrites `PixelXDimension`, `PixelYDimension`, `Orientation = Normal`, and `Software` to reflect the merged output.

---

## 4. MacroStack.Cli

Thin Cocona layer over the two libraries. On entry, `Program.cs` reads its own `AssemblyInformationalVersionAttribute` (format `version+<sha>`) and prints `MacroStack CLI vX.Y.Z.B (<short-sha>)`. Commands: `detect`, `info`, `liveview`, `jog`, `capture`, `merge`, `run`. See [CLI_USER_GUIDE.md](CLI_USER_GUIDE.md) for options.

The `merge` and `run` commands also print the provenance path when the engine writes one.

---

## 5. Build pipeline (`scripts/publish-arm64.ps1`)

Every publish:

1. Reads `version.txt` (`MAJOR.MINOR.PATCH.BUILD`) and increments `BUILD`.
2. Captures `git rev-parse HEAD`.
3. Runs `dotnet publish -r linux-arm64 --self-contained -p:Version=<new> -p:SourceRevisionId=<sha>`. MSBuild stamps both into `AssemblyInformationalVersionAttribute` as `version+sha`.
4. Writes `macrostack.sh` next to the binaries. The wrapper sets `DOTNET_GCHeapHardLimit=0x11000000` (~272 MB) so the .NET GC leaves headroom for Linux + `libgphoto2` inside the Pi Zero 2W's 512 MB.
5. On success: `git add version.txt`, `git commit -m "Bump build to X.Y.Z.B"`, `git push`. A failed build leaves the bump uncommitted on disk — pick it up on the next successful publish or revert it by hand.

The runtime banner, the version in `version.txt`, and the `Bump build to …` commit message always agree.

---

## 6. Hard-won camera lessons

Short checklist for future debugging; the "why" is in sections 2.3 and 2.5.

- `gp_result_as_string` lives in `libgphoto2`, **not** `libgphoto2_port`.
- Live View dies after every Canon `eosremoterelease` capture. Re-wake it with `eosviewfinder=1` **and** a `gp_camera_capture_preview` before the next `manualfocusdrive`/trigger.
- Prefer `eosremoterelease=Press Full` → `Release Full` over `Immediate` — the latter runs AF.
- Don't use `gp_camera_trigger_capture` on Canon when LV is active — it returns `-110`.
- 7D Mk II does not emit `CAPTURE_COMPLETE` events; short-circuit the wait loop on `FILE_ADDED`.
- `MACROSTACK_TRACE=1` prints every event the wait loop sees; invaluable for new bodies.
- Lens physical AF/MF switch must be on **AF** for `manualfocusdrive` to move the motor.
