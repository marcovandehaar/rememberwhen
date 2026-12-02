using System.Diagnostics;

namespace Indexer.Media;

// A video's strip image (#82): one frame, cut by ffmpeg and scaled to the
// same short side as a photo's strip image. A video has no other still (no
// poster frame, #25), so without ffmpeg — or when it fails — the item simply
// has no strip image and the frontend shows a dark tile with a play symbol.
// Never a reason to fail a run.
public static class VideoStill
{
    // Not the very first frame: phones often start on a dark or blurred one.
    public const double AtSeconds = 1;

    // Writes the still and returns true; returns false, writing nothing,
    // when ffmpeg is not configured, can't start, or produces no frame.
    public static bool TryExtract(string? ffmpegPath, string videoPath, string outputPath, TextWriter log)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath)) return false;

        // A clip shorter than AtSeconds has no frame there — ffmpeg then fails
        // (or writes nothing) — so take its very first frame instead.
        var reason = "ffmpeg leverde geen beeld.";
        foreach (var at in new[] { AtSeconds, 0 })
        {
            try
            {
                Run(ffmpegPath, BuildArguments(videoPath, outputPath, at));
                if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0) return true;
            }
            catch (InvalidOperationException ex)
            {
                reason = ex.Message;
            }
            TryDelete(outputPath);
        }

        log.WriteLine($"Geen strip-afbeelding voor video {Path.GetFileName(videoPath)}: {reason}");
        return false;
    }

    // Separate from TryExtract so the argument list — the part worth getting
    // wrong — is testable without an installed ffmpeg (same as HdrTranscoder).
    public static IReadOnlyList<string> BuildArguments(string videoPath, string outputPath, double atSeconds = AtSeconds)
    {
        var side = DerivativeGenerator.StripShortSide;
        return
        [
            "-y",
            "-ss", atSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-i", videoPath,
            "-frames:v", "1",
            // Short side to StripShortSide, never upscaled, even dimensions.
            // ffmpeg applies a phone clip's rotation metadata before this.
            "-vf", $"scale='if(gt(iw,ih),-2,min({side},iw))':'if(gt(iw,ih),min({side},ih),-2)'",
            "-q:v", "4",
            outputPath,
        ];
    }

    private static void Run(string ffmpegPath, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments) startInfo.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Kon ffmpeg niet starten op {ffmpegPath}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Kon ffmpeg niet starten op {ffmpegPath}: {ex.Message}", ex);
        }

        using var _ = process;
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg mislukte (exit {process.ExitCode}): {stderr.Trim()}");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
