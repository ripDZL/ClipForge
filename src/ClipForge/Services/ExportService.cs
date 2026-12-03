using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClipForge.Models;

namespace ClipForge.Services;

public sealed class ExportService
{
    private static readonly TimeSpan EncoderProbeTimeout = TimeSpan.FromSeconds(15);
    private const string AllowedInputProtocols = "file,crypto,data";
    private static readonly HashSet<string> SupportedOutputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".gif"
    };

    private readonly SemaphoreSlim _encoderGate = new(1, 1);
    private Process? _process;
    private string? _encoderCache;

    public void Cancel()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cancellation. The process may already have exited.
        }
    }

    public async Task<string> DetectEncodersAsync(CancellationToken cancellationToken = default)
    {
        if (_encoderCache is not null) return _encoderCache;

        await _encoderGate.WaitAsync(cancellationToken);
        try
        {
            if (_encoderCache is not null) return _encoderCache;

            var ffmpeg = FfmpegLocator.FindFfmpeg() ??
                throw new FileNotFoundException("Bundled ffmpeg.exe was not found.");
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            Add(psi, "-hide_banner", "-encoders");

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(EncoderProbeTimeout);
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start FFmpeg.");

            try
            {
                var outputTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
                var errorTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
                await process.WaitForExitAsync(linkedCts.Token);
                var output = (await outputTask) + (await errorTask);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("FFmpeg encoder detection failed.");

                _encoderCache = output;
                return output;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw new TimeoutException("FFmpeg encoder detection timed out.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }
        }
        finally
        {
            _encoderGate.Release();
        }
    }

    public async Task ExportAsync(VideoInfo info, EditSettings s, string outputPath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(s);
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("An output path is required.", nameof(outputPath));

        var ffmpeg = FfmpegLocator.FindFfmpeg() ??
            throw new FileNotFoundException("Bundled ffmpeg.exe was not found. Run scripts\\Setup-FFmpeg.ps1 and rebuild ClipForge.");
        if (!File.Exists(info.Path)) throw new FileNotFoundException("The source video no longer exists.", info.Path);

        var inputFullPath = Path.GetFullPath(info.Path);
        var outputFullPath = Path.GetFullPath(outputPath);
        if (string.Equals(inputFullPath, outputFullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ClipForge will not overwrite the source file. Choose another output filename.");

        var outExt = Path.GetExtension(outputFullPath);
        if (!SupportedOutputExtensions.Contains(outExt))
            throw new InvalidOperationException("Choose an MP4, MKV or GIF output file.");

        var outputDirectory = Path.GetDirectoryName(outputFullPath);
        if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("The selected output folder does not exist.");

        cancellationToken.ThrowIfCancellationRequested();
        if (s.Start < TimeSpan.Zero || s.Start >= info.Duration)
            throw new InvalidOperationException("The trim start is outside the source video.");
        if (s.End <= s.Start || s.End > info.Duration + TimeSpan.FromMilliseconds(50))
            throw new InvalidOperationException("Choose a trim end after the start and within the source video.");
        var duration = (s.End > info.Duration ? info.Duration : s.End) - s.Start;
        if (duration <= TimeSpan.Zero) throw new InvalidOperationException("The selected trim is empty.");

        bool gif = outExt.Equals(".gif", StringComparison.OrdinalIgnoreCase);
        var filters = BuildVideoFilters(info, s, gif);
        bool trimmed = s.Start > TimeSpan.Zero || s.End < info.Duration - TimeSpan.FromMilliseconds(1);
        bool audioNeedsEncode = !s.Mute && info.HasAudio && Math.Abs(s.Volume - 1.0) > 0.001;
        bool streamCopy = !gif && s.SmartFastCopy && filters.Count == 0 && !audioNeedsEncode &&
            string.Equals(Path.GetExtension(info.Path), outExt, StringComparison.OrdinalIgnoreCase) &&
            s.Encoder == "Automatic (H.264)";

        if (!gif && !streamCopy && s.CropMode == "None" && s.Resolution == "Original" &&
            (((info.Width & 1) != 0) || ((info.Height & 1) != 0)))
            filters.Add("crop=trunc(iw/2)*2:trunc(ih/2)*2");

        var tempOutput = Path.Combine(outputDirectory,
            $".{Path.GetFileNameWithoutExtension(outputFullPath)}.{Guid.NewGuid():N}.clipforge-partial{outExt}");
        var encoderListing = gif || streamCopy ? string.Empty : await DetectEncodersAsync(cancellationToken);

        ProcessStartInfo VideoCommand(bool forceCpu)
        {
            var psi = NewCommand(ffmpeg);
            if (s.Start > TimeSpan.Zero) Add(psi, "-ss", FormatTime(s.Start));
            Add(psi, "-protocol_whitelist", AllowedInputProtocols, "-i", inputFullPath);
            if (trimmed) Add(psi, "-t", FormatTime(duration));
            Add(psi, "-map", "0:v:0");
            if (!s.Mute && info.HasAudio) Add(psi, "-map", "0:a:0?");
            if (s.ScrubMetadata) AddPrivacyMetadataArguments(psi);
            if (streamCopy)
            {
                Add(psi, "-c:v", "copy");
                if (s.Mute || !info.HasAudio) Add(psi, "-an");
                else Add(psi, "-c:a", "copy");
                if (trimmed) Add(psi, "-avoid_negative_ts", "make_zero");
            }
            else
            {
                if (filters.Count > 0) Add(psi, "-vf", string.Join(',', filters));
                AddEncoderArguments(psi, s, encoderListing, forceCpu);
                if (s.Mute || !info.HasAudio) Add(psi, "-an");
                else
                {
                    if (audioNeedsEncode)
                        Add(psi, "-af", $"volume={Math.Clamp(s.Volume, 0, 2).ToString("0.###", CultureInfo.InvariantCulture)}");
                    Add(psi, "-c:a", "aac", "-b:a", "192k");
                }
            }
            if (outExt.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) Add(psi, "-movflags", "+faststart");
            Add(psi, "-progress", "pipe:2", "-nostats", tempOutput);
            return psi;
        }

        try
        {
            if (gif)
                await ExportGifAsync(ffmpeg, inputFullPath, info, s, duration, filters, tempOutput, progress, cancellationToken);
            else
            {
                var psi = VideoCommand(false);
                try
                {
                    await RunProcessAsync(psi, duration, 0, 99, progress, cancellationToken);
                }
                catch (InvalidOperationException gpuError) when (
                    s.Encoder == "Automatic (H.264)" && psi.ArgumentList.Contains("h264_nvenc") &&
                    !cancellationToken.IsCancellationRequested)
                {
                    // Encoder registration is not a guarantee of working hardware.
                    TryDeletePartialOutput(tempOutput);
                    progress?.Report(0);
                    try
                    {
                        await RunProcessAsync(VideoCommand(true), duration, 0, 99, progress, cancellationToken);
                    }
                    catch (InvalidOperationException cpuError)
                    {
                        throw new InvalidOperationException("Automatic GPU export and CPU fallback both failed.\n\nGPU: " +
                            gpuError.Message + "\n\nCPU: " + cpuError.Message, cpuError);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var tempInfo = new FileInfo(tempOutput);
            if (!tempInfo.Exists || tempInfo.Length <= 0)
                throw new InvalidOperationException("FFmpeg reported success but did not produce a valid output file.");
            File.Move(tempOutput, outputFullPath, overwrite: true);
            progress?.Report(100);
        }
        finally { TryDeletePartialOutput(tempOutput); }
    }

    private async Task ExportGifAsync(string ffmpeg, string inputPath, VideoInfo info, EditSettings s, TimeSpan duration,
        List<string> filters, string tempOutput, IProgress<double>? progress, CancellationToken token)
    {
        if (s.GifFps is not (30 or 50 or 60))
            throw new InvalidOperationException("GIF frame rate must be 30, 50 or 60 FPS.");
        if (s.GifMaxEdge is not (0 or 240 or 360 or 480 or 720 or 1080))
            throw new InvalidOperationException("Invalid GIF size preset.");
        if (s.GifTargetBytes < 0)
            throw new InvalidOperationException("Invalid GIF file-size limit.");

        var (colors, dither) = s.GifCompression switch
        {
            "High quality" => (256, "sierra2_4a"),
            "Balanced" => (128, "bayer:bayer_scale=5"),
            "Compact" => (64, "none"),
            "Maximum compression" => (32, "none"),
            _ => throw new InvalidOperationException("Invalid GIF compression preset.")
        };
        int edge = s.GifMaxEdge;
        int sourceEdge = Math.Max(info.Width, info.Height);
        if (s.CropMode == "Draw Custom")
        {
            var crop = NormalizeCustomCrop(info, s);
            sourceEdge = Math.Max(crop.width, crop.height);
        }
        // A size target is opt-in. Never shorten the clip or reduce its FPS to meet it.
        const int maxAttempts = 8;
        var scratch = Path.Combine(Path.GetTempPath(), "ClipForge-GIF-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var palettePath = Path.Combine(scratch, "palette.png");
        try
        {
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                TryDeletePartialOutput(palettePath);
                TryDeletePartialOutput(tempOutput);
                var passFilters = new List<string>(filters);
                if (edge > 0)
                {
                    var limit = edge.ToString(CultureInfo.InvariantCulture);
                    passFilters.Add($"scale=w='min(iw,{limit})':h='min(ih,{limit})':force_original_aspect_ratio=decrease:flags=lanczos");
                }
                passFilters.Add("fps=" + s.GifFps.ToString(CultureInfo.InvariantCulture));
                var chain = string.Join(',', passFilters);
                ProcessStartInfo GifInput()
                {
                    var psi = NewCommand(ffmpeg);
                    if (s.Start > TimeSpan.Zero) Add(psi, "-ss", FormatTime(s.Start));
                    Add(psi, "-t", FormatTime(duration), "-protocol_whitelist", AllowedInputProtocols, "-i", inputPath);
                    return psi;
                }

                // Reserve a transparent palette entry for unchanged pixels, allowing delta-frame compression.
                var palette = GifInput();
                Add(palette, "-map", "0:v:0", "-an", "-vf",
                    chain + ",palettegen=stats_mode=full:reserve_transparent=1:max_colors=" + colors.ToString(CultureInfo.InvariantCulture),
                    "-frames:v", "1", "-update", "1", "-progress", "pipe:2", "-nostats", palettePath);
                // Progress stays monotonic across size retries, but the exact number of passes is content-dependent.
                double from = s.GifTargetBytes == 0 ? 0 : 99.0 * (1 - Math.Pow(0.5, attempt));
                double to = s.GifTargetBytes == 0 ? 99 : 99.0 * (1 - Math.Pow(0.5, attempt + 1));
                double middle = from + (to - from) * 0.35;
                progress?.Report(from);
                await RunProcessAsync(palette, duration, from, middle, progress, token);
                if (!File.Exists(palettePath)) throw new InvalidOperationException("GIF palette generation produced no image.");
                progress?.Report(middle);

                var render = GifInput();
                Add(render, "-protocol_whitelist", AllowedInputProtocols, "-i", palettePath,
                    "-filter_complex", "[0:v:0]" + chain + "[v];[v][1:v:0]paletteuse=dither=" + dither + ":diff_mode=rectangle[gif]",
                    "-map", "[gif]", "-an", "-map_metadata", "-1", "-map_chapters", "-1",
                    "-gifflags", "+offsetting+transdiff", "-global_palette", "1",
                    "-loop", s.GifLoop ? "0" : "-1", "-fps_mode", "passthrough",
                    "-progress", "pipe:2", "-nostats", tempOutput);
                await RunProcessAsync(render, duration, middle, to, progress, token);
                token.ThrowIfCancellationRequested();
                var output = new FileInfo(tempOutput);
                if (!output.Exists || output.Length == 0)
                    throw new InvalidOperationException("GIF encoding produced no file.");
                if (s.GifTargetBytes == 0 || output.Length <= s.GifTargetBytes) return;

                // Pixel area is a useful first approximation, not a guarantee of GIF size.
                // Re-encode from the original source rather than repeatedly quantizing the previous GIF.
                int currentEdge = edge == 0 ? sourceEdge : Math.Min(edge, sourceEdge);
                if (currentEdge <= 64 || attempt == maxAttempts - 1)
                    throw new InvalidOperationException("Cannot meet the selected GIF size limit without further reducing quality. Choose a larger limit, Maximum compression, or a shorter trim. The frame rate was not reduced.");
                int nextEdge = Math.Max(64, (int)Math.Floor(currentEdge *
                    Math.Clamp(Math.Sqrt((double)s.GifTargetBytes / output.Length) * 0.90, 0.25, 0.85)));
                edge = Math.Min(currentEdge - 1, nextEdge);
            }
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static ProcessStartInfo NewCommand(string ffmpeg)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        Add(psi, "-hide_banner", "-nostdin", "-n");
        return psi;
    }

    private async Task RunProcessAsync(ProcessStartInfo psi, TimeSpan duration, double from, double to,
        IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = psi };
        var stderr = new Queue<string>();
        _process = process;
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start FFmpeg.");
            using var registration = token.Register(() => TryKill(process));
            double last = from;
            while (await process.StandardError.ReadLineAsync(token) is { } line)
            {
                stderr.Enqueue(line);
                if (stderr.Count > 120) stderr.Dequeue();
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                {
                    var value = from + (to - from) * Math.Clamp(us / (duration.TotalSeconds * 1_000_000.0), 0, 1);
                    if (value >= last + 0.5) { last = value; progress?.Report(value); }
                }
            }
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidOperationException("FFmpeg export failed.\n\n" + string.Join(Environment.NewLine, stderr.TakeLast(30)));
        }
        catch
        {
            TryKill(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw;
        }
        finally { _process = null; }
    }

    private static List<string> BuildVideoFilters(VideoInfo info, EditSettings s, bool gif)
    {
        var filters = new List<string>();
        switch (s.CropMode)
        {
            case "16:9 Center":
                filters.Add("crop=floor(min(iw\\,ih*16/9)/2)*2:floor(min(ih\\,iw*9/16)/2)*2");
                break;
            case "9:16 Center":
                filters.Add("crop=floor(min(iw\\,ih*9/16)/2)*2:floor(min(ih\\,iw*16/9)/2)*2");
                break;
            case "1:1 Center":
                filters.Add("crop=floor(min(iw\\,ih)/2)*2:floor(min(iw\\,ih)/2)*2");
                break;
            case "4:3 Center":
                filters.Add("crop=floor(min(iw\\,ih*4/3)/2)*2:floor(min(ih\\,iw*3/4)/2)*2");
                break;
            case "Draw Custom":
            {
                var (x, y, width, height) = NormalizeCustomCrop(info, s);
                if (width > 1 && height > 1) filters.Add($"crop={width}:{height}:{x}:{y}");
                break;
            }
        }

        switch (s.Rotation)
        {
            case "90° Right": filters.Add("transpose=clock"); break;
            case "90° Left": filters.Add("transpose=cclock"); break;
            case "180°": filters.Add("hflip"); filters.Add("vflip"); break;
        }
        if (s.FlipHorizontal) filters.Add("hflip");
        if (s.FlipVertical) filters.Add("vflip");

        if (!gif) switch (s.Resolution)
        {
            case "2160p (4K)": filters.Add("scale=-2:2160:flags=lanczos"); break;
            case "1440p": filters.Add("scale=-2:1440:flags=lanczos"); break;
            case "1080p": filters.Add("scale=-2:1080:flags=lanczos"); break;
            case "720p": filters.Add("scale=-2:720:flags=lanczos"); break;
        }

        if (!gif && s.FrameRate is ("60 FPS" or "30 FPS" or "24 FPS"))
            filters.Add("fps=" + s.FrameRate.Split(' ')[0]);

        var brightness = Math.Clamp(s.Brightness, -1.0, 1.0);
        var contrast = Math.Clamp(s.Contrast, 0.0, 2.0);
        var saturation = Math.Clamp(s.Saturation, 0.0, 3.0);
        if (Math.Abs(brightness) > 0.001 || Math.Abs(contrast - 1) > 0.001 || Math.Abs(saturation - 1) > 0.001)
        {
            filters.Add($"eq=brightness={brightness.ToString("0.###", CultureInfo.InvariantCulture)}:" +
                        $"contrast={contrast.ToString("0.###", CultureInfo.InvariantCulture)}:" +
                        $"saturation={saturation.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        return filters;
    }

    internal static (int x, int y, int width, int height) NormalizeCustomCrop(VideoInfo info, EditSettings s)
    {
        if (info.Width < 2 || info.Height < 2) throw new InvalidOperationException("Source is too small to crop.");
        int maxWidth = info.Width;
        int maxHeight = info.Height;
        int x = Math.Clamp(s.CropX, 0, Math.Max(0, maxWidth - 2));
        int y = Math.Clamp(s.CropY, 0, Math.Max(0, maxHeight - 2));
        x -= x & 1;
        y -= y & 1;
        int width = Math.Clamp(s.CropWidth, 2, maxWidth - x);
        int height = Math.Clamp(s.CropHeight, 2, maxHeight - y);

        width = Even(width);
        height = Even(height);
        if (x + width > maxWidth) x = Math.Max(0, maxWidth - width);
        if (y + height > maxHeight) y = Math.Max(0, maxHeight - height);
        return (x, y, width, height);
    }

    private static void AddEncoderArguments(ProcessStartInfo psi, EditSettings s, string availableEncoders, bool forceCpu)
    {
        bool Has(string name) => availableEncoders.Contains(name, StringComparison.OrdinalIgnoreCase);
        var encoder = forceCpu ? "libx264" : s.Encoder switch
        {
            "NVIDIA H.264" => Has("h264_nvenc") ? "h264_nvenc" : throw new InvalidOperationException("NVIDIA H.264 NVENC is not available in this FFmpeg build or on this system."),
            "NVIDIA HEVC" => Has("hevc_nvenc") ? "hevc_nvenc" : throw new InvalidOperationException("NVIDIA HEVC NVENC is not available in this FFmpeg build or on this system."),
            "NVIDIA AV1" => Has("av1_nvenc") ? "av1_nvenc" : throw new InvalidOperationException("NVIDIA AV1 NVENC is not available in this FFmpeg build or on this system."),
            "CPU H.264" => "libx264",
            _ => Has("h264_nvenc") ? "h264_nvenc" : "libx264"
        };

        if (encoder == "libx264")
        {
            var (preset, crf) = s.Quality switch
            {
                "Fastest" => ("veryfast", "23"),
                "Highest Quality" => ("slow", "16"),
                "Small File" => ("slow", "26"),
                _ => ("medium", "19")
            };
            Add(psi, "-c:v", encoder, "-preset", preset, "-crf", crf, "-pix_fmt", "yuv420p");
        }
        else
        {
            var (preset, cq) = s.Quality switch
            {
                "Fastest" => ("p1", "23"),
                "Highest Quality" => ("p7", "15"),
                "Small File" => ("p6", "27"),
                _ => ("p5", "19")
            };
            Add(psi, "-c:v", encoder, "-preset", preset, "-rc", "vbr", "-cq", cq, "-b:v", "0");
            if (encoder == "h264_nvenc") Add(psi, "-pix_fmt", "yuv420p");
            else Add(psi, "-pix_fmt", "p010le");
        }
    }

    private static void AddPrivacyMetadataArguments(ProcessStartInfo psi)
    {
        // Prevent automatic copying of global, chapter, and stream metadata from
        // the source. FFmpeg may still write generic muxer/technical tags (for
        // example major_brand or its own encoder string); those do not contain
        // the source file's EXIF/location/camera metadata.
        Add(psi,
            "-map_metadata", "-1",
            "-map_metadata:s:v", "-1",
            "-map_metadata:s:a", "-1",
            "-map_chapters", "-1");

        // Explicitly clear common privacy-sensitive aliases as a second layer.
        Add(psi,
            "-metadata", "title=",
            "-metadata", "artist=",
            "-metadata", "album=",
            "-metadata", "comment=",
            "-metadata", "description=",
            "-metadata", "copyright=",
            "-metadata", "creation_time=",
            "-metadata", "location=",
            "-metadata", "location-eng=",
            "-metadata", "com.apple.quicktime.location.ISO6709=",
            "-metadata", "make=",
            "-metadata", "model=",
            "-metadata", "software=");
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort only.
        }
    }

    private static void TryDeletePartialOutput(string outputPath)
    {
        try
        {
            if (File.Exists(outputPath)) File.Delete(outputPath);
        }
        catch
        {
            // A failed/cancelled export should not mask the original error.
        }
    }

    private static int Even(int n) => Math.Max(2, n - (n & 1));
    private static string FormatTime(TimeSpan t) => t.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture);
    private static void Add(ProcessStartInfo psi, params string[] args)
    {
        foreach (var arg in args) psi.ArgumentList.Add(arg);
    }
}
