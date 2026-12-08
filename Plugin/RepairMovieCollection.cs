using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Providers.Plugins.Tmdb;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class RepairMovieCollection(
    IServerApplicationPaths paths,
    ILibraryManager library,
    IProviderManager providers,
    ILibraryMonitor monitor,
    TmdbClientManager tmdb) : IScheduledTask
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-collections");

    public string Name => "Repair Verified Movie Collection Metadata";
    public string Key => "OriginalLanguageCollectionRepair";
    public string Description => "Correct a verified stale collection ID without replacing other movie metadata.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var selectionPath = Path.Combine(_directory, "selection.json");
        var selection = JsonSerializer.Deserialize<Selection[]>(File.ReadAllBytes(selectionPath), Json);
        if (selection is not { Length: > 0 and <= 5 } || selection.Select(x => x.MovieId).Distinct().Count() != selection.Length)
        {
            throw new InvalidDataException("Choose one to five distinct movies with incorrect collections.");
        }

        var run = Path.Combine(_directory, "runs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        File.Move(selectionPath, Path.Combine(run, "selection.json"));
        for (var index = 0; index < selection.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ClearAsync(selection[index], run, cancellationToken).ConfigureAwait(false);
            progress.Report((index + 1) * 100d / selection.Length);
        }
    }

    private async Task ClearAsync(Selection selection, string run, CancellationToken cancellationToken)
    {
        var movie = library.GetItemById<Movie>(selection.MovieId);
        var tmdbId = selection.TmdbMovieId.ToString(CultureInfo.InvariantCulture);
        var oldId = selection.IncorrectCollectionId.ToString(CultureInfo.InvariantCulture);
        if (movie is null || movie.IsLocked || movie.PrimaryVersionId.HasValue || movie.LocalAlternateVersions.Length > 0
            || movie.GetProviderId(MetadataProvider.Tmdb) != tmdbId
            || movie.GetProviderId(MetadataProvider.TmdbCollection) != oldId
            || (movie.CollectionName is { Length: > 0 } name
                && !name.Equals(selection.IncorrectCollectionName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("The movie or disputed collection no longer matches the selection.");
        }

        var source = await tmdb.GetMovieAsync(selection.TmdbMovieId, "en-US", null, movie.GetPreferredMetadataCountryCode(), cancellationToken)
            .ConfigureAwait(false);
        if (source?.Id != selection.TmdbMovieId || source.BelongsToCollection?.Id != selection.CorrectCollectionId
            || selection.PreserveLocalCollectionName && source.BelongsToCollection is not null)
        {
            throw new InvalidDataException("TMDb did not confirm the requested collection correction.");
        }

        var correctedId = source.BelongsToCollection?.Id.ToString(CultureInfo.InvariantCulture);
        var correctedName = source.BelongsToCollection?.Name;
        var primary = providers.GetMetadataSavers(movie, library.GetLibraryOptions(movie)).OfType<IMetadataFileSaver>()
            .FirstOrDefault(saver => saver.Name.Equals("Nfo", StringComparison.OrdinalIgnoreCase))?.GetSavePath(movie);
        if (primary is null || !File.Exists(primary))
        {
            throw new InvalidDataException("The movie has no active NFO.");
        }

        var edits = new[] { primary, Path.ChangeExtension(movie.Path, ".nfo") }.Distinct(StringComparer.Ordinal)
            .Where(File.Exists).Select(path => Prepare(path, tmdbId, oldId, selection, correctedId, correctedName)).ToArray();
        var backup = Path.Combine(run, movie.Id.ToString("N"));
        Directory.CreateDirectory(backup);
        var oldName = movie.CollectionName;
        File.WriteAllBytes(Path.Combine(backup, "before.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            movie.Id,
            movie.Name,
            movie.CollectionName,
            movie.ProviderIds,
            Paths = edits.Select(edit => edit.Path)
        }, Json));
        foreach (var edit in edits)
        {
            File.WriteAllBytes(Path.Combine(backup, Path.GetFileName(edit.Path)), edit.Before);
            if (!File.ReadAllBytes(edit.Path).AsSpan().SequenceEqual(edit.Before))
            {
                throw new InvalidDataException("An NFO changed while preparing the repair.");
            }
        }

        var written = new List<Edit>();
        try
        {
            foreach (var edit in edits)
            {
                monitor.ReportFileSystemChangeBeginning(edit.Path);
                written.Add(edit);
                MovieBackfill.WriteAtomic(edit.Path, edit.After, edit.ModifiedAt);
            }

            if (correctedId is null)
            {
                movie.ProviderIds.Remove(MetadataProvider.TmdbCollection.ToString());
            }
            else
            {
                movie.SetProviderId(MetadataProvider.TmdbCollection, correctedId);
            }

            if (!selection.PreserveLocalCollectionName)
            {
                movie.CollectionName = correctedName;
            }
            await movie.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            movie.SetProviderId(MetadataProvider.TmdbCollection, oldId);
            movie.CollectionName = oldName;
            foreach (var edit in written)
            {
                MovieBackfill.WriteAtomic(edit.Path, edit.Before, edit.ModifiedAt);
            }

            await movie.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            foreach (var edit in written)
            {
                monitor.ReportFileSystemChangeComplete(edit.Path, false);
            }
        }
    }

    private static Edit Prepare(string path, string movieId, string collectionId, Selection selection, string? correctedId, string? correctedName)
    {
        var modifiedAt = File.GetLastWriteTimeUtc(path);
        var before = File.ReadAllBytes(path);
        using var stream = new MemoryStream(before);
        var xml = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        var root = xml.Root;
        var id = (string?)root?.Element("tmdbid") ?? root?.Elements("uniqueid").FirstOrDefault(e =>
            string.Equals((string?)e.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase))?.Value;
        if (root?.Name != "movie" || id != movieId)
        {
            throw new InvalidDataException("An NFO belongs to a different movie.");
        }

        var set = root.Element("set");
        var embeddedName = (string?)set?.Element("name") ?? set?.Value.Trim();
        var identifiers = root.Elements().Where(e => e.Name.LocalName is "collectionnumber" or "tmdbcollectionid" or "tmdbcol"
            || e.Name.LocalName == "uniqueid" && string.Equals((string?)e.Attribute("type"), "TmdbCollection", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (identifiers.Any(e => e.Value.Trim() != collectionId)
            || ((string?)set?.Attribute("tmdbcolid") is string setId && setId.Trim() != collectionId)
            || (!string.IsNullOrEmpty(embeddedName)
                && !embeddedName.Equals(selection.IncorrectCollectionName, StringComparison.OrdinalIgnoreCase)
                && !embeddedName.Equals(selection.AlternateIncorrectCollectionName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("An NFO refers to a different collection.");
        }

        foreach (var element in identifiers)
        {
            element.Remove();
        }

        set?.Attribute("tmdbcolid")?.Remove();
        if (!selection.PreserveLocalCollectionName)
        {
            if (set is not null && correctedName is not null)
            {
                set.SetElementValue("name", correctedName);
            }
            else if (correctedName is not null)
            {
                root.Add(new XElement("set", new XElement("name", correctedName)));
            }
            else
            {
                set?.Remove();
            }
        }

        if (correctedId is not null)
        {
            root.Add(new XElement("collectionnumber", correctedId));
        }

        return new Edit(path, before, MovieBackfill.SerializeNfo(xml), modifiedAt);
    }

    private sealed record Selection(Guid MovieId, int TmdbMovieId, int IncorrectCollectionId, string IncorrectCollectionName,
        int? CorrectCollectionId, string? AlternateIncorrectCollectionName, bool PreserveLocalCollectionName);

    private sealed record Edit(string Path, byte[] Before, byte[] After, DateTime ModifiedAt);
}
