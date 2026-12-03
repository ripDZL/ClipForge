# Changelog

## 0.5.1 — Compact GIF export

- Add compact and maximum-compression palettes, balanced ordered dithering, and a high-quality preset.
- Default GIF export to 60 FPS, 480 px maximum edge and Compact compression.
- Add 240/360 px size options and 50 FPS compatibility mode.
- Add optional source-size matching and fixed MB targets with adaptive spatial resizing; never lower FPS or shorten duration to fit.
- Explicitly enable global palette and delta-frame encoding.
- Report the actual exported file size and test capped GIF frame count and duration in CI.

## 0.5.0 — Animated GIF and export reliability

- Add 30/60 FPS animated GIF output, configurable maximum edge, and loop option.
- Generate a global palette then render with dithering, preserving trim/crop/rotation/picture edits.
- Skip encoder discovery for GIF and stream-copy paths; Automatic H.264 retries CPU if NVENC fails.
- Harden cancellation, trim validation, long-duration timestamps and native playback callback dispatch.
- Correct crop coordinates for common phone display rotation and prevent concurrent source loading/export.
- Move to .NET 10 LTS (SDK 10.0.404 baseline) and add a Windows CI export smoke test.

## 0.4.3 — CI package-audit fix

- Fixed the Windows build workflow by removing the unsupported `--no-restore` option from `dotnet list package --vulnerable --include-transitive` under .NET 8.
- The explicit restore still runs immediately before the vulnerability report, so dependency auditing remains enabled.

## 0.4.2 — FFmpeg bootstrap fix

- Updated the pinned FFmpeg Essentials dependency to 9.0.2.
- Replaced the removed gyan.dev `/packages/` URL with the versioned GyanD GitHub release asset.
- Added a gyan.dev current-release fallback that is accepted only when its SHA-256 exactly matches the pinned 9.0.2 archive.
- Updated the pinned archive SHA-256 to `60f467265b1e312373dbcd92200c2618a74850f98d3d078e94296bb3fa2047ba`.
- Improved FFmpeg download errors so failed sources are reported clearly.

## 0.4.1 — security/code audit

- Restricted FFmpeg/ffprobe discovery to bundled app-local executables; removed working-directory/PATH execution fallback.
- Hardened native DLL resolution so the process working directory/PATH are excluded from implicit DLL search.
- Pinned FFmpeg Essentials 9.0.1 and verify its vendor SHA-256 before extraction.
- Added ZIP path-traversal validation to the FFmpeg bootstrap.
- Removed automatic download/execution of the moving `dotnet-install.ps1` bootstrap.
- Pinned the patched .NET 8 SDK baseline to 8.0.423.
- Enabled direct/transitive NuGet vulnerability auditing; high/critical advisories fail builds.
- Added weekly dependency audit and Dependabot configuration.
- Added ffprobe and encoder-detection timeouts/process-tree cancellation.
- Restricted media subprocess input protocols to local `file,crypto,data`.
- Disabled LibVLC network metadata access for previews.
- Added supported-local-video extension validation for dialogs, command-line input, and drag/drop.
- Changed export to a temporary sibling file followed by final replacement, protecting existing output from failed/cancelled exports.
- Restricted exports to MP4/MKV and hardened odd-dimension encode handling.
- Expanded privacy scrub to global, per-video, per-audio metadata, chapters, and common private aliases.
- Hardened Explorer invocation with structured argument passing.
- Added `THIRD_PARTY_NOTICES.md`, deterministic/analyzer settings, and output SHA-256 generation.

## 0.4.0

- Renamed the application and project from QuickVideo to **ClipForge**.
- Added repository-ready GitHub metadata and Windows build workflow.
- Retains the v0.3.1 UI/readability improvements, live picture preview, slider double-click reset behavior, and metadata/privacy scrub.

## 0.3.1

- Added global high-contrast dark tooltip styling.

## 0.3.0

- Added custom high-contrast dropdown styling.
- Added live brightness/contrast/saturation preview through LibVLC.
- Added double-click slider reset behavior.
- Added optional metadata / EXIF privacy scrub.

## 0.2.0

- Major dark-theme/readability redesign.
- Improved crop controls, editing cards, status area, and transport controls.

## 0.1.x

- Initial functional editor, FFmpeg export pipeline, LibVLC preview, and build bootstrap.
