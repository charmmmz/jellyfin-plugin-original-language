using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class TelevisionBackfill(
    IServerApplicationPaths paths, ILibraryManager library, ILibraryMonitor monitor, FirstImportLanguage preferences,
    ILogger<TelevisionBackfill> logger) : IScheduledTask
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _config = Path.Combine(paths.DataPath, "original-language-backfill", "new-library-video.json");
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-tv-backfill");

    public string Name => "Apply Selected Original Language TV and Anime";
    public string Key => "OriginalLanguageTelevisionBackfill";
    public string Description => "Apply reviewed title and overview changes to selected series, seasons and episodes.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var selectionPath = Path.Combine(_directory, "selection.json");
        var selection = JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(selectionPath), Json);
        if (selection is null || selection.Items is not { Length: > 0 and <= 600 }
            || selection.Items.Select(row => row.Id).Distinct().Count() != selection.Items.Length
            || selection.Items.Select(row => row.NfoPath).Distinct(StringComparer.Ordinal).Count() != selection.Items.Length
            || selection.ContextParents is { Length: > 80 })
        {
            throw new InvalidDataException("Select up to 600 different TV items and NFO files.");
        }

        using var config = JsonDocument.Parse(File.ReadAllBytes(_config));
        var roots = config.RootElement.GetProperty("libraries").GetProperty("television").EnumerateArray()
            .Select(x => Path.TrimEndingDirectorySeparator(x.GetString()!) + Path.DirectorySeparatorChar).ToArray();
        var run = Path.Combine(_directory, "runs", selection.RunId.ToString("N"));
        Directory.CreateDirectory(run);
        File.Move(selectionPath, Path.Combine(run, "selection.json"));
        var results = new List<Result>();
        var parentNames = new Dictionary<Guid, string>();
        foreach (var row in selection.ContextParents ?? [])
        {
            var parent = library.GetItemById(row.Id);
            if ((parent is Series or Season) && row.Before.Title != row.After.Title
                && Check(parent, row with { Before = row.After }, roots) is null)
            {
                parentNames[row.Id] = row.After.Title;
            }
        }

        foreach (var row in selection.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var item = library.GetItemById(row.Id);
                var reason = Check(item, row, roots);
                if (reason is not null)
                {
                    results.Add(new Result(row.Id, "skipped", reason));
                }
                else
                {
                    var result = await ApplyAsync(item!, row).ConfigureAwait(false);
                    results.Add(result);
                    if (result.Status == "applied" && (item is Series or Season) && row.Before.Title != row.After.Title)
                    {
                        parentNames[row.Id] = row.After.Title;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not apply original-language TV metadata for {ItemId}", row.Id);
                results.Add(new Result(row.Id, "error", ex.Message));
            }

            if (results.Count % 20 == 0 || results.Count == selection.Items.Length)
            {
                MovieBackfill.WriteAtomic(Path.Combine(run, "results.json"), JsonSerializer.SerializeToUtf8Bytes(results, Json));
            }

            progress.Report(90d * results.Count / selection.Items.Length);
        }

        var linked = await SyncLinkedNamesAsync(parentNames, roots, cancellationToken).ConfigureAwait(false);
        MovieBackfill.WriteAtomic(Path.Combine(run, "linked-names.json"), JsonSerializer.SerializeToUtf8Bytes(linked, Json));
        progress.Report(100);
    }

    private async Task<List<Guid>> SyncLinkedNamesAsync(Dictionary<Guid, string> names, string[] roots, CancellationToken cancellationToken)
    {
        var updated = new List<Guid>();
        if (names.Count == 0)
        {
            return updated;
        }

        var items = library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Season, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false
        });
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(item.Path) || !roots.Any(root => item.Path.StartsWith(root, StringComparison.Ordinal)))
            {
                continue;
            }

            var changed = false;
            if (item is IHasSeries child && names.TryGetValue(child.SeriesId, out var seriesName) && child.SeriesName != seriesName)
            {
                child.SeriesName = seriesName;
                changed = true;
            }

            if (item is Episode episode && names.TryGetValue(episode.SeasonId, out var seasonName)
                && episode.SeasonName != seasonName)
            {
                episode.SeasonName = seasonName;
                changed = true;
            }

            if (changed)
            {
                await item.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
                updated.Add(item.Id);
            }
        }

        return updated;
    }

    private string? Check(BaseItem? item, Row row, string[] roots)
    {
        if (item is null || item.Path != row.Path || item.IsVirtualItem || item.IsLocked || item.LockedFields.Length != 0
            || preferences.HasExplicitPreference(item) || Read(item) != row.Before
            || !roots.Any(root => item.Path.StartsWith(root, StringComparison.Ordinal))
            || item is Video video && (video.PrimaryVersionId.HasValue || video.LocalAlternateVersions.Length > 0))
        {
            return "The item moved, changed, is locked or is outside the configured TV libraries.";
        }

        var paths = item switch
        {
            Series => IncomingNfoLocalizer.Sidecars<Series>(item.Path),
            Season => IncomingNfoLocalizer.Sidecars<Season>(item.Path),
            Episode => IncomingNfoLocalizer.Sidecars<Episode>(item.Path),
            _ => []
        };
        if (!paths.Contains(row.NfoPath, StringComparer.Ordinal) || !File.Exists(row.NfoPath)
            || new FileInfo(row.NfoPath) is not { LinkTarget: null, Length: <= 4 * 1024 * 1024 })
        {
            return "The current local sidecar does not match the preview.";
        }

        var seriesId = item switch
        {
            Series series => series.GetProviderId(MetadataProvider.Tmdb),
            Season season => season.GetLookupInfo().SeriesProviderIds.GetValueOrDefault("Tmdb"),
            Episode episode when episode.GetLookupInfo().IndexNumberEnd is null => episode.GetLookupInfo().SeriesProviderIds.GetValueOrDefault("Tmdb"),
            _ => null
        };
        if (!int.TryParse(seriesId, CultureInfo.InvariantCulture, out var showId) || showId != row.SeriesTmdbId
            || Clean(item.GetProviderId(MetadataProvider.Tmdb)) != row.ItemTmdbId
            || item.IndexNumber != row.IndexNumber || item.ParentIndexNumber != row.ParentIndexNumber)
        {
            return "TMDb identity or episode numbering changed after the preview.";
        }

        return null;
    }

    private async Task<Result> ApplyAsync(BaseItem item, Row row)
    {
        var original = File.ReadAllBytes(row.NfoPath);
        if (!Convert.ToHexString(SHA256.HashData(original)).Equals(row.NfoHash, StringComparison.OrdinalIgnoreCase))
        {
            return new Result(row.Id, "skipped", "NFO changed after the preview.");
        }

        using var stream = new MemoryStream(original);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { MaxCharactersInDocument = 4 * 1024 * 1024 });
        var xml = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        var root = xml.Root;
        var expectedRoot = item switch { Series => "tvshow", Season => "season", Episode => "episodedetails", _ => string.Empty };
        if (root is null || root.Name.LocalName != expectedRoot
            || IncomingNfoLocalizer.Elements(root, "lockdata").Any(e => e.Value.Trim() is "1" || e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            || IncomingNfoLocalizer.Elements(root, "lockedfields").Any(e => !string.IsNullOrWhiteSpace(e.Value)))
        {
            return new Result(row.Id, "skipped", "The NFO type or locks do not match the preview.");
        }

        var after = row.After;
        var beforeXml = new XDocument(xml);
        IncomingNfoLocalizer.SetText(root, after.Title, "title", "name", "localtitle");
        IncomingNfoLocalizer.SetText(root, after.Overview, "plot", "outline", "review");
        IncomingNfoLocalizer.SetText(root, after.OriginalTitle, "originaltitle");
        IncomingNfoLocalizer.SetText(root, after.OriginalLanguage, "originallanguage");
        var updateNfo = !XNode.DeepEquals(beforeXml, xml);
        var updateItem = after != row.Before;
        if (!updateNfo && !updateItem)
        {
            return new Result(row.Id, "unchanged", null);
        }

        var mtime = File.GetLastWriteTimeUtc(row.NfoPath);
        monitor.ReportFileSystemChangeBeginning(row.NfoPath);
        var wroteNfo = false;
        try
        {
            if (updateNfo)
            {
                if (!File.ReadAllBytes(row.NfoPath).AsSpan().SequenceEqual(original))
                {
                    return new Result(row.Id, "skipped", "The NFO changed during the write.");
                }

                MovieBackfill.WriteAtomic(row.NfoPath, MovieBackfill.SerializeNfo(xml), mtime);
                wroteNfo = true;
            }

            if (updateItem)
            {
                Set(item, after);
                await item.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            if (wroteNfo)
            {
                MovieBackfill.WriteAtomic(row.NfoPath, original, mtime);
            }

            Set(item, row.Before);
            await item.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            monitor.ReportFileSystemChangeComplete(row.NfoPath, false);
        }

        return new Result(row.Id, "applied", null);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static TextFields Read(BaseItem item) => new(item.Name, Clean(item.Overview), Clean(item.OriginalTitle), Clean(item.OriginalLanguage));

    private static void Set(BaseItem item, TextFields fields)
    {
        item.Name = fields.Title;
        item.Overview = fields.Overview;
        item.OriginalTitle = fields.OriginalTitle;
        item.OriginalLanguage = fields.OriginalLanguage;
    }

    private sealed record TextFields(string Title, string? Overview, string? OriginalTitle, string? OriginalLanguage);
    private sealed record Row(Guid Id, string Path, int SeriesTmdbId, string? ItemTmdbId, int? IndexNumber,
        int? ParentIndexNumber, string NfoPath, string NfoHash, TextFields Before, TextFields After);
    private sealed record Selection(Guid RunId, Row[] Items, Row[]? ContextParents);
    private sealed record Result(Guid Id, string Status, string? Reason);
}
