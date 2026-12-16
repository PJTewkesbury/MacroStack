# MacroStack

USB-tethered macro focus-stacking controller and low-RAM C# image merger for **Canon EOS 7D Mk II** and **Canon EOS 5D Mk IV** cameras, designed to run on a **Raspberry Pi Zero 2W** (512 MB RAM, `linux-arm64`).

## Architecture

- **MacroStack.Camera** — Persistent single-session `libgphoto2` P/Invoke driver (`eosviewfinder` Live View, `manualfocusdrive` stepping, Canon `eosremoterelease=Press Full`/`Release Full` no-AF shutter release, RAW+JPEG capture keeping `.CR2` on the camera CF/SD card and downloading `.JPG` frames to the Pi), plus backlash-safe stack capture orchestration that re-arms Live View between frames.
- **MacroStack.Imaging** — Memory-bounded pure C# focus-stacking engine:
  1. Downscaled grayscale proxy generation + disk-backed raw tile cache (`< 120 MB` peak RAM on 30 MP images)
  2. Multi-scale Gaussian pyramid Inverse-Compositional (ECC/Lucas-Kanade) 4-DOF similarity alignment to compensate for macro focus breathing
  3. Tiled Modified Laplacian (SML) focus measure + median depth cleanup + 5-level Laplacian pyramid multi-band blending
  4. Per-tile provenance JSON (which input frame contributed to each section of the merged output) + automatic common-border cropping + EXIF preservation from the middle reference frame
- **MacroStack.Cli** — Field CLI for Phases 1–4 (`detect`, `info`, `jog`, `liveview`, `capture`, `merge`, `run`). Prints `MacroStack CLI vX.Y.Z.B (<short-sha>)` on every invocation so you always know which build is running. *(Phase 5 will add a lightweight ASP.NET Core Web UI.)*

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for a code-level walkthrough of the driver, orchestrator, stacking engine, and build pipeline.

## Hardware & Camera Prerequisites

- **Lens switch MUST be set to `AF`** so Canon's USB `manualfocusdrive` commands can actuate the focus motor.
- **Camera image quality:** Set to **RAW + Large Fine JPEG** (or let `MacroStack` verify/select it). Raw `.CR2` files remain safely on your camera CF/SD card; only `.JPG` files are downloaded and merged on the Pi.
- **Live View / Silent LV Shooting:** `MacroStack` keeps Live View active during stepping so the mirror stays up and `manualfocusdrive` responds without re-initializing USB.
- **Pi Zero 2W:** Use Raspberry Pi OS Lite 64-bit (`arm64`) and run `scripts/setup-pi-zero-2w.sh` before deploying.

## Quick Start

### 1. Prepare Raspberry Pi Zero 2W
```bash
sudo bash scripts/setup-pi-zero-2w.sh
```

### 2. Build & Run Tests (Windows or Linux)
```bash
dotnet test
```

### 3. Publish for Raspberry Pi Zero 2W (`linux-arm64`)
```powershell
./scripts/publish-arm64.ps1
```

Every publish bumps the `BUILD` segment of `version.txt`, stamps the current `git HEAD` SHA into the assembly's informational version, runs `dotnet publish` for `linux-arm64` self-contained, and (on success) auto-commits and pushes the version bump. The CLI then prints `MacroStack CLI vX.Y.Z.B (<short-sha>)` at startup so the running build always matches a line in `git log`.

### 4. CLI Usage (on Pi)
```bash
# Verify USB camera detection
./MacroStack.Cli detect

# Jog focus interactively or by step (Near/Far 1..3)
./MacroStack.Cli jog --direction far --size 1 --count 5

# Capture 25 frames stepping Far 1 (keeping RAW on card, downloading JPEG)
./MacroStack.Cli capture --frames 25 --direction far --size 1 --steps-per-frame 2 --out-dir ./stacks/bug01

# Merge an existing folder of JPEGs into a single stacked JPEG
./MacroStack.Cli merge --input ./stacks/bug01 --output ./stacks/bug01/stacked.jpg

# Diagnose a capture hang: prints every libgphoto2 event the wait loop sees
MACROSTACK_TRACE=1 ./MacroStack.Cli capture --frames 25 --direction far --size 1 --steps-per-frame 2 --out-dir ./stacks/bug01
```

Every `merge` (and `run`) also writes `<stacked-output>.provenance.json` next to the merged JPEG, recording for each output tile which input frames supplied pixels and in what proportion. Opt out via `FocusStackOptions.WriteProvenance = false`.

## Documentation

- [Architecture Overview](docs/ARCHITECTURE.md) — Project layout, camera driver internals, focus-stacking pipeline, tile provenance format, and build pipeline. Start here to read or change the code.
- [CLI User Guide](docs/CLI_USER_GUIDE.md) — Complete reference for all commands, options, defaults, acceptable inputs, and an end-to-end setup, capture, and merge walkthrough.
- [Phase 5 Web UI Notes](docs/PHASE5_WEBUI.md) — Design and integration notes for the upcoming Web UI.
