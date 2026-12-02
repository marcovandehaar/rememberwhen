using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Indexer.Catalog;
using Indexer.Config;
using Indexer.Curation;
using Indexer.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Indexer.Web;

// The local web-UI docs/v1-build-spec.md's Configuratie section calls for
// (#22, #37): the Indexer starts this itself, serving both the settings
// screen this ticket builds and — sharing this same scaffold — the
// confirmation screen #34 adds later. The primary surface is folder-centric
// (add & index, reindex, remove) rather than a form-per-setting screen;
// the Gazetteer and output location live behind a secondary settings sheet.
public static class UiServer
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static void Run(string configPath, string url)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "Web", "wwwroot"),
        });
        builder.WebHost.UseUrls(url);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // Ctrl+C otherwise waits up to ~30s per stage for requests still in
        // flight, and a page that has been open a while holds many (photo and
        // video fetches over the NAS share). A local admin screen has nothing
        // worth waiting for; an index run is cancelled and cleaned up on its own.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(3));

        // Nominatim's usage policy asks for an identifying User-Agent — a
        // plain browser fetch can't set that header, so the "Suggest
        // coordinate" button (#42) goes through this server-side client
        // instead of calling Nominatim directly from app.js.
        builder.Services.AddHttpClient<NominatimClient>(client =>
        {
            client.BaseAddress = new Uri("https://nominatim.openstreetmap.org/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("rememberwhen-indexer/1.0 (+https://github.com/marcovandehaar/rememberwhen)");
        });


        var app = builder.Build();
        var runs = new RunTracker();

        app.UseDefaultFiles();
        // Force revalidation rather than letting the browser assume the
        // page's own JS/CSS are still fresh after a rebuild — this tool gets
        // restarted mid-session more often than a normal website does.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });

        // Media derivatives live under the (configurable, arbitrary) output
        // folder, not under wwwroot, so they need their own route.
        app.MapGet("/media/{**path}", (HttpContext context, string path) =>
        {
            var config = IndexerConfig.Load(configPath);
            var mediaDir = Path.Combine(ResolveRelativeToConfig(configPath, config.OutputFolder), "media");
            // media/<memoryId>/<file> (#79): anything that resolves outside the media folder is refused.
            var fullPath = CatalogStore.ResolveMediaFile(mediaDir, path);
            if (fullPath is null) return Results.NotFound();

            // Results.File sets Last-Modified but no Cache-Control, so with
            // nothing else to go on the browser applies heuristic caching —
            // it can serve a stale copy from its own cache without ever
            // asking the server, which a rotated or re-covered file's same,
            // reused filename ran straight into (confirmed: the file was
            // correctly rewritten on disk, but the grid kept showing the
            // pre-rotation image).
            //
            // Tried "no-cache" first (forces revalidation instead of
            // skipping the request outright) — still not enough: it
            // revalidates against Last-Modified, an HTTP-date with only
            // 1-second resolution, so rotating twice within the same second
            // (easy to do — a real report) leaves the new file's rounded
            // timestamp identical to what the browser already has, and the
            // conditional request comes back a false 304. "no-store" instead
            // skips conditional-GET entirely — always a full fresh fetch, no
            // timestamp comparison to get wrong. This is a local admin
            // screen serving off the NAS/LAN, not the public site, so paying
            // for that on every thumbnail is cheap enough not to matter.
            context.Response.Headers.CacheControl = "no-store";
            ContentTypes.TryGetContentType(fullPath, out var contentType);
            // Ranges let a <video> fetch only the bytes it needs. Without them the
            // browser streams the whole clip and parks the stalled stream on an open
            // connection; a grid of videos took all six of Chrome's connections to
            // this server, so a run's progress polls waited until the run was over.
            return Results.File(fullPath, contentType ?? "application/octet-stream", enableRangeProcessing: true);
        });

        app.MapGet("/api/browse", (string? path) =>
        {
            var config = IndexerConfig.Load(configPath);
            var root = string.IsNullOrWhiteSpace(config.SourceFoldersRoot)
                ? null
                : ResolveRelativeToConfig(configPath, config.SourceFoldersRoot);

            try
            {
                return Results.Json(FileSystemBrowser.Browse(path, root), JsonOptions.Default);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }
        });

        app.MapGet("/api/memories", () => Results.Json(BuildMemoryViews(configPath), JsonOptions.Default));

        // "+ Nieuwe Memory": a name and a first Source Folder (#65). It is not
        // in the catalogue until its first index.
        app.MapPost("/api/memories", (NewMemoryRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            try
            {
                config.AddMemory(body.Name ?? "", body.Path ?? "");
            }
            catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException or InvalidOperationException)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }

            config.Save(configPath);
            return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
        });

        app.MapDelete("/api/memories", (string memoryId) =>
        {
            var config = IndexerConfig.Load(configPath);
            // #44: Load, mutate and Save must happen as one uninterrupted
            // transaction, or another request's own Load/Save could land in
            // between and either race on the file handle or get overwritten.
            lock (CatalogStore.Gate)
            {
                var target = config.FindById(memoryId);
                if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                if (target.IndexedAt is not null)
                {
                    var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
                    var catalogPath = Path.Combine(outputFolder, "catalog.json");
                    var catalog = CatalogStore.Load(catalogPath);
                    var published = catalog.Memories.FirstOrDefault(m => m.Id == target.MemoryId);

                    CatalogStore.Save(CatalogStore.RemoveMemory(catalog, target.MemoryId), catalogPath);
                    if (published is not null)
                        CatalogStore.DeleteMediaFilesForMemory(Path.Combine(outputFolder, "media"), published);

                    MarkCatalogPending(configPath);
                }

                config.RemoveMemory(memoryId);
                config.Save(configPath);
                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        // Adding or removing a Source Folder of a Memory only changes the
        // configuration and flags the Memory for reindexing (#64); nothing is
        // rebuilt until the operator reindexes.
        app.MapPost("/api/memories/folders", (MemoryFolderRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            try
            {
                config.AddSourceFolderToMemory(body.MemoryId, body.Path);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or KeyNotFoundException)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }

            config.Save(configPath);
            return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
        });

        app.MapDelete("/api/memories/folders", (string memoryId, string path) =>
        {
            var config = IndexerConfig.Load(configPath);
            try
            {
                config.RemoveSourceFolderFromMemory(memoryId, path);
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }

            config.Save(configPath);
            return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
        });

        app.MapPost("/api/memories/index", (IndexMemoryRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);

            // A Memory is built from all its Source Folders (#64), with the
            // name and Destination it has in the list: those are edited there,
            // not typed again at index time.
            var target = string.IsNullOrWhiteSpace(body.MemoryId) ? null : config.FindById(body.MemoryId);
            if (target is null)
                return Results.BadRequest(new ErrorResponse("Kies een Memory."));
            var missing = target.SourceFolders.FirstOrDefault(f => !Directory.Exists(f));
            if (missing is not null)
                return Results.BadRequest(new ErrorResponse($"Source Folder bestaat niet meer: {missing}"));

            var sourceFolders = target.SourceFolders.ToList();
            var existing = target.IndexedAt is null ? null : target;
            var memoryName = target.Name;
            // No Destination is fine: the Memory is then not a Trip.
            var destinationName = target.DestinationName;
            var dateOverride = target.DateOverride;

            var newMemoryId = Slug.From(memoryName);
            var collision = config.Memories.FirstOrDefault(m => m != target && m.MemoryId == newMemoryId);
            if (collision is not null)
                return Results.BadRequest(new ErrorResponse(
                    $"'{memoryName}' is al in gebruik voor een andere Memory. Kies een andere Memory-naam."));

            var (_, gazetteerPath, error) = LoadGazetteer(configPath,
                r => Results.BadRequest(new ErrorResponse($"Gazetteer niet gevonden op {r}. Configureer 'm eerst.")));
            if (error is not null) return error;

            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var mediaDir = Path.Combine(outputFolder, "media");
            var catalogPath = Path.Combine(outputFolder, "catalog.json");
            var curationFolder = ResolveRelativeToConfig(configPath, config.CurationFolder);
            var ffmpegPath = string.IsNullOrWhiteSpace(config.FfmpegPath) ? null : config.FfmpegPath;

            // A reindex under a new name re-keys the Memory's id: its curation (the edits) moves with it.
            if (existing is not null) CurationFile.Rekey(curationFolder, existing.MemoryId, newMemoryId);

            var run = runs.Start(state =>
            {
                try
                {
                    RunIndex(state);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The log file the UI points at must say why (#78); the run view gets the same detail.
                    CatalogBuilder.AppendFailure(curationFolder, newMemoryId, ex);
                    state.AppendLog(ex.ToString());
                    throw;
                }
            }, RunKinds.Index, memoryId: target.MemoryId);

            void RunIndex(RunState state)
            {
                // Build before touching anything already published: if this
                // throws (e.g. an unseeded Gazetteer entry), the previous
                // successful publish for this Memory must survive untouched —
                // never delete a working result before knowing its
                // replacement actually landed.
                var log = new RunLogWriter(state);
                var gazetteer = Gazetteer.Load(gazetteerPath);
                var built = CatalogBuilder.Build(sourceFolders, memoryName, destinationName, gazetteer, outputFolder, curationFolder, log,
                    onProgress: state.SetProgress, cancellationToken: state.CancellationToken, ffmpegPath: ffmpegPath);
                var builtMemory = built.Memories[0];
                // The build records the date its earliest photo gave the
                // Memory; an override the operator set keeps winning.
                var newMemory = dateOverride is { } overrideDate
                    ? CatalogStore.SetDate(built, builtMemory.Id, overrideDate).Memories.Single()
                    : builtMemory;

                // #44: same reasoning as the other handlers — Load through
                // Save is one transaction, so a request reviewing/removing
                // photos from an already-published Memory while this run is
                // still writing can't race it.
                lock (CatalogStore.Gate)
                {
                    var existingCatalog = CatalogStore.Load(catalogPath);
                    if (existing is not null && existing.MemoryId != newMemory.Id)
                    {
                        var oldMemory = existingCatalog.Memories.FirstOrDefault(m => m.Id == existing.MemoryId);
                        existingCatalog = CatalogStore.RemoveMemory(existingCatalog, existing.MemoryId);
                        if (oldMemory is not null) CatalogStore.DeleteMediaFilesForMemory(mediaDir, oldMemory);
                    }
                    var notPruned = CatalogStore.PruneStaleMediaFiles(mediaDir, newMemory);
                    if (notPruned.Count > 0)
                        log.WriteLine($"{notPruned.Count} oud(e) bestand(en) in gebruik, niet opgeruimd (volgende run opnieuw): {string.Join(", ", notPruned)}");

                    var merged = CatalogStore.Replace(existingCatalog, newMemory);
                    CatalogStore.Save(merged, catalogPath);

                    var pendingPublishPath = PendingPublishPath(configPath);
                    var pending = PendingPublish.AddMemory(PendingPublish.Load(pendingPublishPath), newMemory.Id);
                    PendingPublish.Save(pendingPublishPath, PendingPublish.AddFile(pending, "catalog.json"));

                    // Every derivative here is either brand new or freshly
                    // overwritten at a filename CatalogBuilder already used
                    // before — cache-bust all of it, not just what changed
                    // content-wise, since there's no cheap way to tell those
                    // apart without reading each file back.
                    MediaVersion.Touch(newMemory.CoverImage);
                    if (newMemory.CoverPhoto is not null) MediaVersion.Touch(newMemory.CoverPhoto);
                    foreach (var item in newMemory.Chapters.SelectMany(c => c.MediaItems))
                    {
                        MediaVersion.Touch(item.MediaRef);
                        if (item.StripImage is not null) MediaVersion.Touch(item.StripImage);
                    }
                }

                var freshConfig = IndexerConfig.Load(configPath);
                freshConfig.RecordMemoryIndexed(target.MemoryId, newMemory.Id, memoryName, destinationName, builtMemory.Date);
                freshConfig.Save(configPath);

                state.AppendLog($"Catalogus bijgewerkt: {catalogPath}");
                state.MarkSucceeded(catalogPath);
            }

            return Results.Json(new { runId = run.Id }, JsonOptions.Default);
        });

        app.MapGet("/api/pending-publish", () =>
        {
            var pending = PendingPublish.Load(PendingPublishPath(configPath));
            return Results.Json(new PendingPublishView(pending.Count > 0), JsonOptions.Default);
        });

        app.MapPost("/api/deploy", () =>
        {
            // A second click (another tab, a reloaded page) joins the publish
            // already in flight instead of racing it onto the same NAS paths.
            if (runs.Running(RunKinds.Deploy) is { } inFlight)
                return Results.Json(new { runId = inFlight.Id }, JsonOptions.Default);

            var repoRoot = DeployRun.FindRepoRoot(configPath);
            var scriptPath = Path.Combine(repoRoot, "deploy-nas.ps1");
            if (!File.Exists(scriptPath))
                return Results.BadRequest(new ErrorResponse($"deploy-nas.ps1 niet gevonden op {scriptPath}."));

            var config = IndexerConfig.Load(configPath);
            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var mediaDir = Path.Combine(outputFolder, "media");
            var catalogPath = Path.Combine(outputFolder, "catalog.json");
            var pendingPublishPath = PendingPublishPath(configPath);
            var curationFolder = ResolveRelativeToConfig(configPath, config.CurationFolder);

            // Resolved now, against whatever's on disk at the moment
            // Publiceren was clicked — not rediscovered by the script itself
            // (deploy-nas.ps1 no longer scans $IndexerOutput at all).
            var pending = PendingPublish.Load(pendingPublishPath);
            var catalog = CatalogStore.Load(catalogPath);
            var filesToPublish = PendingPublish.ResolveFiles(pending, catalog, mediaDir);

            var pendingFilesJsonPath = Path.Combine(Path.GetTempPath(), $"rememberwhen-pending-{Guid.NewGuid():n}.json");
            File.WriteAllText(pendingFilesJsonPath, JsonSerializer.Serialize(filesToPublish, JsonOptions.Default));

            var run = runs.Start(state =>
            {
                state.EnableFileLog(Path.Combine(curationFolder, $"publish-{DateTime.Now:yyyyMMdd-HHmmss}.log"));
                state.AppendLog($"Publiceren gestart — {filesToPublish.Count} bestand(en) in de wachtrij.");

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "pwsh",
                        WorkingDirectory = repoRoot,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        // Without this, .NET decodes the redirected stream using the
                        // console's OEM codepage instead of the UTF-8 pwsh actually
                        // writes when its stdout isn't a real console (redirected here)
                        // — vite/npm's UTF-8 box-drawing and checkmark characters in
                        // the "Frontend bouwen" section came through as garbled bytes
                        // ("Γ£ô" for "✓") in the log without it.
                        StandardOutputEncoding = System.Text.Encoding.UTF8,
                        StandardErrorEncoding = System.Text.Encoding.UTF8,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-File");
                    psi.ArgumentList.Add(scriptPath);
                    psi.ArgumentList.Add("-PendingFilesJson");
                    psi.ArgumentList.Add(pendingFilesJsonPath);

                    using var process = new Process { StartInfo = psi };
                    process.Start();
                    // A hard kill, not the cooperative unwind CatalogBuilder gets —
                    // deploy-nas.ps1 has no notion of "stop between files", and
                    // re-running it later is safe regardless: nothing gets marked
                    // published below unless this run reaches the end.
                    using var killOnCancel = state.CancellationToken.Register(() =>
                    {
                        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    });

                    // deploy-nas.ps1 emits "PROGRESS <done> <total>" lines for the
                    // bar (see there) alongside its normal human-readable
                    // Write-Host section headers, which go straight to the log —
                    // same split CatalogBuilder already has between its
                    // onProgress callback and its log writer.
                    string? line;
                    while ((line = process.StandardOutput.ReadLine()) is not null)
                    {
                        var progress = DeployRun.ParseProgressLine(line);
                        if (progress is { } p)
                            state.SetProgress(p.Done, p.Total);
                        else
                            state.AppendLog(DeployRun.StripAnsi(line));
                    }

                    var stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit();

                    if (state.CancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(state.CancellationToken);
                    if (process.ExitCode != 0)
                    {
                        foreach (var stderrLine in stderr.Split('\n'))
                        {
                            var trimmed = DeployRun.StripAnsi(stderrLine).Trim();
                            if (trimmed.Length > 0) state.AppendLog(trimmed);
                        }
                        throw new InvalidOperationException($"deploy-nas.ps1 gaf exitcode {process.ExitCode}.");
                    }

                    // Drop exactly what this run published, not the whole
                    // file — a mutation logged while this publish was in
                    // flight isn't in `pending` and survives for next time.
                    lock (CatalogStore.Gate)
                    {
                        var current = PendingPublish.Load(pendingPublishPath);
                        PendingPublish.Save(pendingPublishPath, current.Except(pending).ToList());
                    }

                    state.AppendLog("Gepubliceerd.");
                    state.MarkSucceeded(scriptPath);
                }
                finally
                {
                    try { File.Delete(pendingFilesJsonPath); } catch (IOException) { }
                }
            }, RunKinds.Deploy);

            return Results.Json(new { runId = run.Id }, JsonOptions.Default);
        });

        // Every run since the indexer started, newest first, without the logs
        // (GET /api/runs/{id} has those): which runs exist, for which Memory,
        // and whether each is still going, stuck (idleSeconds) or failed (error).
        app.MapGet("/api/runs", () => Results.Json(
            runs.All().Select(r => new RunSummary(r.Id, r.Kind, r.MemoryId, r.Status, r.StartedAt, r.Error, r.ProgressCurrent, r.ProgressTotal, r.IdleSeconds)),
            JsonOptions.Default));

        app.MapGet("/api/runs/{id}", (string id) =>
        {
            var run = runs.Get(id);
            if (run is null) return Results.NotFound(new ErrorResponse("Onbekende run."));

            return Results.Json(
                new RunView(run.Status, run.SnapshotLog(), run.Error, run.CatalogPath, run.ProgressCurrent, run.ProgressTotal, run.IdleSeconds),
                JsonOptions.Default);
        });

        app.MapGet("/api/deploy/active", () =>
            Results.Json(new { runId = runs.Running(RunKinds.Deploy)?.Id }, JsonOptions.Default));

        app.MapPost("/api/runs/{id}/cancel", (string id) =>
        {
            var run = runs.Get(id);
            if (run is null) return Results.NotFound(new ErrorResponse("Onbekende run."));

            // Cooperative — CatalogBuilder.Build notices between files and
            // unwinds, cleaning up what it wrote for this run (see there).
            // Nothing already published before this run started is touched:
            // the catalogue is only replaced after Build returns.
            run.RequestCancel();
            return Results.Json(
                new RunView(run.Status, run.SnapshotLog(), run.Error, run.CatalogPath, run.ProgressCurrent, run.ProgressTotal),
                JsonOptions.Default);
        });

        app.MapDelete("/api/media-items", (string memoryId, string itemId) =>
        {
            var config = IndexerConfig.Load(configPath);
            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var catalogPath = Path.Combine(outputFolder, "catalog.json");

            lock (CatalogStore.Gate) // #44
            {
                var catalog = CatalogStore.Load(catalogPath);

                var result = CatalogStore.RemoveMediaItem(catalog, memoryId, itemId);
                if (result.Error is not null)
                    return result.NotFound ? Results.NotFound(new ErrorResponse(result.Error)) : Results.BadRequest(new ErrorResponse(result.Error));

                CatalogStore.Save(result.Catalog, catalogPath);
                CatalogStore.DeleteMediaFiles(CatalogStore.MemoryDir(Path.Combine(outputFolder, "media"), memoryId), itemId);

                // Also remember it by source file, so a reindex keeps it removed (#66).
                ItemEdits.TryRecord(ResolveRelativeToConfig(configPath, config.CurationFolder), memoryId, itemId, (curation, source) => curation.RemoveFile(source));

                var pendingPublishPath = PendingPublishPath(configPath);
                PendingPublish.Save(pendingPublishPath, PendingPublish.AddFile(PendingPublish.Load(pendingPublishPath), "catalog.json"));

                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        app.MapPut("/api/media-items/cover", (SetCoverRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var mediaDir = Path.Combine(outputFolder, "media");
            var catalogPath = Path.Combine(outputFolder, "catalog.json");

            lock (CatalogStore.Gate) // #44
            {
                var catalog = CatalogStore.Load(catalogPath);

                var memory = catalog.Memories.FirstOrDefault(m => m.Id == body.MemoryId);
                if (memory is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                var item = memory.Chapters.SelectMany(c => c.MediaItems).FirstOrDefault(i => i.Id == body.ItemId);
                if (item is null) return Results.NotFound(new ErrorResponse("Onbekend Media Item."));

                if (CatalogStore.IsCover(memory, item.Id))
                    return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
                if (item.Type == MediaKind.Video)
                    return Results.BadRequest(new ErrorResponse("Een video kan geen cover zijn."));

                // From the item's own already-published derivative, same as the
                // rest of this review screen — never the original source file.
                var memoryDir = CatalogStore.MemoryDir(mediaDir, memory.Id);
                var thumbFileName = $"{item.Id}-thumb.jpg";
                var photoFileName = $"{item.Id}-cover.jpg";
                var thumbRef = $"media/{memory.Id}/{thumbFileName}";
                var photoRef = $"media/{memory.Id}/{photoFileName}";
                var storyPath = Path.Combine(outputFolder, item.MediaRef);
                DerivativeGenerator.GeneratePinThumbnail(storyPath, Path.Combine(memoryDir, thumbFileName));
                DerivativeGenerator.GenerateCoverPhoto(storyPath, Path.Combine(memoryDir, photoFileName));

                var oldCoverPath = Path.Combine(outputFolder, memory.CoverImage);
                var oldCoverPhotoPath = memory.CoverPhoto is null ? null : Path.Combine(outputFolder, memory.CoverPhoto);
                var updated = CatalogStore.SetCover(catalog, memory.Id, thumbRef, photoRef);
                CatalogStore.Save(updated, catalogPath);
                ItemEdits.TryRecord(ResolveRelativeToConfig(configPath, config.CurationFolder), memory.Id, item.Id, (curation, source) => curation.SetCover(source));

                var pendingPublishPath = PendingPublishPath(configPath);
                var pending = PendingPublish.AddFile(PendingPublish.Load(pendingPublishPath), thumbRef);
                pending = PendingPublish.AddFile(pending, photoRef);
                PendingPublish.Save(pendingPublishPath, PendingPublish.AddFile(pending, "catalog.json"));
                MediaVersion.Touch(thumbRef);
                MediaVersion.Touch(photoRef);

                // Only after the replacement is confirmed on disk — same
                // build-before-delete ordering as everywhere else here.
                if (File.Exists(oldCoverPath)) File.Delete(oldCoverPath);
                if (oldCoverPhotoPath is not null && File.Exists(oldCoverPhotoPath)) File.Delete(oldCoverPhotoPath);

                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        app.MapPost("/api/media-items/rotate", (RotateMediaItemRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var catalogPath = Path.Combine(outputFolder, "catalog.json");

            lock (CatalogStore.Gate) // #44
            {
                var catalog = CatalogStore.Load(catalogPath);

                var memory = catalog.Memories.FirstOrDefault(m => m.Id == body.MemoryId);
                if (memory is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                var chapter = memory.Chapters.FirstOrDefault(c => c.MediaItems.Any(i => i.Id == body.ItemId));
                var item = chapter?.MediaItems.FirstOrDefault(i => i.Id == body.ItemId);
                if (chapter is null || item is null) return Results.NotFound(new ErrorResponse("Onbekend Media Item."));

                if (item.Type == MediaKind.Video)
                    return Results.BadRequest(new ErrorResponse("Een video kan niet geroteerd worden."));

                // The story derivative, never the original source file — same
                // rule as everywhere else in this review screen.
                var (width, height) = DerivativeGenerator.RotatePhoto(Path.Combine(outputFolder, item.MediaRef), degrees: 90);

                var itemIndex = chapter.MediaItems.FindIndex(i => i.Id == item.Id);
                var storyRect = StoryRectFormula.Compute(width, height, itemIndex);
                var updated = CatalogStore.SetStoryRect(catalog, memory.Id, item.Id, storyRect);

                // The strip image (#82) is made from the story derivative too,
                // so it turns with it, and an item that had none gets one now.
                var stripRef = $"media/{memory.Id}/{StripImages.FileName(item.Id)}";
                var stripMade = StripImages.TryGenerate(item.Type, Path.Combine(outputFolder, item.MediaRef), Path.Combine(outputFolder, stripRef), ffmpegPath: null, TextWriter.Null);
                if (stripMade)
                    updated = CatalogStore.SetStripImages(updated, memory.Id, new Dictionary<string, string> { [item.Id] = stripRef }, overwrite: true);

                CatalogStore.Save(updated, catalogPath);
                ItemEdits.TryRecord(ResolveRelativeToConfig(configPath, config.CurationFolder), memory.Id, item.Id, (curation, source) => curation.Rotate(source));

                var pendingPublishPath = PendingPublishPath(configPath);
                var pending = PendingPublish.AddFile(PendingPublish.Load(pendingPublishPath), item.MediaRef);
                pending = PendingPublish.AddFile(pending, "catalog.json");
                MediaVersion.Touch(item.MediaRef);
                if (stripMade)
                {
                    pending = PendingPublish.AddFile(pending, stripRef);
                    MediaVersion.Touch(stripRef);
                }

                // The pin thumbnail is its own separate derivative (a
                // different crop/size), generated from the story derivative —
                // so it needs regenerating from the now-rotated version too,
                // same as when a cover is first set.
                if (CatalogStore.IsCover(memory, item.Id))
                {
                    DerivativeGenerator.GeneratePinThumbnail(
                        Path.Combine(outputFolder, item.MediaRef), Path.Combine(outputFolder, memory.CoverImage));
                    pending = PendingPublish.AddFile(pending, memory.CoverImage);
                    MediaVersion.Touch(memory.CoverImage);

                    // Same for the mid-size cover; a Memory published before it
                    // existed (CoverPhoto null) gets it on its next reindex.
                    if (memory.CoverPhoto is not null)
                    {
                        DerivativeGenerator.GenerateCoverPhoto(
                            Path.Combine(outputFolder, item.MediaRef), Path.Combine(outputFolder, memory.CoverPhoto));
                        pending = PendingPublish.AddFile(pending, memory.CoverPhoto);
                        MediaVersion.Touch(memory.CoverPhoto);
                    }
                }

                PendingPublish.Save(pendingPublishPath, pending);

                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        // Strip images (#82) for Memories published before they existed: how
        // many items still lack one, and a Run that makes them all from the
        // already-published media in the output folder. No Source Folder is
        // read and no Curation is touched; publishing afterwards is the usual
        // Publiceren.
        app.MapGet("/api/strip-images", () =>
        {
            var config = IndexerConfig.Load(configPath);
            var catalogPath = Path.Combine(ResolveRelativeToConfig(configPath, config.OutputFolder), "catalog.json");
            var missing = CatalogStore.Load(catalogPath).Memories
                .SelectMany(m => m.Chapters).SelectMany(c => c.MediaItems)
                .Count(i => i.StripImage is null);
            return Results.Json(new StripImagesView(missing, runs.Running(RunKinds.StripImages)?.Id), JsonOptions.Default);
        });

        app.MapPost("/api/strip-images/backfill", () =>
        {
            if (runs.Running(RunKinds.StripImages) is { } inFlight)
                return Results.Json(new { runId = inFlight.Id }, JsonOptions.Default);

            var config = IndexerConfig.Load(configPath);
            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var catalogPath = Path.Combine(outputFolder, "catalog.json");
            var ffmpegPath = string.IsNullOrWhiteSpace(config.FfmpegPath) ? null : config.FfmpegPath;

            var run = runs.Start(state =>
            {
                var log = new RunLogWriter(state);
                var todo = CatalogStore.Load(catalogPath).Memories
                    .SelectMany(m => m.Chapters.SelectMany(c => c.MediaItems).Where(i => i.StripImage is null).Select(i => (MemoryId: m.Id, Item: i)))
                    .ToList();
                state.AppendLog($"{todo.Count} Media Item(s) zonder strip-afbeelding.");
                if (ffmpegPath is null && todo.Any(t => t.Item.Type == MediaKind.Video))
                    state.AppendLog("Geen ffmpegPath ingesteld: video's krijgen geen strip-afbeelding (de film strip toont een donker vlak).");

                var made = new Dictionary<string, Dictionary<string, string>>();
                var done = 0;
                state.SetProgress(0, todo.Count);
                try
                {
                    foreach (var (memoryId, item) in todo)
                    {
                        state.CancellationToken.ThrowIfCancellationRequested();
                        var stripRef = $"media/{memoryId}/{StripImages.FileName(item.Id)}";
                        var canMake = item.Type == MediaKind.Photo || ffmpegPath is not null;
                        if (canMake && StripImages.TryGenerate(item.Type, Path.Combine(outputFolder, item.MediaRef), Path.Combine(outputFolder, stripRef), ffmpegPath, log))
                        {
                            if (!made.TryGetValue(memoryId, out var forMemory)) made[memoryId] = forMemory = [];
                            forMemory[item.Id] = stripRef;
                        }
                        state.SetProgress(++done, todo.Count);
                    }
                }
                finally
                {
                    // Also when cancelled: what was made is kept, and the next
                    // run carries on with only what is still missing.
                    ApplyStripImages(made);
                }

                state.AppendLog($"{made.Values.Sum(m => m.Count)} strip-afbeelding(en) gemaakt. Publiceer om ze live te zetten.");
                state.MarkSucceeded(catalogPath);
            }, RunKinds.StripImages);

            void ApplyStripImages(Dictionary<string, Dictionary<string, string>> made)
            {
                if (made.Count == 0) return;
                lock (CatalogStore.Gate) // #44
                {
                    var catalog = CatalogStore.Load(catalogPath);
                    foreach (var (memoryId, strips) in made)
                        catalog = CatalogStore.SetStripImages(catalog, memoryId, strips);
                    CatalogStore.Save(catalog, catalogPath);

                    var pendingPublishPath = PendingPublishPath(configPath);
                    var pending = PendingPublish.AddFile(PendingPublish.Load(pendingPublishPath), "catalog.json");
                    foreach (var stripRef in made.Values.SelectMany(m => m.Values))
                    {
                        pending = PendingPublish.AddFile(pending, stripRef);
                        MediaVersion.Touch(stripRef);
                    }
                    PendingPublish.Save(pendingPublishPath, pending);
                }
            }

            return Results.Json(new { runId = run.Id }, JsonOptions.Default);
        });

        // A mistyped Memory name (the year, say) is fixed in place: a full
        // reindex would rescan every photo and undo any curation. Only the
        // displayed name changes (see CatalogStore.SetName), so this is
        // instant and only catalog.json needs publishing.
        app.MapPut("/api/memories/name", (RenameMemoryRequest body) =>
        {
            var memoryName = body.MemoryName.Trim();
            if (memoryName.Length == 0)
                return Results.BadRequest(new ErrorResponse("Vul een Memory-naam in."));

            var config = IndexerConfig.Load(configPath);
            var target = config.FindById(body.MemoryId);
            if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

            // The same check a reindex under this name would hit later.
            var newMemoryId = Slug.From(memoryName);
            var collision = config.Memories.FirstOrDefault(m => m != target && m.MemoryId == newMemoryId);
            if (collision is not null)
                return Results.BadRequest(new ErrorResponse(
                    $"'{memoryName}' is al in gebruik voor een andere Memory. Kies een andere Memory-naam."));

            var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
            var catalogPath = Path.Combine(outputFolder, "catalog.json");

            lock (CatalogStore.Gate) // #44
            {
                // Fresh inside the lock: an index run's RecordMemoryIndexed may have saved since the Load above.
                config = IndexerConfig.Load(configPath);
                target = config.FindById(target.MemoryId);
                if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                if (target.IndexedAt is not null)
                {
                    var catalog = CatalogStore.Load(catalogPath);
                    if (catalog.Memories.All(m => m.Id != target.MemoryId))
                        return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                    CatalogStore.Save(CatalogStore.SetName(catalog, target.MemoryId, memoryName), catalogPath);
                    MarkCatalogPending(configPath);
                }

                config.RenameMemory(target.MemoryId, memoryName);
                config.Save(configPath);
                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        // "Soort" (#65): a Memory is a Trip by having a Destination. Changing
        // it applies to catalog.json at once, with no rescan and so no lost
        // curation (#44's removed items stay removed); the globe only picks
        // it up after the next publish. An empty name makes it not a Trip.
        // For a Memory not indexed yet it only sets what the first index uses.
        app.MapPut("/api/memories/destination", (SetDestinationRequest body) =>
        {
            var destinationName = string.IsNullOrWhiteSpace(body.DestinationName) ? null : body.DestinationName.Trim();

            var config = IndexerConfig.Load(configPath);
            var target = config.FindById(body.MemoryId);
            if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

            Gazetteer? gazetteer = null;
            if (destinationName is not null && target.IndexedAt is not null)
            {
                var (loaded, _, error) = LoadGazetteer(configPath,
                    resolved => Results.BadRequest(new ErrorResponse($"Gazetteer niet gevonden op {resolved}.")));
                if (error is not null) return error;
                gazetteer = loaded;
            }

            var catalogPath = Path.Combine(ResolveRelativeToConfig(configPath, config.OutputFolder), "catalog.json");
            lock (CatalogStore.Gate) // #44
            {
                config = IndexerConfig.Load(configPath);
                target = config.FindById(target.MemoryId);
                if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                if (target.IndexedAt is not null)
                {
                    var catalog = CatalogStore.Load(catalogPath);
                    if (catalog.Memories.All(m => m.Id != target.MemoryId))
                        return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                    RwCatalog updated;
                    if (destinationName is null)
                    {
                        updated = CatalogStore.ClearDestination(catalog, target.MemoryId);
                    }
                    else
                    {
                        Coordinate coordinate;
                        try
                        {
                            coordinate = gazetteer!.Lookup(destinationName);
                        }
                        catch (KeyNotFoundException ex)
                        {
                            return Results.BadRequest(new ErrorResponse(ex.Message));
                        }
                        updated = CatalogStore.SetDestination(catalog, target.MemoryId, destinationName, coordinate);
                    }

                    CatalogStore.Save(updated, catalogPath);
                    MarkCatalogPending(configPath);
                }

                config.SetDestinationName(target.MemoryId, destinationName);
                config.Save(configPath);
                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        // The date the timeline files a Memory under: the operator's override
        // (empty = back to what the earliest photo gave it). Applied at once;
        // the catalogue only ever holds the effective date.
        app.MapPut("/api/memories/date", (SetDateRequest body) =>
        {
            DateOnly? date = null;
            if (!string.IsNullOrWhiteSpace(body.Date))
            {
                if (!DateOnly.TryParseExact(body.Date.Trim(), "yyyy-MM-dd", out var parsed))
                    return Results.BadRequest(new ErrorResponse("Gebruik een datum als jjjj-mm-dd."));
                date = parsed;
            }

            var config = IndexerConfig.Load(configPath);
            var target = config.FindById(body.MemoryId);
            if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

            var catalogPath = Path.Combine(ResolveRelativeToConfig(configPath, config.OutputFolder), "catalog.json");
            lock (CatalogStore.Gate) // #44
            {
                config = IndexerConfig.Load(configPath);
                target = config.FindById(target.MemoryId);
                if (target is null) return Results.NotFound(new ErrorResponse("Onbekende Memory."));

                config.SetDateOverride(target.MemoryId, date);

                if (target.IndexedAt is not null)
                {
                    var catalog = CatalogStore.Load(catalogPath);
                    if (catalog.Memories.Any(m => m.Id == target.MemoryId))
                    {
                        CatalogStore.Save(CatalogStore.SetDate(catalog, target.MemoryId, target.EffectiveDate), catalogPath);
                        MarkCatalogPending(configPath);
                    }
                }

                config.Save(configPath);
                return Results.Json(BuildMemoryViews(configPath), JsonOptions.Default);
            }
        });

        app.MapGet("/api/gazetteer", () =>
        {
            var (gazetteer, _, error) = LoadGazetteer(configPath,
                resolved => Results.NotFound(new ErrorResponse($"Gazetteer niet gevonden op {resolved}.")));
            if (error is not null) return error;

            return Results.Json(new GazetteerView(gazetteer!.Entries), JsonOptions.Default);
        });

        app.MapGet("/api/gazetteer/suggest", async (string name, NominatimClient nominatim, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(name))
                return Results.BadRequest(new ErrorResponse("Destination-naam mag niet leeg zijn."));

            NominatimSuggestion? suggestion;
            try
            {
                suggestion = await nominatim.Search(name, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                return Results.Json(new ErrorResponse($"Nominatim niet bereikbaar: {ex.Message}"), JsonOptions.Default, statusCode: 502);
            }

            return suggestion is null
                ? Results.NotFound(new ErrorResponse($"Geen resultaat gevonden voor '{name}'."))
                : Results.Json(suggestion, JsonOptions.Default);
        });

        app.MapPut("/api/gazetteer/entries", (GazetteerEntryRequest body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name))
                return Results.BadRequest(new ErrorResponse("Destination-naam mag niet leeg zijn."));
            if (body.Lat is < -90 or > 90)
                return Results.BadRequest(new ErrorResponse("Latitude moet tussen -90 en 90 liggen."));
            if (body.Lon is < -180 or > 180)
                return Results.BadRequest(new ErrorResponse("Longitude moet tussen -180 en 180 liggen."));

            var (gazetteer, resolved, error) = LoadGazetteer(configPath,
                r => Results.BadRequest(new ErrorResponse($"Gazetteer niet gevonden op {r}. Maak 'm eerst aan.")));
            if (error is not null) return error;

            gazetteer!.Upsert(body.Name, new Coordinate(body.Lat, body.Lon));
            gazetteer.Save(resolved);
            return Results.Json(new GazetteerView(gazetteer.Entries), JsonOptions.Default);
        });

        app.MapDelete("/api/gazetteer/entries/{name}", (string name) =>
        {
            var (gazetteer, resolved, error) = LoadGazetteer(configPath,
                r => Results.BadRequest(new ErrorResponse($"Gazetteer niet gevonden op {r}.")));
            if (error is not null) return error;

            gazetteer!.Remove(name);
            gazetteer.Save(resolved);
            return Results.Json(new GazetteerView(gazetteer.Entries), JsonOptions.Default);
        });

        app.MapGet("/api/settings", () => Results.Json(BuildSettingsView(configPath), JsonOptions.Default));

        app.MapPut("/api/settings/output-folder", (PathRequest body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Path))
                return Results.BadRequest(new ErrorResponse("Output-locatie mag niet leeg zijn."));

            try
            {
                ResolveRelativeToConfig(configPath, body.Path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Results.BadRequest(new ErrorResponse($"Ongeldig pad: {ex.Message}"));
            }

            var config = IndexerConfig.Load(configPath);
            config.OutputFolder = body.Path;
            config.Save(configPath);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapPut("/api/settings/curation-folder", (PathRequest body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Path))
                return Results.BadRequest(new ErrorResponse("Curatie- en logs-locatie mag niet leeg zijn."));

            try
            {
                ResolveRelativeToConfig(configPath, body.Path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Results.BadRequest(new ErrorResponse($"Ongeldig pad: {ex.Message}"));
            }

            var config = IndexerConfig.Load(configPath);
            config.CurationFolder = body.Path;
            config.Save(configPath);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapPut("/api/settings/source-folders-root", (PathRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            if (!string.IsNullOrWhiteSpace(body.Path))
            {
                try
                {
                    ResolveRelativeToConfig(configPath, body.Path);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return Results.BadRequest(new ErrorResponse($"Ongeldig pad: {ex.Message}"));
                }
            }

            config.SourceFoldersRoot = body.Path ?? "";
            config.Save(configPath);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapPut("/api/settings/nas-credentials", (NasCredentialsRequest body) =>
        {
            var config = IndexerConfig.Load(configPath);
            var host = UncHost(config.SourceFoldersRoot);
            if (host is null)
                return Results.BadRequest(new ErrorResponse(
                    "Stel eerst een Source Folders-basismap in met een netwerkpad (\\\\server\\...)."));
            if (string.IsNullOrWhiteSpace(body.Username))
                return Results.BadRequest(new ErrorResponse("Gebruikersnaam mag niet leeg zijn."));
            if (string.IsNullOrWhiteSpace(body.Password))
                return Results.BadRequest(new ErrorResponse("Wachtwoord mag niet leeg zijn."));

            try
            {
                CredentialStore.Save(host, body.Username, body.Password);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }

            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapDelete("/api/settings/nas-credentials", () =>
        {
            var config = IndexerConfig.Load(configPath);
            var host = UncHost(config.SourceFoldersRoot);
            if (host is not null) CredentialStore.Delete(host);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapPost("/api/settings/test-connection", () =>
        {
            var config = IndexerConfig.Load(configPath);
            var host = UncHost(config.SourceFoldersRoot);
            if (host is null)
                return Results.BadRequest(new ErrorResponse(
                    "Stel eerst een Source Folders-basismap in met een netwerkpad (\\\\server\\...)."));

            var lines = new List<string>();
            var ok = true;

            var sourceRoot = ResolveRelativeToConfig(configPath, config.SourceFoldersRoot);
            try
            {
                // Directory.Exists swallows UnauthorizedAccessException/IOException and just
                // returns false, which would mask exactly the failures this button exists to
                // catch (bad credentials, an unreachable share) behind a generic "not found".
                // Calling GetDirectories directly lets those specific exceptions surface.
                var folderCount = Directory.GetDirectories(sourceRoot).Length;
                lines.Add($"Source Folders-basismap: verbinding gelukt — {folderCount} map(pen) gevonden op {host}.");
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
            {
                ok = false;
                lines.Add($"Source Folders-basismap: {ex.Message}");
            }

            // The NAS user has scoped read/write, and this credential applies
            // per host, not per path — so when a write location is on the
            // same NAS, it's covered automatically. Test it the same way:
            // for real, not just "is it configured". A write test, not a read
            // test, since that's what indexing actually needs there.
            void TestWriteAccess(string label, string resolved)
            {
                if (UncHost(resolved) is not { } writeHost) return;

                try
                {
                    Directory.CreateDirectory(resolved);
                    var marker = Path.Combine(resolved, $".rememberwhen-test-{Guid.NewGuid():n}");
                    File.WriteAllText(marker, "");
                    File.Delete(marker);
                    lines.Add($"{label}: schrijftoegang bevestigd op {writeHost}.");
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
                {
                    ok = false;
                    lines.Add($"{label}: {ex.Message}");
                }
            }

            TestWriteAccess("Output-locatie", ResolveRelativeToConfig(configPath, config.OutputFolder));
            TestWriteAccess("Curatie- en logs-locatie", ResolveRelativeToConfig(configPath, config.CurationFolder));

            var message = string.Join("\n", lines);
            return ok ? Results.Json(new TestConnectionResult(message)) : Results.BadRequest(new ErrorResponse(message));
        });

        app.MapPut("/api/settings/gazetteer-path", (PathRequest body) =>
        {
            if (string.IsNullOrWhiteSpace(body.Path))
                return Results.BadRequest(new ErrorResponse("Gazetteer-pad mag niet leeg zijn."));

            var config = IndexerConfig.Load(configPath);
            config.GazetteerPath = body.Path;
            config.Save(configPath);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.MapPost("/api/settings/gazetteer-file", () =>
        {
            var config = IndexerConfig.Load(configPath);
            var resolved = ResolveRelativeToConfig(configPath, config.GazetteerPath);
            if (File.Exists(resolved))
                return Results.BadRequest(new ErrorResponse($"Gazetteer bestaat al op {resolved}."));

            Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
            Gazetteer.CreateEmpty().Save(resolved);
            return Results.Json(BuildSettingsView(configPath), JsonOptions.Default);
        });

        app.Run();
    }

    private static List<MemoryView> BuildMemoryViews(string configPath)
    {
        // One snapshot: a handler that changes both (a rename, a reindex)
        // holds this lock for its whole Load-mutate-Save, so reading the
        // config outside it could pair the old config with the new catalogue.
        IndexerConfig config;
        RwCatalog catalog;
        lock (CatalogStore.Gate)
        {
            config = IndexerConfig.Load(configPath);
            catalog = CatalogStore.Load(Path.Combine(ResolveRelativeToConfig(configPath, config.OutputFolder), "catalog.json"));
        }

        var curationFolder = ResolveRelativeToConfig(configPath, config.CurationFolder);
        return MemoryViews.Build(config, catalog, Directory.Exists, VersionedMediaUrl,
            memoryId => File.Exists(ItemMap.PathFor(curationFolder, memoryId)));
    }

    // catalog.json changed: it goes out with the next publish.
    private static void MarkCatalogPending(string configPath)
    {
        var pendingPublishPath = PendingPublishPath(configPath);
        PendingPublish.Save(pendingPublishPath, PendingPublish.AddFile(PendingPublish.Load(pendingPublishPath), "catalog.json"));
    }

    // A rotate or a new cover overwrites a derivative file at the exact same
    // path — the URL alone can't tell a viewer anything changed. Reported
    // live: the /media/ route already sends Cache-Control: no-store, but the
    // browser still doesn't reliably re-fetch a same-URL <img> it's already
    // rendered once in the document (a hard refresh always showed the new
    // content; an in-page re-render didn't). Versioning the URL sidesteps
    // that entirely — a changed file is, to every cache anywhere,
    // unambiguously a different URL. MediaVersion.Get is an in-memory lookup
    // (see there for why — a per-file stat() here once cost 16+ seconds).
    private static string VersionedMediaUrl(string relativePath) =>
        $"/{relativePath.Replace('\\', '/')}?v={MediaVersion.Get(relativePath)}";

    private static SettingsView BuildSettingsView(string configPath)
    {
        var config = IndexerConfig.Load(configPath);
        var gazetteerPath = ResolveRelativeToConfig(configPath, config.GazetteerPath);
        var outputFolder = ResolveRelativeToConfig(configPath, config.OutputFolder);
        var curationFolder = ResolveRelativeToConfig(configPath, config.CurationFolder);
        var sourceFoldersRootResolved = string.IsNullOrWhiteSpace(config.SourceFoldersRoot)
            ? null
            : ResolveRelativeToConfig(configPath, config.SourceFoldersRoot);
        var nasCredentialsHost = UncHost(config.SourceFoldersRoot);

        return new SettingsView(
            config.GazetteerPath, gazetteerPath, File.Exists(gazetteerPath),
            config.OutputFolder, outputFolder,
            config.CurationFolder, curationFolder,
            config.SourceFoldersRoot, sourceFoldersRootResolved,
            nasCredentialsHost, nasCredentialsHost is null ? null : CredentialStore.TryGetUsername(nasCredentialsHost));
    }

    // \\server\share\... -> "server". Null for anything not shaped like a
    // UNC path (a local drive letter has no server to hold credentials for).
    private static string? UncHost(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        var trimmed = path.TrimStart('\\');
        var separatorIndex = trimmed.IndexOfAny(['\\', '/']);
        var host = separatorIndex < 0 ? trimmed : trimmed[..separatorIndex];
        return string.IsNullOrWhiteSpace(host) ? null : host;
    }

    private static (Gazetteer? Gazetteer, string ResolvedPath, IResult? Error) LoadGazetteer(
        string configPath, Func<string, IResult> notFound)
    {
        var config = IndexerConfig.Load(configPath);
        var resolved = ResolveRelativeToConfig(configPath, config.GazetteerPath);
        return File.Exists(resolved)
            ? (Gazetteer.Load(resolved), resolved, null)
            : (null, resolved, notFound(resolved));
    }

    private static string ResolveRelativeToConfig(string configPath, string maybeRelative) =>
        Path.IsPathRooted(maybeRelative)
            ? maybeRelative
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, maybeRelative));

    // Lives next to config.json — operator-local bookkeeping, not part of
    // the published output, same reasoning as config.json itself.
    private static string PendingPublishPath(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "pending-publish.json");
}

public sealed record PathRequest(string Path);

public sealed record GazetteerEntryRequest(string Name, double Lat, double Lon);

public sealed record NewMemoryRequest(string? Name, string? Path);

public sealed record IndexMemoryRequest(string? MemoryId);

public sealed record MemoryFolderRequest(string MemoryId, string Path);

public sealed record SetCoverRequest(string MemoryId, string ItemId);

public sealed record RotateMediaItemRequest(string MemoryId, string ItemId);

public sealed record SetDestinationRequest(string MemoryId, string? DestinationName);

public sealed record SetDateRequest(string MemoryId, string? Date);

public sealed record RenameMemoryRequest(string MemoryId, string MemoryName);

public sealed record ErrorResponse(string Error);

public sealed record MediaItemView(string Id, string Url, MediaKind Type, DateTimeOffset? CapturedAt, bool IsCover);

public sealed record SettingsView(
    string GazetteerPath, string GazetteerPathResolved, bool GazetteerExists,
    string OutputFolder, string OutputFolderResolved,
    string CurationFolder, string CurationFolderResolved,
    string SourceFoldersRoot, string? SourceFoldersRootResolved,
    string? NasCredentialsHost, string? NasCredentialsUsername);

public sealed record NasCredentialsRequest(string Username, string Password);

public sealed record TestConnectionResult(string Message);

public sealed record GazetteerView(IReadOnlyDictionary<string, Coordinate> Entries);

public sealed record PendingPublishView(bool HasPending);

public sealed record StripImagesView(int Missing, string? RunId);

public sealed record RunSummary(
    string Id, string Kind, string? MemoryId, RunStatus Status, DateTimeOffset StartedAt, string? Error,
    int? ProgressCurrent, int? ProgressTotal, int IdleSeconds);

public sealed record RunView(
    RunStatus Status, List<string> Log, string? Error, string? CatalogPath,
    int? ProgressCurrent, int? ProgressTotal, int IdleSeconds = 0);
