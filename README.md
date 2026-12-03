# ClipForge

**Cut. Shape. Finish.**

ClipForge is a lightweight Windows video editor designed for fast, phone-style editing without the overhead of a full nonlinear editor. Open or drop a local video, make common edits, preview picture changes live, and export.

> Current development version: **0.5.1**

## Current features

- Drag-and-drop or **Open Video**
- LibVLC-based local preview
- Play/pause, seek, and ±5-second jumps
- Start/end trim controls with Mark Start / Mark End
- Crop presets: 16:9, 9:16, 1:1, 4:3
- Draw a custom crop region directly over the preview
- Rotate 90° left/right/180°
- Horizontal and vertical flip
- Mute/remove audio
- Volume 0–200%
- Brightness, contrast, and saturation with **live preview**
- Double-click editable sliders to reset to defaults
- Original/4K/1440p/1080p/720p output presets
- Original/60/30/24 FPS video presets
- Animated GIF export: 30/50/60 FPS, 240/360/480/720/1080 px maximum edge or original size, looping or single playback, four compression presets and optional file-size target
- Automatic H.264 (tries NVENC then CPU), NVIDIA H.264, NVIDIA HEVC, NVIDIA AV1, or CPU H.264
- Quality presets for speed, balanced use, maximum quality, and smaller files
- Smart stream-copy when re-encoding is unnecessary
- Optional **metadata / EXIF privacy scrub** on export
- FFmpeg export progress and cancellation
- Source-overwrite protection and atomic final-output replacement
- High-contrast dark UI, custom dropdowns, and readable tooltips

## Security baseline

ClipForge hardens the media and build pipeline:

- FFmpeg and ffprobe are executed **only from ClipForge's app-local tools directory**, never from the working directory or `PATH`.
- Native DLL search is hardened before LibVLC initialization so the working directory/PATH are excluded from implicit DLL resolution.
- All FFmpeg/ffprobe command arguments use `ProcessStartInfo.ArgumentList`; ClipForge does not build a shell command from filenames or UI values.
- Local input is restricted to a defined video-extension list.
- FFmpeg/ffprobe input protocols are allow-listed to `file,crypto,data` to prevent network retrieval through media input URLs.
- LibVLC preview starts with network metadata fetching disabled.
- ffprobe and encoder detection have timeouts and process-tree cancellation.
- FFmpeg setup pins version **9.0.2**, verifies the vendor-published SHA-256, and validates ZIP paths before extraction.
- NuGet audit checks direct and transitive packages; high/critical advisories fail the build.
- Dependabot checks NuGet and GitHub Actions dependencies weekly.
- The app manifest requests normal-user `asInvoker` privileges only.


## Build on Windows 10/11

1. Install **.NET 10 SDK 10.0.404 or newer in the 10.x line** from Microsoft.
2. Clone or download this repository.
3. Double-click `Build.bat`.
4. On the first build, ClipForge downloads the pinned FFmpeg Essentials archive, verifies its SHA-256, then extracts it.
5. NuGet restores and audits LibVLCSharp/native LibVLC packages.
6. A self-contained Windows x64 build is produced at:

```text
publish\ClipForge-win-x64\ClipForge.exe
```

A distributable ZIP and checksum are produced at:

```text
publish\ClipForge-win-x64.zip
publish\ClipForge-win-x64.zip.sha256
```

### Why the SDK is no longer auto-installed

Earlier development builds downloaded and executed Microsoft's `dotnet-install.ps1` automatically. The audited build deliberately removes that behavior: bootstrap scripts should not silently download and execute a moving remote PowerShell program.

The project pins the .NET 10 LTS SDK baseline in `global.json`. .NET 8 reached end of support on November 10, 2026. Install the SDK with `winget install --id Microsoft.DotNet.SDK.10 --exact`, or use the self-contained artifact without installing an SDK.

## Run from source

After the SDK is installed, use:

```text
Run-Source.bat
```

The script securely provisions the pinned FFmpeg dependency if needed.

## Animated GIF export

Choose **Animated GIF** in Output → Format. The new default is 60 FPS, Compact compression and a 480 px maximum edge. Select a larger edge or higher-quality compression to retain more image detail.

| Compression | Palette size (including transparency) | Dithering |
|---|---:|---|
| High quality | 256 | Sierra |
| Balanced | 128 | Ordered Bayer |
| Compact | 64 | None |
| Maximum compression | 32 | None |

Choose **Match source file size** or a 5/10/15/25 MB limit if file size matters. The size limit is measured in bytes (1 MB = 1,000,000 bytes for numeric presets). ClipForge retries at progressively smaller dimensions, from the original video each time, until the limit is met. It never reduces the selected FPS or truncates the clip to meet a size limit. If the limit cannot be met within eight attempts at a reasonable minimum edge, export fails without replacing the destination. With No limit, the selected maximum edge is respected without retries.

GIF always omits audio and source container metadata. Trim, crop, rotation, flip and picture adjustments still apply. The two-pass global palette, delta frames and optional reduced palettes improve compression; fewer colors can produce banding. File size depends heavily on scene movement, resolution, duration and colors.

GIF stores frame delays in 10 ms increments. A 60 FPS target uses alternating quantized delays; some players clamp 10 ms delays and play it more slowly. **50 FPS** uses exact 20 ms delays and is typically more compatible. A 60 FPS GIF retains the selected frame cadence but cannot guarantee video-like timing across all viewers. Use MP4 for reliable video playback and much better compression.

## Privacy scrub

Video containers commonly store identifying information as container/stream metadata rather than photographic EXIF alone. When **Scrub metadata / EXIF from exported video** is enabled, ClipForge disables source global metadata, video/audio stream metadata, and chapters and clears common location/creation aliases.

FFmpeg may still write ordinary technical muxer fields describing the output format/encoder. Those are generated for the new file rather than copied private source metadata.

Metadata removal can still use Smart Fast Copy when no video processing requires re-encoding.

## Smart Fast Copy

When no video filters or audio-volume processing are required, ClipForge can copy the compressed stream rather than re-encode it. This makes operations such as removing audio or metadata very fast.

A trim made with Fast Copy may align to codec keyframes. Disable Fast Copy when frame-accurate trim points matter more than export speed.

## Export regression tests

After FFmpeg setup, run `dotnet run --project tests/ClipForge.ExportSmoke/ClipForge.ExportSmoke.csproj -c Release`. The Windows build workflow runs this synthetic-media test before uploading artifacts.

## Source layout

```text
ClipForge.sln
Directory.Build.props
global.json
NuGet.config
LICENSE
THIRD_PARTY_NOTICES.md
src/
  ClipForge/
    App.xaml
    MainWindow.xaml
    MainWindow.xaml.cs
    Models/
    Services/
scripts/
  Build-ClipForge.ps1
  Setup-FFmpeg.ps1
.github/
  dependabot.yml
  workflows/
    windows-build.yml
    security-audit.yml
```

## Third-party components

ClipForge uses FFmpeg/ffprobe, LibVLCSharp/LibVLC, and .NET/WPF. See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

The current Gyan static FFmpeg build is identified by its provider as GPLv3. Review the exact third-party licensing obligations before distributing ClipForge binaries containing that build.

## License

ClipForge is licensed under the **GNU General Public License v3.0 (GPL-3.0-only)**. See [`LICENSE`](LICENSE) for the full license text.

GPLv3 is a strong copyleft license: redistribution and modified versions must preserve the GPL terms and provide corresponding source as required by the license.
