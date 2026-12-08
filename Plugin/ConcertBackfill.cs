using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class ConcertBackfill(
    IServerApplicationPaths paths, ILibraryManager library, ILibraryMonitor monitor, ILogger<ConcertBackfill> logger) : IScheduledTask
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _scopes = Path.Combine(paths.DataPath, "original-language-backfill", "new-library-video.json");
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-concert-backfill");

    public string Name => "Apply Selected Original Language Concerts";
    public string Key => "OriginalLanguageConcertBackfill";
    public string Description => "Apply reviewed original-language metadata and confirmed TMDb ID corrections to selected concerts.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var manifest = Path.Combine(_directory, "selection.json");
        var selection = JsonSerializer.Deserialize<Selection>(File.ReadAllBytes(manifest), Json);
        if (selection?.Items is not { Length: > 0 and <= 50 } rows
            || rows.Select(row => row.Id).Distinct().Count() != rows.Length
            || rows.Any(row => row.Sidecars is not { Length: > 0 and <= 4 })
            || rows.SelectMany(row => row.Sidecars).GroupBy(x => x.Path, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            throw new InvalidDataException("Choose at most 50 distinct concerts with unshared sidecars.");
        }

        using var profile = JsonDocument.Parse(File.ReadAllBytes(_scopes));
        var roots = profile.RootElement.GetProperty("libraries").GetProperty("concerts").EnumerateArray()
            .Select(x => Path.TrimEndingDirectorySeparator(x.GetString()!) + Path.DirectorySeparatorChar).ToArray();
        var run = Path.Combine(_directory, "runs", selection.RunId.ToString("N"));
        Directory.CreateDirectory(run);
        File.Move(manifest, Path.Combine(run, "selection.json"));

        var results = new List<Result>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var item = library.GetItemById<MusicVideo>(row.Id);
                if (item is null || item.Path != row.Path || !CanApply(item, row.Before) || item.PrimaryVersionId.HasValue
                    || !roots.Any(root => item.Path.StartsWith(root, StringComparison.Ordinal))
                    || !int.TryParse(row.After.TmdbId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                {
                    throw new InvalidDataException("The concert has moved, is protected or changed since review.");
                }

                var versions = GetValidatedVersions(item, row);
                await ApplyAsync(item, row, versions).ConfigureAwait(false);
                results.Add(new Result(row.Id, "applied", null));
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Could not localize concert {ConcertId}", row.Id);
                results.Add(new Result(row.Id, "error", error.Message));
            }

            MovieBackfill.WriteAtomic(Path.Combine(run, "results.json"), JsonSerializer.SerializeToUtf8Bytes(results, Json));
            progress.Report(100d * results.Count / rows.Length);
        }
    }

    private IReadOnlyList<MusicVideo> GetValidatedVersions(MusicVideo item, Row row)
    {
        var proposed = row.Alternates ?? [];
        if (proposed.Length != item.LocalAlternateVersions.Length
            || !item.LocalAlternateVersions.ToHashSet(StringComparer.Ordinal).SetEquals(proposed.Select(x => x.Path)))
        {
            throw new InvalidDataException("Review every linked concert version before updating their shared NFO.");
        }

        var versions = new List<MusicVideo> { item };
        foreach (var entry in proposed)
        {
            var alternate = library.GetItemById<MusicVideo>(entry.Id);
            if (alternate is null || alternate.Path != entry.Path || alternate.PrimaryVersionId != item.Id
                || !CanApply(alternate, row.Before) || !File.Exists(alternate.Path)
                || Path.ChangeExtension(alternate.Path, ".nfo") != Path.ChangeExtension(item.Path, ".nfo")
                || row.Sidecars.Length != 1 || row.Sidecars[0].Path != Path.ChangeExtension(alternate.Path, ".nfo"))
            {
                throw new InvalidDataException("A linked concert version or its shared NFO changed since review.");
            }

            versions.Add(alternate);
        }

        return versions;
    }

    private async Task ApplyAsync(MusicVideo item, Row row, IReadOnlyList<MusicVideo> versions)
    {
        var candidates = IncomingNfoLocalizer.Sidecars<MusicVideo>(item.Path).ToHashSet(StringComparer.Ordinal);
        if (Directory.Exists(item.Path))
        {
            candidates.Add(Path.Combine(item.Path, Path.GetFileName(item.Path) + ".nfo"));
            candidates.Add(Path.Combine(item.Path, "BDMV", "index.nfo"));
            candidates.Add(Path.Combine(item.Path, "VIDEO_TS", "VIDEO_TS.nfo"));
        }

        var edits = row.Sidecars.Select(sidecar => PlanEdit(sidecar, row, candidates)).ToArray();
        var written = new List<Edit>();
        var touchedItems = new List<MusicVideo>();
        try
        {
            foreach (var edit in edits)
            {
                if (!File.ReadAllBytes(edit.Path).AsSpan().SequenceEqual(edit.Before))
                {
                    throw new InvalidDataException("The concert NFO changed during the update.");
                }

                if (!edit.Before.AsSpan().SequenceEqual(edit.After))
                {
                    Write(edit, edit.After);
                    written.Add(edit);
                }
            }

            if (row.Before != row.After)
            {
                foreach (var version in versions)
                {
                    touchedItems.Add(version);
                    Set(version, row.After);
                    await version.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var edit in written)
            {
                try
                {
                    Write(edit, edit.Before);
                }
                catch (Exception rollbackFailure)
                {
                    errors.Add(rollbackFailure);
                }
            }

            foreach (var version in touchedItems)
            {
                try
                {
                    Set(version, row.Before);
                    await version.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackFailure)
                {
                    errors.Add(rollbackFailure);
                }
            }

            if (errors.Count > 1)
            {
                throw new AggregateException("Concert update rollback requires attention.", errors);
            }

            throw;
        }
    }

    private static Edit PlanEdit(Sidecar sidecar, Row row, HashSet<string> candidates)
    {
        if (!candidates.Contains(sidecar.Path)
            || new FileInfo(sidecar.Path) is not { Exists: true, LinkTarget: null, Length: <= 4 * 1024 * 1024 })
        {
            throw new InvalidDataException("The concert NFO is no longer eligible.");
        }

        var before = File.ReadAllBytes(sidecar.Path);
        if (!Convert.ToHexString(SHA256.HashData(before)).Equals(sidecar.Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The concert NFO changed after review.");
        }

        using var input = new MemoryStream(before);
        using var reader = XmlReader.Create(input, new XmlReaderSettings { MaxCharactersInDocument = 4 * 1024 * 1024 });
        var xml = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (xml.Root is not { } root || root.Name.LocalName is not ("musicvideo" or "movie" or "video")
            || IncomingNfoLocalizer.Elements(root, "lockdata").Any(x => x.Value.Trim() == "1" || x.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            || IncomingNfoLocalizer.Elements(root, "lockedfields").Any(x => !string.IsNullOrWhiteSpace(x.Value)))
        {
            throw new InvalidDataException("The concert NFO is locked or uses an unsupported format.");
        }

        var tmdb = IncomingNfoLocalizer.Elements(root, "tmdbid")
            .Concat(IncomingNfoLocalizer.Elements(root, "uniqueid").Where(x => string.Equals((string?)x.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var id = row.Before.TmdbId;
        if (tmdb.Any(x => !string.IsNullOrWhiteSpace(x.Value) && x.Value.Trim() != id))
        {
            throw new InvalidDataException("Jellyfin and the concert NFO disagree on the original TMDb ID.");
        }

        var unedited = new XDocument(xml);
        IncomingNfoLocalizer.SetText(root, row.After.Title, "title", "name", "localtitle");
        IncomingNfoLocalizer.SetText(root, row.After.Overview, "plot", "outline", "review");
        IncomingNfoLocalizer.SetText(root, row.After.OriginalTitle, "originaltitle");
        IncomingNfoLocalizer.SetText(root, row.After.OriginalLanguage, "originallanguage");
        if (row.After.TmdbId != id)
        {
            foreach (var entry in tmdb)
            {
                entry.Value = row.After.TmdbId!;
            }

            if (!IncomingNfoLocalizer.Elements(root, "tmdbid").Any())
            {
                root.Add(new XElement("tmdbid", row.After.TmdbId));
            }

            if (!tmdb.Any(x => x.Name.LocalName.Equals("uniqueid", StringComparison.OrdinalIgnoreCase)))
            {
                root.Add(new XElement("uniqueid", new XAttribute("type", "tmdb"), row.After.TmdbId));
            }
        }

        return new Edit(sidecar.Path, before, XNode.DeepEquals(unedited, xml) ? before : MovieBackfill.SerializeNfo(xml),
            File.GetLastWriteTimeUtc(sidecar.Path));
    }

    private void Write(Edit edit, byte[] data)
    {
        monitor.ReportFileSystemChangeBeginning(edit.Path);
        try
        {
            MovieBackfill.WriteAtomic(edit.Path, data, edit.ModifiedAt);
        }
        finally
        {
            monitor.ReportFileSystemChangeComplete(edit.Path, false);
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool CanApply(MusicVideo item, Fields before)
        => !item.IsLocked && item.LockedFields.Length == 0 && !item.IsVirtualItem && !item.ExtraType.HasValue
            && string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage) && Read(item) == before;

    private static Fields Read(MusicVideo item) => new(item.Name, Clean(item.Overview), Clean(item.OriginalTitle),
        Clean(item.OriginalLanguage), Clean(item.GetProviderId(MetadataProvider.Tmdb)));

    private static void Set(MusicVideo item, Fields data)
    {
        item.Name = data.Title;
        item.Overview = data.Overview;
        item.OriginalTitle = data.OriginalTitle;
        item.OriginalLanguage = data.OriginalLanguage;
        if (data.TmdbId is null)
        {
            item.ProviderIds.Remove("Tmdb");
        }
        else
        {
            item.SetProviderId(MetadataProvider.Tmdb, data.TmdbId);
        }
    }

    private sealed record Fields(string Title, string? Overview, string? OriginalTitle, string? OriginalLanguage, string? TmdbId);
    private sealed record Sidecar(string Path, string Hash);
    private sealed record Edit(string Path, byte[] Before, byte[] After, DateTime ModifiedAt);
    private sealed record Alternate(Guid Id, string Path);
    private sealed record Row(Guid Id, string Path, Fields Before, Fields After, Sidecar[] Sidecars, Alternate[]? Alternates);
    private sealed record Selection(Guid RunId, Row[] Items);
    private sealed record Result(Guid Id, string Status, string? Reason);
}
