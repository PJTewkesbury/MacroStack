# Phase 5 Implementation Notes — Headless Web UI for Raspberry Pi Zero 2W

These notes capture the design, constraints, and exact integration points for adding the **Phase 5 Web UI** on top of the existing `MacroStack.Camera` and `MacroStack.Imaging` libraries.

---

## 1. Goals for Phase 5

Provide a mobile/laptop-friendly browser UI served directly from the Raspberry Pi Zero 2W over WiFi so you can:
1. Connect to a Canon 7D Mk II or Canon 5D Mk IV over USB and verify battery, `capturetarget`, and `imageformat` (`RAW + Large Fine JPEG`).
2. Watch a live **MJPEG Live View** feed with click-to-zoom (`1:1` detail) to check macro focus.
3. Jog focus (`Near 3/2/1`, `Far 1/2/3`), mark **Point A (Near)** and **Point B (Far)**, and calculate the frame count automatically from the pulse span.
4. Trigger automated capture (`StackCaptureOrchestrator.CaptureStackAsync`) while keeping `.CR2` RAW files on the camera CF/SD card.
5. Run `FocusStackEngine.MergeAsync` in a single-worker background queue, stream live progress over SSE, and view/download the merged `stacked.jpg`.

---

## 2. Pi Zero 2W (512 MB RAM) Guardrails

- **Framework:** Use **ASP.NET Core Minimal API + static `wwwroot/` (vanilla HTML/CSS/ES modules)** in a new `src/MacroStack.Web` project. Avoid Blazor Server, heavy Razor/Node build pipelines, or EF Core to keep idle memory ~40–60 MB.
- **GC Limit:** Keep `DOTNET_GCHeapHardLimit=0x11000000` (~272 MB) in the launch script / `systemd` service.
- **Single-Worker Merge Queue:** Never run two `FocusStackEngine.MergeAsync` jobs concurrently. Use a bounded `Channel<MergeJobRequest>` processed by one `BackgroundService`. Trigger `GC.Collect()` after a merge finishes.
- **Live View vs. Capture Arbitration:** `LibGPhoto2CameraSession` serializes USB calls, so the MJPEG Live View stream loop **must pause** via a shared pause gate / `CancellationTokenSource` while `StackCaptureOrchestrator.CaptureStackAsync` runs (otherwise preview polling competes with shutter/download timing).
- **Live View Frame Rate:** Cap MJPEG streaming at ~5–8 fps (`125–200 ms` delay between `CaptureLiveViewPreviewAsync` calls) to avoid saturating the Pi Zero 2W CPU or single-antenna 2.4 GHz WiFi.

---

## 3. Project & Service Layout (`src/MacroStack.Web`)

```text
src/MacroStack.Web/
├── MacroStack.Web.csproj          # Microsoft.NET.Sdk.Web (net10.0), refs Camera + Imaging
├── Program.cs                     # Minimal API endpoints, DI registration, static files
├── Services/
│   ├── CameraCoordinatorService.cs# Owns singleton LibGPhoto2CameraSession, Live View pause gate, FocusPositionTracker
│   ├── CaptureJobService.cs       # Runs StackCaptureOrchestrator in background, broadcasts progress
│   ├── MergeQueueService.cs       # BackgroundService reading Channel<MergeJob>, calls FocusStackEngine.MergeAsync
│   └── EventBusService.cs         # Fans out progress/status updates to SSE clients (/api/events)
└── wwwroot/
    ├── index.html                 # Mobile-first single-page dashboard
    ├── app.js                     # Fetch API, SSE listener, MJPEG zoom/pan, A/B step calculator
    └── styles.css                 # Dark-mode field-friendly UI (high contrast, big touch targets)
```

---

## 4. Key Backend Components to Implement

### A. `FocusPositionTracker` (Relative Focus Bookkeeping)
Because Canon EOS `manualfocusdrive` only supports relative pulses (`Near 1/2/3`, `Far 1/2/3`) and lenses do not report absolute focus encoder positions:
- Maintain `CurrentStepOffset` (in small-step equivalents or native `StepSize` units), `PointAOffset`, and `PointBOffset`.
- Endpoints:
  - `POST /api/focus/jog` `{ direction, size, count }` -> calls `CanonCameraAdapter.StepFocusAsync(...)` and updates `CurrentStepOffset`.
  - `POST /api/focus/mark-a` -> sets `PointAOffset = CurrentStepOffset` (or resets origin to `0`).
  - `POST /api/focus/mark-b` -> sets `PointBOffset = CurrentStepOffset`.
  - `POST /api/focus/goto-a` -> steps back to `PointAOffset` (plus `BacklashCompensationPulses` overshoot + return) so you can preview the start plane before shooting.
- Auto-compute suggested stack parameters from `(PointAOffset, PointBOffset, pulsesPerFrame)`:
  - `direction = PointBOffset >= PointAOffset ? Far : Near`
  - `frameCount = Math.Abs(PointBOffset - PointAOffset) / pulsesPerFrame + 1`

### B. REST + MJPEG + SSE Endpoints

| Method & Path | Purpose | Backing Code |
|---|---|---|
| `GET /api/cameras` | List connected USB cameras | `LibGPhoto2CameraSession.DetectCamerasAsync` |
| `POST /api/camera/connect` | Connect to port & enable Live View | `LibGPhoto2CameraSession.ConnectAsync`, `CanonCameraAdapter.EnableLiveViewAsync` |
| `POST /api/camera/disconnect` | Release USB session | `LibGPhoto2CameraSession.DisposeAsync` |
| `GET /api/camera/status` | Battery, target, image format, focus choices | `CanonCameraAdapter.GetStatusAsync` |
| `GET /api/liveview/stream` | `multipart/x-mixed-replace` MJPEG stream | Loop calling `CaptureLiveViewPreviewAsync` (pauses during capture) |
| `POST /api/focus/jog` | Step `Near`/`Far` `1\|2\|3` | `CanonCameraAdapter.StepFocusAsync` |
| `POST /api/focus/mark-a`, `mark-b`, `goto-a` | Calibrate focus range A→B | `FocusPositionTracker` |
| `POST /api/stacks/capture` | Start stack capture (+ optional auto-merge) | `StackCaptureOrchestrator.CaptureStackAsync` |
| `POST /api/stacks/abort` | Cancel active capture safely | `CancellationTokenSource.Cancel()` |
| `POST /api/stacks/{id}/merge` | Enqueue stack merge | `MergeQueueService` -> `FocusStackEngine.MergeAsync` |
| `GET /api/stacks` | List sessions from `./stacks/*/stack.json` | `StackCaptureOrchestrator.LoadManifestAsync` |
| `GET /api/stacks/{id}/image/{file}` | Serve `stacked.jpg` or individual frame JPEG | `Results.File(...)` |
| `GET /api/events` | Server-Sent Events (`text/event-stream`) | Capture/merge progress & state changes |

---

## 5. Step-by-Step Resume Checklist

1. Create `src/MacroStack.Web` (`dotnet new web -f net10.0 -o src/MacroStack.Web`), add it to `MacroStack.slnx`, and reference `MacroStack.Camera` + `MacroStack.Imaging`.
2. Implement `EventBusService` and `CameraCoordinatorService` (with `SemaphoreSlim` + Live View pause/resume lock so `capture` never collides with `liveview`).
3. Implement `MergeQueueService` (`BackgroundService` + `Channel<MergeJob>`) calling `FocusStackEngine.MergeAsync`.
4. Map the Minimal API endpoints and `wwwroot/` UI (MJPEG viewer with click-to-zoom CSS transform/canvas crop, big jog buttons, A/B markers, capture/merge progress bar, and stack gallery).
5. Add unit/integration tests in `tests/MacroStack.Tests` using `Microsoft.AspNetCore.Mvc.Testing` (`WebApplicationFactory`) + a fake `ICameraSession` to verify capture/merge/SSE flows without needing hardware attached.
6. Update `scripts/publish-arm64.ps1` (and add a `systemd` unit `scripts/macrostack-web.service`) to publish and auto-start `MacroStack.Web` on port `5000` (or `8080`).

---

## 6. Optional Phase 6 Hardware Polish

- Add a `systemd` service (`macrostack-web.service`) running as your non-root user (in `plugdev` group) with `Environment=DOTNET_GCHeapHardLimit=0x11000000`.
- If shooting in the field without router WiFi, configure a Pi WiFi hotspot fallback (similar to `CameraMate`'s `hostapd`/`dnsmasq` setup) so your phone connects straight to the Pi at `http://10.0.0.1:5000`.
