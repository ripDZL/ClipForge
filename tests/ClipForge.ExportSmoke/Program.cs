using System.Diagnostics;
using System.Text.Json;
using ClipForge.Models;
using ClipForge.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task<string> Run(string executable, params string[] args)
{
    var psi = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in args) psi.ArgumentList.Add(arg);
    using var process = Process.Start(psi) ?? throw new InvalidOperationException("Test process could not start.");
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    try { await process.WaitForExitAsync(timeout.Token); }
    catch { try { process.Kill(true); } catch { } throw; }
    var result = await stdout;
    Check(process.ExitCode == 0, await stderr);
    return result;
}

var ffmpeg = FfmpegLocator.FindFfmpeg() ?? throw new InvalidOperationException("Run FFmpeg setup before the smoke test.");
var ffprobe = FfmpegLocator.FindFfprobe() ?? throw new InvalidOperationException("ffprobe missing.");
var root = Path.Combine(Path.GetTempPath(), "ClipForge-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var input = Path.Combine(root, "source video.mp4");
    await Run(ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=60",
        "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "2", "-c:v", "libx264",
        "-c:a", "aac", "-metadata", "title=Private Test", input);
    var info = await ProbeService.ProbeAsync(input);
    Check(info.HasAudio && info.Width == 320 && info.Height == 180, "Input fixture is invalid.");
    var service = new ExportService();
    foreach (var fps in new[] { 30, 50, 60 })
    {
        var target = Path.Combine(root, $"animated {fps}.gif");
        await service.ExportAsync(info, new EditSettings {
            Start = TimeSpan.FromSeconds(0.2), End = TimeSpan.FromSeconds(1.2),
            CropMode = "Draw Custom", CropX = 20, CropY = 10, CropWidth = 240, CropHeight = 160,
            Saturation = 1.2, GifFps = fps, GifMaxEdge = 480, GifLoop = fps == 30
        }, target, null, CancellationToken.None);
        var json = await Run(ffprobe, "-v", "error", "-min_delay", "0", "-count_frames",
            "-show_entries", "stream=codec_name,width,height,nb_read_frames,duration", "-of", "json", target);
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams");
        Check(streams.GetArrayLength() == 1, "GIF must contain video only.");
        var stream = streams[0];
        Check(stream.GetProperty("codec_name").GetString() == "gif", "Not a GIF.");
        Check(stream.GetProperty("width").GetInt32() == 240 && stream.GetProperty("height").GetInt32() == 160, "Crop was not applied.");
        Check(stream.GetProperty("nb_read_frames").GetString() == fps.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Wrong GIF frame count at {fps} FPS.");
        Console.WriteLine($"PASS: {fps} FPS GIF with crop and picture edits.");
    }

    // Verify that an opt-in size cap reduces dimensions instead of truncating the clip.
    var capped = Path.Combine(root, "capped.gif");
    const long cap = 100_000;
    await service.ExportAsync(info, new EditSettings {
        End = TimeSpan.FromSeconds(1), GifFps = 60, GifMaxEdge = 480,
        GifCompression = "Compact", GifTargetBytes = cap
    }, capped, null, CancellationToken.None);
    Check(new FileInfo(capped).Length <= cap, "GIF exceeded its size budget.");
    var cappedJson = await Run(ffprobe, "-v", "error", "-min_delay", "0", "-count_frames",
        "-show_entries", "stream=nb_read_frames,duration", "-of", "json", capped);
    using (var cappedDoc = JsonDocument.Parse(cappedJson))
    {
        var stream = cappedDoc.RootElement.GetProperty("streams")[0];
        Check(stream.GetProperty("nb_read_frames").GetString() == "60", "Size budget dropped frames.");
        Check(Math.Abs(double.Parse(stream.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture) - 1) < 0.05,
            "Size budget changed playback duration.");
    }
    Console.WriteLine("PASS: capped GIF retained 60 frames and duration.");

    var muted = Path.Combine(root, "muted.mp4");
    await service.ExportAsync(info, new EditSettings { End = info.Duration, Mute = true, ScrubMetadata = true }, muted, null, CancellationToken.None);
    Check(!(await ProbeService.ProbeAsync(muted)).HasAudio, "Mute export retained audio.");
    var metadata = await Run(ffprobe, "-v", "error", "-show_entries", "format_tags=title", "-of", "json", muted);
    Check(!metadata.Contains("Private Test", StringComparison.Ordinal), "Privacy scrub retained source title.");
    Console.WriteLine("PASS: video stream-copy mute and metadata scrub.");

    var cpu = Path.Combine(root, "cpu.mp4");
    await service.ExportAsync(info, new EditSettings { End = TimeSpan.FromSeconds(1), Encoder = "CPU H.264", FrameRate = "30 FPS" }, cpu, null, CancellationToken.None);
    var cpuInfo = await ProbeService.ProbeAsync(cpu);
    Check(cpuInfo.VideoCodec == "h264" && Math.Abs(cpuInfo.Fps - 30) < 0.1, "CPU output not H.264 / 30 FPS.");
    Console.WriteLine("PASS: CPU video re-encode.");

    try
    {
        await service.ExportAsync(info, new EditSettings { End = info.Duration }, input, null, CancellationToken.None);
        throw new Exception("Source protection failed.");
    }
    catch (InvalidOperationException) { }
    try
    {
        await service.ExportAsync(info, new EditSettings { Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(1) },
            Path.Combine(root, "invalid.gif"), null, CancellationToken.None);
        throw new Exception("Empty trim was accepted.");
    }
    catch (InvalidOperationException) { }
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancelledOutput = Path.Combine(root, "cancelled.gif");
    try
    {
        await service.ExportAsync(info, new EditSettings { End = info.Duration }, cancelledOutput, null, cancelled.Token);
        throw new Exception("Cancellation was ignored.");
    }
    catch (OperationCanceledException) { }
    Check(!File.Exists(cancelledOutput), "Cancellation produced an output file.");
    Check(!Directory.EnumerateFiles(root, "*.clipforge-partial*").Any(), "Partial output was left behind.");
    Console.WriteLine("PASS: source protection, invalid trim, cancellation and cleanup.");
}
finally { Directory.Delete(root, true); }
