using Indexer.Catalog;

namespace Indexer.Media;

// The one way a Media Item's strip image (#82) is made — by a fresh index, a
// rotation, and the backfill for Memories published before it existed.
// Always from the item's own published media (its story derivative, or the
// published — possibly tone-mapped — video), never the original source file:
// a rotation is already baked into the former, and HDR is already SDR in the latter.
public static class StripImages
{
    public static string FileName(string itemId) => $"{itemId}-strip.jpg";

    // True when the strip image was written. A failure is logged and is never
    // fatal: the item just has no strip image (the frontend shows a dark tile).
    public static bool TryGenerate(MediaKind kind, string publishedPath, string outputPath, string? ffmpegPath, TextWriter log)
    {
        if (kind == MediaKind.Video) return VideoStill.TryExtract(ffmpegPath, publishedPath, outputPath, log);

        try
        {
            DerivativeGenerator.GenerateStripImage(publishedPath, outputPath);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.WriteLine($"Geen strip-afbeelding voor {Path.GetFileName(publishedPath)}: {ex.Message}");
            return false;
        }
    }
}
