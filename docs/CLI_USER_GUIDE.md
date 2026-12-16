# MacroStack CLI User Guide

`MacroStack.Cli` is the command-line controller and focus-stacking merger for **Canon EOS** cameras (tested with **Canon EOS 7D Mk II** and **Canon EOS 5D Mk IV**) running on a **Raspberry Pi Zero 2W** (`linux-arm64`, 512 MB RAM) or any Linux/Windows host (with `merge` working offline without a camera attached).

---

## Table of Contents

1. [How the CLI Works](#how-the-cli-works)
2. [Invocation & Global Options](#invocation--global-options)
3. [Command Reference](#command-reference)
   - [`detect`](#detect)
   - [`info`](#info)
   - [`liveview`](#liveview)
   - [`jog`](#jog)
   - [`capture`](#capture)
   - [`merge`](#merge)
   - [`run`](#run)
4. [End-to-End Walkthrough: Setup, Focus Stack Capture & Merge](#end-to-end-walkthrough-setup-focus-stack-capture--merge)
5. [Troubleshooting & Known Behavior](#troubleshooting--known-behavior)

---

## How the CLI Works

- **Startup banner:** every invocation prints `MacroStack CLI vX.Y.Z.B (<short-sha>)` before doing anything else. The version is the `MAJOR.MINOR.PATCH.BUILD` from `version.txt` at the time of the publish; the short SHA is the `git HEAD` the build was stamped with. Both are kept in sync by `scripts/publish-arm64.ps1` — see the [Architecture doc](ARCHITECTURE.md#5-build-pipeline-scriptspublish-arm64ps1).
- **Single persistent USB session (`MacroStack.Camera`):** Commands that talk to the camera open one `libgphoto2` USB session, keep Canon Live View (`eosviewfinder`) active so the mirror stays locked up, and drive the lens focus motor with `manualfocusdrive` relative pulses (`Near 1/2/3`, `Far 1/2/3`). Shutter release goes through Canon's `eosremoterelease=Press Full` + `Release Full` path (no AF), which cooperates with Live View; `gp_camera_trigger_capture` is only a fallback for non-Canon bodies.
- **Live View is re-woken between frames:** Canon drops Live View after every `eosremoterelease` capture on bodies like the 7D Mk II, which silently breaks the next frame. The orchestrator issues `eosviewfinder=1` + a `gp_camera_capture_preview` before each subsequent frame so `manualfocusdrive` and the next shutter release both work.
- **RAW stays on card, JPEG goes to Pi:** During `capture` and `run`, `MacroStack.Cli` sets `capturetarget` to the camera's memory card and keeps `.CR2`/`.CR3` RAW files safely on the CF/SD card. Only `.JPG` frames are downloaded to the output directory (`frame_0000.jpg`, `frame_0001.jpg`, ...) alongside an incrementally saved `stack.json` manifest.
- **Memory-bounded tiled merging (`MacroStack.Imaging`):** `merge` and `run` stream JPEGs through a disk-backed RGB24 tile cache (`< 120 MB` peak RAM on 30 MP frames), align focus breathing via a 3-level Gaussian pyramid ECC 4-DOF similarity aligner, fuse sharpest regions with Sum-Modified-Laplacian (SML) + 5-level Laplacian pyramid blending, auto-crop warped borders, and copy EXIF metadata from the middle reference frame. Each merge also writes a sidecar `<stacked-output>.provenance.json` recording which input frames supplied pixels for each output tile.
- **`MACROSTACK_TRACE=1`:** setting this environment variable prints every `libgphoto2` event the capture wait loop sees — useful for diagnosing new camera bodies or capture hangs.

---

## Invocation & Global Options

### Running on Raspberry Pi Zero 2W (Recommended)

Always launch via the generated `macrostack.sh` wrapper (created by `scripts/publish-arm64.ps1`), which sets `DOTNET_GCHeapHardLimit=0x11000000` (~272 MB) so the .NET garbage collector leaves headroom for Linux and `libgphoto2` inside 512 MB RAM:

```bash
./macrostack.sh <command> [options]
```

Equivalent direct invocation:

```bash
DOTNET_GCHeapHardLimit=0x11000000 ./MacroStack.Cli <command> [options]
```

### Running from Source (Development Host)

```bash
dotnet run --project src/MacroStack.Cli -- <command> [options]
```

> [!NOTE]
> Camera commands (`detect`, `info`, `liveview`, `jog`, `capture`, `run`) require native `libgphoto2` (`libgphoto2-6`) and are intended for Linux / Raspberry Pi. The `merge` command uses pure C# + SkiaSharp and runs on both Windows and Linux without a camera.

### Global Options

| Option | Description |
|---|---|
| `-h`, `--help` | Display the command list (when used at root) or options/defaults for a specific command. |
| `--version` | Print the `MacroStack.Cli` version and exit. |

---

## Command Reference

### `detect`

Enumerates all cameras currently visible over USB via `libgphoto2` (`gp_camera_autodetect`) and prints each camera's model name and port identifier (e.g., `usb:001,004`).

```bash
./macrostack.sh detect
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `info`

Connects to a Canon EOS camera and prints a status snapshot: `Model`, `Port`, `Battery`, `Capture Target`, `Image Format`, `Live View Widget` availability, and `Manual Focus` availability along with supported `manualfocusdrive` choices.

```bash
./macrostack.sh info
./macrostack.sh info --port usb:001,004
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--port` | `-p` | `String` | `null` (first detected camera) | Exact `libgphoto2` port string (e.g., `usb:001,004`), case-insensitive; or omit to use the first detected camera. | Target a specific USB camera when more than one camera is connected. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `liveview`

Connects to the camera, enables Live View (`eosviewfinder` / `viewfinder` widget), captures a single Live View preview JPEG (without actuating the mechanical shutter), and writes it to disk. Use this to verify framing, exposure, and focus plane before capturing a stack.

```bash
./macrostack.sh liveview
./macrostack.sh liveview -o ./previews/frame_check.jpg -p usb:001,004
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--output` | `-o` | `String` | `liveview.jpg` | Any valid writable file path (relative or absolute, e.g., `./preview.jpg`, `/tmp/lv.jpg`). | Destination JPEG path for the captured Live View preview frame. |
| `--port` | `-p` | `String` | `null` (first detected camera) | Exact `libgphoto2` port string (e.g., `usb:001,004`), or omit. | Optional USB port identifier when multiple cameras are attached. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `jog`

Connects to the camera, enables Live View, sends relative `manualfocusdrive` focus pulses (`60 ms` between pulses), and optionally saves a Live View preview JPEG after a `150 ms` settle delay.

> [!IMPORTANT]
> Your lens's physical **AF/MF switch MUST be set to `AF`** for `jog`, `capture`, and `run` to move the focus motor over USB.

```bash
# Move focus 5 small steps farther away
./macrostack.sh jog --direction far --size 1 --count 5

# Move focus 10 medium steps closer and save a preview frame
./macrostack.sh jog -d near -s 2 -c 10 --preview ./check_near.jpg
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--direction` | `-d` | `String` | `far` | `near`, `n`, `far`, `f` (case-insensitive, surrounding whitespace trimmed). Any other value throws an `ArgumentException`. | Direction to step focus: `near` moves focus closer to the lens; `far` moves focus farther away. |
| `--size` | `-s` | `Int32` | `1` | `1` (Small / finest step), `2` (Medium step), `3` (Large / coarse step). Any other integer throws an `ArgumentException`. | Canon EOS PTP discrete focus step magnitude (`Near/Far 1`, `2`, or `3`). |
| `--count` | `-c` | `Int32` | `1` | Integer (`>= 1` sends that many pulses spaced `60 ms` apart; `<= 0` sends 0 pulses). | Number of discrete focus pulses to send in this jog command. |
| `--port` | `-p` | `String` | `null` (first detected camera) | Exact `libgphoto2` port string (e.g., `usb:001,004`), or omit. | Optional USB port identifier when multiple cameras are attached. |
| `--preview` | *(none)* | `String` | `null` (no preview saved) | Any writable file path (e.g., `./after_jog.jpg`), or omit/leave blank to skip saving a preview. | Captures and saves a Live View preview JPEG `150 ms` after the focus move finishes. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `capture`

Executes an automated focus-stack capture sequence without merging:

1. Creates `--out-dir` if needed.
2. Enforces `capturetarget` = memory card so `.CR2`/`.CR3` RAWs stay on the camera's CF/SD card.
3. Verifies the camera format outputs JPEGs (and if `--auto-format=true`, switches RAW-only cameras to `RAW + Large Fine JPEG` when available).
4. Enables Live View so the mirror stays up and `manualfocusdrive` works continuously.
5. Optionally applies `--backlash` pre-wind pulses before Frame 0 (steps `--backlash` pulses in the opposite direction, pauses `max(100, settleMs)` ms, steps `--backlash` pulses forward in `--direction`, and pauses `settleMs` ms).
6. Captures `--frames` frames (`frame_0000.jpg` through `frame_NNNN.jpg`), stepping `--steps-per-frame` pulses (`60 ms` apart) and waiting `--settle-ms` ms before each subsequent frame (`i > 0`), downloading only JPEGs, and updating `stack.json` after every frame.

```bash
# Capture 30 frames moving far with 2 small pulses per frame and 4-pulse backlash pre-wind
./macrostack.sh capture -n 30 -d far -s 1 -k 2 -b 4 -w 300 -o ./stacks/weevil_01

# Same command using long option names and disabling auto image-format switching
./macrostack.sh capture --frames 30 --direction far --size 1 --steps-per-frame 2 --backlash 4 --settle-ms 300 --out-dir ./stacks/weevil_01 --auto-format=false
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--frames` | `-n` | `Int32` | `20` | Positive integer `>= 1`. Values `<= 0` fail with `ArgumentOutOfRangeException`. | Total number of frames to capture in the stack (`frame_0000.jpg` .. `frame_{n-1:D4}.jpg`). |
| `--direction` | `-d` | `String` | `far` | `near`, `n`, `far`, `f` (case-insensitive). | Focus movement direction between frames. |
| `--size` | `-s` | `Int32` | `1` | `1` (Small), `2` (Medium), `3` (Large). | Focus pulse magnitude per step. Use `1` for high-magnification macro work. |
| `--steps-per-frame` | `-k` | `Int32` | `1` | Non-negative integer `>= 0`. Negative values throw `ArgumentOutOfRangeException`. `0` captures all frames without stepping focus. | Number of discrete focus pulses sent between adjacent frames (with `60 ms` delay between pulses). |
| `--backlash` | `-b` | `Int32` | `0` | Integer (`0` or negative disables pre-wind; positive integer `>= 1` enables it). | Backlash pre-wind pulse count executed before Frame 0 to take up lens gear slack. |
| `--settle-ms` | `-w` | `Int32` | `250` | Integer in milliseconds (`>= 0`; values `<= 0` skip the post-step delay). Typical values: `250`–`500`. | Delay after stepping focus before firing the shutter so lens USM motors and tripod vibrations settle. |
| `--out-dir` | `-o` | `String` | `./stacks/latest` | Any valid writable directory path (relative or absolute). Created automatically if it does not exist. | Directory where downloaded JPEGs (`frame_XXXX.jpg`) and `stack.json` are written. |
| `--port` | `-p` | `String` | `null` (first detected camera) | Exact `libgphoto2` port string (e.g., `usb:001,004`), or omit. | Optional USB port identifier when multiple cameras are attached. |
| `--auto-format=<true\|false>` | *(none)* | `Boolean` | `True` | `true` or `false` using `=` syntax (`--auto-format=true` or `--auto-format=false`). | When `true` and the camera is set to RAW-only, attempts to switch the image format widget to `RAW + Large Fine JPEG`. When `false`, throws an error if the current format does not produce JPEGs. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `merge`

Merges a captured stack (or any folder of equal-sized JPEGs) into a single focus-stacked JPEG using `FocusStackEngine`:

1. Ingests JPEGs one at a time, auto-applies EXIF orientation, builds a `960 px` long-edge grayscale proxy, and caches raw RGB24 pixel data on disk (`TiledFrameCache` in the OS temp directory, removed automatically when done).
2. Aligns all frames to the middle reference frame (`frames[n / 2]`) with a 3-level Gaussian pyramid ECC 4-DOF similarity transform (unless `--no-align` is passed).
3. Crops to the largest common valid rectangle across all warped frames (unless `--no-crop` or `--no-align` is passed).
4. Blends tiles of size `tileSize` (with `64 px` overlap padding on all sides) using Sum-Modified-Laplacian focus maps (`FocusSmoothRadius = 3`), median depth cleanup, `4 px` mask feathering, and a 5-level Laplacian pyramid.
5. Saves the output JPEG at `--quality` and copies EXIF tags (model, lens, exposure, timestamps) from the middle frame, updating `PixelXDimension`, `PixelYDimension`, `Orientation = Normal`, and `Software`.
6. Writes `<output>.provenance.json` (unless disabled via `FocusStackOptions.WriteProvenance = false`) listing every input frame and, per output tile, the dominant frame plus per-contributor pixel counts and percentages (counted over the central core of the tile only; padded overlap pixels never reach the output and are excluded).

#### Example `<output>.provenance.json`

```json
{
  "outputFile": "stacked.jpg",
  "width": 5432,
  "height": 3620,
  "tileSize": 512,
  "frames": [
    { "index": 0, "path": "./stacks/beetle_01/frame_0000.jpg" },
    { "index": 1, "path": "./stacks/beetle_01/frame_0001.jpg" }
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

`contributions` is sorted most-to-least, so `contributions[0].frameIndex == dominantFrameIndex`.

```bash
# Merge using stack.json (writes ./stacks/weevil_01/stacked.jpg by default)
./macrostack.sh merge --input ./stacks/weevil_01/stack.json

# Merge a folder of JPEGs to a custom output path with 92% JPEG quality and smaller 256px tiles
./macrostack.sh merge -i ./stacks/weevil_01 -o ./exports/weevil_final.jpg -q 92 --tile-size 256

# Merge without border cropping or alignment
./macrostack.sh merge -i ./stacks/weevil_01 --no-align --no-crop
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--input` **(Required)** | `-i` | `String` | *(None — required)* | Path to a `stack.json` manifest (`.json` file whose `Frames[].LocalJpegPath` entries exist) **or** path to an existing directory containing `.jpg`/`.jpeg` files (case-insensitive; `stacked.jpg` is automatically ignored; sorted alphabetically). All frames must have identical dimensions after EXIF auto-orientation. | Source stack manifest or JPEG directory to merge. |
| `--output` | `-o` | `String` | `<input-dir>/stacked.jpg` (or `<manifest-dir>/stacked.jpg` when `-i` is a `.json` file) | Any valid writable JPEG file path (parent directory is created automatically). | Output file path for the merged focus-stacked JPEG. |
| `--no-align` | *(none)* | Flag | `false` (alignment enabled) | Flag (no value). | Disables 4-DOF ECC focus-breathing alignment (frames are assumed already aligned; also disables automatic border cropping). |
| `--no-crop` | *(none)* | Flag | `false` (auto-crop enabled when aligned and `> 1` frame) | Flag (no value). | Disables automatic common-border cropping after alignment, keeping the full reference frame width and height. |
| `--quality` | `-q` | `Int32` | `95` | Integer `1`–`100` (higher = larger file, less JPEG compression). | Output JPEG encoding quality passed to SkiaSharp. |
| `--tile-size` | *(none)* | `Int32` | `512` | Positive integer (e.g., `256`, `512`, `1024`). Recommended `>= 128` and a multiple of `32` or `64` for 5-level pyramid blending. | Core tile width/height in pixels (`64 px` overlap is added on each side during blending). Smaller values reduce peak RAM; larger values reduce tile count. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

### `run`

Runs `capture` immediately followed by `merge` in a single command, then updates `<out-dir>/stack.json` with `MergedOutputPath` pointing to `<out-dir>/stacked.jpg`.

> [!NOTE]
> `run` always uses `AutoEnsureRawPlusJpeg = true`, `AlignFrames = true`, `AutoCropValidBorders = true`, `TileSize = 512`, and writes the merged image to `<out-dir>/stacked.jpg`. If you need `--auto-format=false`, `--no-align`, `--no-crop`, a custom `--tile-size`, or a custom merged filename, run `capture` and `merge` as separate commands.

```bash
./macrostack.sh run --frames 25 --direction far --size 1 --steps-per-frame 2 --backlash 4 --settle-ms 250 --out-dir ./stacks/spider_01 --quality 95
```

#### Options

| Option | Short | Type | Default | Acceptable Inputs | Description |
|---|---|---|---|---|---|
| `--frames` | `-n` | `Int32` | `20` | Positive integer `>= 1`. | Total frames to capture. |
| `--direction` | `-d` | `String` | `far` | `near`, `n`, `far`, `f` (case-insensitive). | Focus direction between frames. |
| `--size` | `-s` | `Int32` | `1` | `1` (Small), `2` (Medium), `3` (Large). | Focus pulse magnitude per step. |
| `--steps-per-frame` | `-k` | `Int32` | `1` | Non-negative integer `>= 0`. | Focus pulses between adjacent frames. |
| `--backlash` | `-b` | `Int32` | `0` | Integer (`<= 0` disables; `>= 1` enables). | Backlash pre-wind pulses before Frame 0. |
| `--settle-ms` | `-w` | `Int32` | `250` | Integer in milliseconds (`>= 0`). | Settle delay after each focus step before shutter release. |
| `--out-dir` | `-o` | `String` | `./stacks/latest` | Any valid writable directory path. | Session directory for `frame_XXXX.jpg`, `stack.json`, and `stacked.jpg`. |
| `--port` | `-p` | `String` | `null` (first detected camera) | Exact `libgphoto2` port string (e.g., `usb:001,004`), or omit. | Optional USB port identifier. |
| `--quality` | `-q` | `Int32` | `95` | Integer `1`–`100`. | Output JPEG encoding quality for `<out-dir>/stacked.jpg`. |
| `--help` | `-h` | Flag | `false` | Flag (no value) | Show command help and exit. |

---

## End-to-End Walkthrough: Setup, Focus Stack Capture & Merge

This walkthrough covers everything from building and setting up the Raspberry Pi Zero 2W to capturing a 25-frame macro stack and producing the final merged JPEG.

### Step 1: Build, Test & Publish (Windows / Dev Machine)

1. Run the unit tests to verify the build:
   ```powershell
   dotnet test
   ```
2. Publish a self-contained `linux-arm64` build for the Raspberry Pi Zero 2W:
   ```powershell
   ./scripts/publish-arm64.ps1
   ```
   This outputs the binaries and `macrostack.sh` to `publish/linux-arm64/`.

3. Copy `publish/linux-arm64/` and `scripts/setup-pi-zero-2w.sh` to the Pi (for example via `scp`):
   ```powershell
   scp -r ./publish/linux-arm64 pi@raspberrypi.local:~/macrostack
   scp ./scripts/setup-pi-zero-2w.sh pi@raspberrypi.local:~/
   ```

### Step 2: Prepare the Raspberry Pi Zero 2W (First-Time Setup)

SSH into the Pi and run the setup script once as root:

```bash
sudo bash ~/setup-pi-zero-2w.sh
```

What this script configures:
- Installs `gphoto2`, `libgphoto2-6`, `libgphoto2-dev`, `usbutils`, and `libicu-dev`.
- Masks/disables `gvfs-gphoto2-volume-monitor` so the desktop/OS does not claim the USB camera before `MacroStack.Cli`.
- Adds `/etc/udev/rules.d/99-canon-macrostack.rules` (`idVendor=="04a9"`, `MODE="0666"`, `GROUP="plugdev"`) for non-root USB access to Canon cameras.
- Sets `gpu_mem=16` in `/boot/firmware/config.txt` (or `/boot/config.txt`) to free RAM on the 512 MB Pi.
- Configures a 2 GB swapfile (`/swapfile`) with `vm.swappiness=20`.

Reboot so `gpu_mem=16` takes effect, then mark the CLI executable:

```bash
sudo reboot
# After reconnecting via SSH:
cd ~/macrostack
chmod +x MacroStack.Cli macrostack.sh
```

### Step 3: Prepare the Camera, Lens & Subject

1. Mount the camera (e.g., Canon EOS 7D Mk II or 5D Mk IV) and macro lens securely on a tripod or geared macro rail.
2. **Set the lens AF/MF switch to `AF`** (required so Canon's USB `manualfocusdrive` commands can drive the focus ring).
3. On the camera body:
   - Set **Manual (`M`) exposure mode**, fixed **ISO**, fixed **aperture** (e.g., `f/8`), fixed **shutter speed**, and fixed **White Balance** (avoid Auto WB / Auto ISO so exposure and color do not shift across frames).
   - Set Image Quality to **RAW + Large Fine JPEG** (if left on RAW-only, `capture` with `--auto-format=true` will attempt to switch it automatically).
   - Disable or lengthen **Auto Power Off** so the camera does not sleep mid-stack.
4. Power on the camera and connect it to the Pi Zero 2W's USB OTG data port (not the `PWR` port).

### Step 4: Verify USB Connection & Grab a Framing Preview

Verify the CLI detects the Canon camera and inspect its status (`capturetarget`, image format, Live View, and manual focus choices):

```bash
./macrostack.sh detect
./macrostack.sh info
```

Expected output:
```text
Detected 1 camera(s):
  - Canon EOS 7D Mark II (usb:001,004)
```

Capture a Live View preview JPEG to verify framing and lighting without firing the shutter:

```bash
./macrostack.sh liveview -o ./framing_check.jpg
```

*(You can inspect `framing_check.jpg` by copying it over `scp` or viewing it from a shared folder.)*

### Step 5: Position Focus at the Front Plane Using `jog`

1. Roughly focus the lens just in front of the nearest part of your subject.
2. Fine-tune the starting plane with `jog` and inspect a preview:
   ```bash
   # Step 5 small pulses closer, then save a Live View preview
   ./macrostack.sh jog --direction near --size 1 --count 5 --preview ./start_plane.jpg
   ```
3. Optional range check: count how many `far` pulses (`--size 1`) it takes to reach the back of your subject:
   ```bash
   ./macrostack.sh jog -d far -s 1 -c 48 --preview ./end_plane.jpg
   ```
   Suppose `48` small pulses cover the full subject depth. Stepping `2` pulses per frame (`-k 2`) requires `48 / 2 + 1 = 25` frames (`-n 25`).
4. Jog back to just past your start plane (e.g., `52` pulses `near`), then step forward `4` pulses `far` (or let `--backlash 4` handle the pre-wind automatically when capturing):
   ```bash
   ./macrostack.sh jog -d near -s 1 -c 48
   ```

### Step 6: Capture the Focus Stack

Run `capture` to shoot the 25 frames into `./stacks/beetle_01`:

```bash
./macrostack.sh capture \
  --frames 25 \
  --direction far \
  --size 1 \
  --steps-per-frame 2 \
  --backlash 4 \
  --settle-ms 300 \
  --out-dir ./stacks/beetle_01
```

What happens during capture:
- `[0/25] Applying backlash pre-wind (4 pulses)...` — steps `Near 1` x4, pauses `300 ms`, steps `Far 1` x4, pauses `300 ms`.
- Captures `frame_0000.jpg` through `frame_0024.jpg` in `./stacks/beetle_01/`, stepping `Far 1` x2 (`60 ms` between pulses) and settling `300 ms` before each new frame.
- Keeps all 25 `.CR2` RAW files untouched on the camera CF/SD card.
- Writes `./stacks/beetle_01/stack.json` incrementally after every frame.

### Step 7: Merge the Resultant Image

Merge the captured JPEGs using `stack.json`:

```bash
./macrostack.sh merge \
  --input ./stacks/beetle_01/stack.json \
  --output ./stacks/beetle_01/beetle_stacked.jpg \
  --quality 95 \
  --tile-size 512
```

Typical progress output:
```text
Ingesting frame 1/25: frame_0000.jpg...
...
Aligning proxy pair 1/24...
...
Merging 25 frames into 5432x3620 output (tile=512, overlap=64)...
Fusing tile 1/88 (0,0)...
...
Saved stacked image: ./stacks/beetle_01/beetle_stacked.jpg (5432x3620)
Merged 25 frames -> ./stacks/beetle_01/beetle_stacked.jpg (5432x3620)
```

Resulting files in `./stacks/beetle_01/`:
- `frame_0000.jpg` … `frame_0024.jpg` — downloaded source JPEGs
- `stack.json` — capture manifest with timestamps, pulse offsets, and card RAW paths
- `beetle_stacked.jpg` — final aligned, cropped, focus-stacked JPEG with EXIF preserved from the middle frame (`frame_0012.jpg`)
- `beetle_stacked.provenance.json` — per-tile list of which input frames contributed and in what proportion to the merged output (see the [`merge`](#merge) section for the schema)

> [!TIP]
> **One-command alternative:** If you want to capture and merge in a single step using default merge settings (`--tile-size 512`, alignment + auto-crop enabled, output saved as `./stacks/beetle_01/stacked.jpg`), use `run`:
> ```bash
> ./macrostack.sh run -n 25 -d far -s 1 -k 2 -b 4 -w 300 -o ./stacks/beetle_01 -q 95
> ```

---

## Troubleshooting & Known Behavior

| Symptom | Cause | Fix |
|---|---|---|
| `No cameras detected` / USB claim error | `gvfs-gphoto2-volume-monitor` claimed the camera, or wrong Pi Zero USB port (`PWR` vs `USB` OTG). | Re-run `sudo bash scripts/setup-pi-zero-2w.sh`, unplug/replug USB into the data OTG port, and check `gphoto2 --auto-detect`. |
| `jog` / `capture` connects, but focus does not move | Lens physical switch is set to `MF`. | Flip the lens switch to **`AF`**. Canon `manualfocusdrive` requires AF mode on the lens barrel. |
| `Frame N did not produce a JPEG file` | Camera is set to RAW-only and `--auto-format=false` was passed (or widget couldn't auto-switch). | Set camera image quality to **RAW + Large Fine JPEG** in the camera menu and keep `--auto-format=true`. |
| `EntryPointNotFoundException: gp_result_as_string` | Historical bug: `gp_result_as_string` was declared in `libgphoto2_port`, but it lives in `libgphoto2`. | Fixed in build ≥ `0.1.0.2`. Redeploy with the current `publish-arm64.ps1`. |
| `gp_camera_trigger_capture failed … -110: I/O in progress` on Canon EOS | `trigger_capture` collides with the Canon Live View bulk stream. | Fixed in the driver: shutter release now goes through `eosremoterelease=Press Full`/`Release Full`. If you still see `-110`, power-cycle the camera to clear any half-open session left by a previous crash. |
| `gp_camera_capture_preview failed … -7: I/O problem` right after connect | Previous crash left Live View half-enabled, or the camera needs a beat after `eosviewfinder=1`. | The driver already settles 500 ms after toggling LV and retries the preview three times. If it still fails, power-cycle the camera. |
| Capture hangs: `Timed out after 15000 ms waiting for camera capture file events` on frame 2+ | Canon dropped Live View after the first capture, so `manualfocusdrive` and the next release silently no-op. | Fixed by the orchestrator re-issuing `eosviewfinder=1` + `gp_camera_capture_preview` before every frame. If you still see it, rerun with `MACROSTACK_TRACE=1` and share the output — the trace prints every event type the wait loop sees, including whether Live View is streaming (`type=0` events) or dead (only `type=1` timeouts). |
| Each frame takes 30-plus seconds in LV before the shutter fires | Older build was using `eosremoterelease=Immediate`, which runs an autofocus cycle; macro scenes rarely lock. | Fixed in build ≥ `0.1.0.4`: the driver prefers `Press Full`/`Release Full` (no AF). Confirm the running banner shows ≥ `0.1.0.4`. |
| Out-of-memory on 512 MB Pi Zero 2W during `merge` | Running `./MacroStack.Cli` directly without GC heap limit, or huge tile size. | Always run via `./macrostack.sh` (`DOTNET_GCHeapHardLimit=0x11000000`) and try `--tile-size 256`. Ensure the 2 GB swapfile from `setup-pi-zero-2w.sh` is active (`swapon --show`). |
| Frame dimensions mismatch error in `merge` | Mixing images of different resolutions or crops inside the input folder. | Ensure all JPEGs in `--input` have identical pixel dimensions (after EXIF orientation). |

### Reporting a capture problem

The startup banner tells us which build you're on and which commit to look at. When you file an issue please include:

1. The full banner line (e.g. `MacroStack CLI v0.1.0.5 (6d2746334cba)`).
2. The exact command you ran.
3. The output of a rerun with `MACROSTACK_TRACE=1` prepended, so the trace of each event the wait loop received is captured.
