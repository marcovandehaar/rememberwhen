using Indexer;
using Indexer.Catalog;
using Indexer.Curation;
using Indexer.Media;

namespace Indexer.Tests;

// #82: every Media Item's small still for the Story's film strip.
public class StripImagesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly string _sourceDir;
    private readonly string _outputDir;
    private readonly string _curationDir;
    private readonly string _gazetteerPath;

    public StripImagesTests()
    {
        _sourceDir = Path.Combine(_root, "source");
        _outputDir = Path.Combine(_root, "output");
        _curationDir = Path.Combine(_root, "curation");
        Directory.CreateDirectory(_sourceDir);
        _gazetteerPath = Path.Combine(_root, "gazetteer.json");
        File.WriteAllText(_gazetteerPath, """{ "Zeeland": { "lat": 51.5, "lon": 3.8 } }""");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RwCatalog BuildZeeland(string? ffmpegPath = null) =>
        CatalogBuilder.Build(_sourceDir, "Zeeland 2016", "Zeeland", Gazetteer.Load(_gazetteerPath), _outputDir, _curationDir, TextWriter.Null, ffmpegPath: ffmpegPath);

    private static List<RwMediaItem> Items(RwCatalog catalog) => catalog.Memories[0].Chapters.SelectMany(c => c.MediaItems).ToList();

    // ---- the derivative itself

    [Theory]
    [InlineData(4000, 3000)]
    [InlineData(3000, 4000)]
    public void A_strip_image_has_the_strip_short_side_whichever_way_the_photo_is_held(int width, int height)
    {
        var source = Path.Combine(_root, "source.jpg");
        var output = Path.Combine(_root, "strip.jpg");
        TestImages.WriteJpeg(source, width, height);

        DerivativeGenerator.GenerateStripImage(source, output);

        var strip = PhotoMetadataReader.Read(output);
        Assert.Equal(DerivativeGenerator.StripShortSide, Math.Min(strip.Width, strip.Height));
        Assert.Equal(width > height, strip.Width > strip.Height);
    }

    [Fact]
    public void A_strip_image_never_upscales_a_small_photo()
    {
        var source = Path.Combine(_root, "source.jpg");
        var output = Path.Combine(_root, "strip.jpg");
        TestImages.WriteJpeg(source, 200, 150);

        DerivativeGenerator.GenerateStripImage(source, output);

        Assert.Equal(200, PhotoMetadataReader.Read(output).Width);
    }

    // ---- indexing

    [Fact]
    public void Every_photo_gets_a_strip_image_next_to_its_story_derivative()
    {
        TestImages.WriteJpeg(Path.Combine(_sourceDir, "a.jpg"), 4000, 3000, new DateTime(2016, 7, 1, 8, 0, 0));
        TestImages.WriteJpeg(Path.Combine(_sourceDir, "b.jpg"), 4000, 3000, new DateTime(2016, 7, 1, 9, 0, 0));

        var items = Items(BuildZeeland());

        Assert.All(items, item =>
        {
            Assert.Equal($"media/zeeland-2016/{item.Id}-strip.jpg", item.StripImage);
            var strip = PhotoMetadataReader.Read(Path.Combine(_outputDir, item.StripImage!));
            Assert.Equal(DerivativeGenerator.StripShortSide, Math.Min(strip.Width, strip.Height));
        });
    }

    [Fact]
    public void An_operator_rotation_carries_over_to_the_strip_image()
    {
        var a = Path.Combine(_sourceDir, "a.jpg");
        TestImages.WriteJpeg(a, 800, 600, new DateTime(2016, 7, 1, 9, 0, 0));
        Directory.CreateDirectory(_curationDir);
        var curation = CurationFile.CreateEmpty();
        curation.Rotate(a);
        curation.Save(CurationFile.PathFor(_curationDir, Slug.From("Zeeland 2016")));

        var item = Items(BuildZeeland()).Single();

        var strip = PhotoMetadataReader.Read(Path.Combine(_outputDir, item.StripImage!));
        Assert.True(strip.Height > strip.Width, "the landscape photo was turned to portrait, so its strip image is too");
    }

    [Fact]
    public void A_reindex_keeps_the_strip_images_it_still_references()
    {
        TestImages.WriteJpeg(Path.Combine(_sourceDir, "a.jpg"), 800, 600, new DateTime(2016, 7, 1, 9, 0, 0));
        var memory = BuildZeeland().Memories[0];

        CatalogStore.PruneStaleMediaFiles(Path.Combine(_outputDir, "media"), memory);

        Assert.True(File.Exists(Path.Combine(_outputDir, Items(new RwCatalog { Memories = [memory] }).Single().StripImage!)));
    }

    // ---- video stills

    [Fact]
    public void Without_ffmpeg_a_video_gets_no_still_and_nothing_is_written()
    {
        var output = Path.Combine(_root, "still.jpg");

        var made = VideoStill.TryExtract(ffmpegPath: null, Path.Combine(_root, "clip.mp4"), output, TextWriter.Null);

        Assert.False(made);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void An_ffmpeg_that_cannot_start_gives_no_still_and_says_why()
    {
        var output = Path.Combine(_root, "still.jpg");
        var log = new StringWriter();

        var made = VideoStill.TryExtract(Path.Combine(_root, "no-ffmpeg-here.exe"), Path.Combine(_root, "clip.mp4"), output, log);

        Assert.False(made);
        Assert.False(File.Exists(output));
        Assert.Contains("clip.mp4", log.ToString());
    }

    [Fact]
    public void The_still_is_one_frame_a_second_in_scaled_to_the_strip_short_side()
    {
        var args = VideoStill.BuildArguments("in.mp4", "out.jpg");

        Assert.Equal(["-ss", "1"], args.SkipWhile(a => a != "-ss").Take(2));
        Assert.Equal(["-frames:v", "1"], args.SkipWhile(a => a != "-frames:v").Take(2));
        Assert.Contains($"{DerivativeGenerator.StripShortSide}", args[args.ToList().IndexOf("-vf") + 1]);
        Assert.Equal("out.jpg", args[^1]);
    }

    // ---- the catalogue

    private static RwMediaItem Item(string id, string? strip = null) => new()
    {
        Id = id,
        MediaRef = $"media/a/{id}-story.jpg",
        Type = MediaKind.Photo,
        StoryRect = new StoryRect(0, 0, 1, 1),
        ShotDuration = 4,
        StripImage = strip,
    };

    private static RwCatalog Catalog(params RwMediaItem[] items) => new()
    {
        Memories =
        [
            new RwMemory
            {
                Id = "a",
                Name = "a",
                Date = new DateOnly(2016, 7, 1),
                CoverImage = "media/a/cover.jpg",
                Chapters = [new RwChapter { Id = "a-c1", MediaItems = [.. items] }],
            },
        ],
    };

    [Fact]
    public void The_backfill_fills_in_missing_strip_images_and_leaves_existing_ones_alone()
    {
        var catalog = Catalog(Item("x"), Item("y", strip: "media/a/y-strip.jpg"));

        var updated = CatalogStore.SetStripImages(catalog, "a", new Dictionary<string, string>
        {
            ["x"] = "media/a/x-strip.jpg",
            ["y"] = "media/a/y-other.jpg",
            ["gone"] = "media/a/gone-strip.jpg",
        });

        var items = updated.Memories[0].Chapters[0].MediaItems;
        Assert.Equal(["media/a/x-strip.jpg", "media/a/y-strip.jpg"], items.Select(i => i.StripImage));
    }

    [Fact]
    public void A_rotation_repoints_the_item_at_its_regenerated_strip_image()
    {
        var catalog = Catalog(Item("x", strip: "media/a/x-strip.jpg"));

        var updated = CatalogStore.SetStripImages(catalog, "a", new Dictionary<string, string> { ["x"] = "media/a/x-strip.jpg" }, overwrite: true);
        updated = CatalogStore.SetStoryRect(updated, "a", "x", new StoryRect(0.1, 0.1, 0.5, 0.5));

        Assert.Equal("media/a/x-strip.jpg", updated.Memories[0].Chapters[0].MediaItems[0].StripImage);
    }
}
