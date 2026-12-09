using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class PreviewMovieBackfill(MovieBackfill backfill) : IScheduledTask
{
    public string Name => "Preview Original Language Backfill";
    public string Key => "OriginalLanguageBackfillPreview";
    public string Description => "Compare existing movies with TMDb and write a report without updating the library.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => backfill.PreviewAsync(progress, cancellationToken);
}

public sealed class ApplyMovieBackfill(MovieBackfill backfill) : IScheduledTask
{
    public string Name => "Apply Selected Original Language Backfill";
    public string Key => "OriginalLanguageBackfillApply";
    public string Description => "Apply up to five movie IDs explicitly selected from the latest preview.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => backfill.ApplyAsync(progress, cancellationToken);
}

public sealed class MovieBackfill(
    IServerApplicationPaths paths,
    ILibraryManager library,
    IProviderManager providers,
    TmdbClientManager tmdb,
    FirstImportLanguage preferences,
    ILogger<MovieBackfill> logger)
{
    private const int MaxBatchSize = 5;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1);
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-backfill");

    public async Task PreviewAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var movies = GetMovies();
            var sharedPaths = FindSharedNfoPaths(movies);
            var rows = new System.Collections.Concurrent.ConcurrentBag<Row>();
            var count = 0;
            await Parallel.ForEachAsync(movies, new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = 4
            }, async (movie, token) =>
            {
                rows.Add(await InspectAsync(movie, sharedPaths, token).ConfigureAwait(false));
                progress.Report(Interlocked.Increment(ref count) * 100d / movies.Length);
            }).ConfigureAwait(false);

            var report = new Report(Guid.NewGuid(), DateTimeOffset.UtcNow,
                rows.OrderBy(row => row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Id).ToArray());
            SaveJson(Path.Combine(_directory, "preview.json"), report);
            logger.LogInformation("Original language preview {PreviewId}: {Total} movies, {Changed} ready, {Errors} errors",
                report.Id, movies.Length, report.Movies.Count(row => row.Status == "ready"),
                report.Movies.Count(row => row.Status == "error"));
            progress.Report(100);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var report = LoadJson<Report>(Path.Combine(_directory, "preview.json"));
            var selectionPath = Path.Combine(_directory, "selection.json");
            var selection = LoadJson<Selection>(selectionPath);
            if (selection.PreviewId != report.Id || selection.MovieIds is not { Length: > 0 and <= MaxBatchSize }
                || selection.MovieIds.Distinct().Count() != selection.MovieIds.Length)
            {
                throw new InvalidDataException("Select one to five distinct movie IDs from the latest preview.");
            }

            var sharedPaths = FindSharedNfoPaths(GetMovies());
            var selected = new List<(Movie Movie, Row Row, byte[] Nfo)>();
            foreach (var id in selection.MovieIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = report.Movies.SingleOrDefault(row => row.Id == id && row.Status == "ready");
                var movie = library.GetItemById<Movie>(id);
                if (row is null || movie is null || !MatchesPreview(movie, row, sharedPaths))
                {
                    throw new InvalidDataException($"Movie {id} is unavailable, ineligible or changed after the preview.");
                }

                var nfo = File.ReadAllBytes(row.NfoPath!);
                if (Hash(nfo) != row.NfoHash)
                {
                    throw new InvalidDataException($"NFO for movie {id} changed after the preview.");
                }

                selected.Add((movie, row, nfo));
            }

            var runPath = Path.Combine(_directory, "runs", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(runPath);
            File.Move(selectionPath, Path.Combine(runPath, "selection.json"));
            foreach (var (_, row, nfo) in selected)
            {
                var backup = Path.Combine(runPath, row.Id.ToString("N"));
                SaveJson(Path.Combine(backup, "before.json"), row);
                File.WriteAllBytes(Path.Combine(backup, "before.nfo"), nfo);
            }

            var applied = new List<Guid>();
            foreach (var (movie, row, nfo) in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MatchesPreview(movie, row, sharedPaths) || Hash(File.ReadAllBytes(row.NfoPath!)) != row.NfoHash)
                {
                    throw new InvalidDataException($"Movie {row.Id} changed while waiting for its turn.");
                }

                await ApplyMovieAsync(movie, row, nfo).ConfigureAwait(false);
                applied.Add(row.Id);
                SaveJson(Path.Combine(runPath, "applied.json"), applied);
                logger.LogInformation("Applied original language backfill for {MovieId} ({Title})", row.Id, row.After!.Title);
                progress.Report(applied.Count * 100d / selected.Count);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private Movie[] GetMovies() => library.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [BaseItemKind.Movie],
        Recursive = true,
        IsVirtualItem = false
    }).OfType<Movie>().ToArray();

    private string? GetNfoPath(Movie movie) => movie.IsFileProtocol && movie.SupportsLocalMetadata
        ? providers.GetMetadataSavers(movie, library.GetLibraryOptions(movie)).OfType<IMetadataFileSaver>()
            .FirstOrDefault(saver => saver.Name.Equals("Nfo", StringComparison.OrdinalIgnoreCase))?.GetSavePath(movie)
        : null;

    private HashSet<string> FindSharedNfoPaths(IEnumerable<Movie> movies) => movies.Select(GetNfoPath)
        .OfType<string>().GroupBy(path => path, StringComparer.Ordinal)
        .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

    private async Task<Row> InspectAsync(Movie movie, HashSet<string> sharedPaths, CancellationToken cancellationToken)
    {
        var before = Read(movie);
        var row = new Row(movie.Id, before.Title, movie.ProductionYear, movie.Path, movie.DateLastSaved, before, null, null, null, "skipped", null);
        try
        {
            var reason = GetSkipReason(movie, sharedPaths, out var nfoPath);
            if (reason is not null)
            {
                return row with { Reason = reason };
            }

            var nfo = File.ReadAllBytes(nfoPath!);
            var xml = ReadNfo(nfo);
            if (GetNfoTmdbId(xml) != before.TmdbId || GetNfoCollectionId(xml) != before.CollectionId)
            {
                return row with { Reason = "Movie or collection ID differs between Jellyfin and the NFO." };
            }

            var tmdbId = int.Parse(before.TmdbId!, CultureInfo.InvariantCulture);
            var country = movie.GetPreferredMetadataCountryCode();
            var languageHint = OriginalLanguageMovieProvider.GetLocale(before.OriginalLanguage, null) ?? "en-US";
            var source = await tmdb.GetMovieAsync(tmdbId, languageHint, null, country, cancellationToken).ConfigureAwait(false);
            var locale = OriginalLanguageMovieProvider.GetLocale(source?.OriginalLanguage, null);
            if (source is null || source.Id != tmdbId || locale is null || string.IsNullOrWhiteSpace(source.OriginalTitle))
            {
                return row with { Reason = "TMDb did not return a verified original title and language." };
            }

            var localized = locale.Equals(languageHint, StringComparison.OrdinalIgnoreCase)
                ? source
                : await tmdb.GetMovieAsync(tmdbId, locale, null, country, cancellationToken).ConfigureAwait(false);
            if (localized is null || localized.Id != tmdbId)
            {
                return row with { Reason = "Original-language TMDb details were unavailable." };
            }

            var after = before with
            {
                Title = movie.LockedFields.Contains(MetadataField.Name) ? before.Title : source.OriginalTitle,
                Overview = movie.LockedFields.Contains(MetadataField.Overview) || string.IsNullOrWhiteSpace(localized.Overview)
                    ? before.Overview
                    : localized.Overview,
                OriginalTitle = source.OriginalTitle,
                OriginalLanguage = source.OriginalLanguage
            };

            return row with
            {
                After = after,
                Locale = locale,
                NfoPath = nfoPath,
                NfoHash = Hash(nfo),
                Status = after == before && MatchesNfoText(xml, after, movie) ? "unchanged" : "ready"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not preview original language for movie {MovieId}", movie.Id);
            return row with { Status = "error", Reason = ex.GetType().Name };
        }
    }

    private string? GetSkipReason(Movie movie, HashSet<string> sharedPaths, out string? nfoPath)
    {
        nfoPath = null;
        if (movie.IsLocked || preferences.HasExplicitPreference(movie))
        {
            return "Movie is locked or has a per-movie metadata language.";
        }

        if (!int.TryParse(movie.GetProviderId(MetadataProvider.Tmdb), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return "Missing a valid TMDb movie ID.";
        }

        nfoPath = GetNfoPath(movie);
        if (nfoPath is null || !File.Exists(nfoPath))
        {
            return "No existing NFO at the path used by the Jellyfin NFO saver.";
        }

        return movie.PrimaryVersionId.HasValue || movie.LocalAlternateVersions.Length > 0 || sharedPaths.Contains(nfoPath)
            ? "Multiple movie entries or versions share the metadata."
            : null;
    }

    private bool MatchesPreview(Movie movie, Row row, HashSet<string> sharedPaths)
        => movie.DateLastSaved == row.SavedAt && movie.Path == row.Path && Read(movie) == row.Before
            && GetSkipReason(movie, sharedPaths, out var path) is null && path == row.NfoPath;

    private static async Task ApplyMovieAsync(Movie movie, Row row, byte[] originalNfo)
    {
        var nfoPath = row.NfoPath!;
        var after = row.After!;
        var xml = ReadNfo(originalNfo);
        if (!movie.LockedFields.Contains(MetadataField.Name))
        {
            SetElement(xml, "title", after.Title);
        }

        if (!movie.LockedFields.Contains(MetadataField.Overview))
        {
            SetElement(xml, "plot", after.Overview);
        }

        SetElement(xml, "originaltitle", after.OriginalTitle);
        SetElement(xml, "originallanguage", after.OriginalLanguage);
        try
        {
            WriteAtomic(nfoPath, SerializeNfo(xml));
            SetMovie(movie, after);
            // The sidecar is already updated. Avoid native savers rewriting unrelated XML fields.
            await movie.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception updateError)
        {
            SetMovie(movie, row.Before);
            try
            {
                WriteAtomic(nfoPath, originalNfo);
                await movie.UpdateToRepositoryAsync(ItemUpdateType.None, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException("Could not restore the movie and NFO. The original NFO is in the run backup.",
                    updateError, rollbackError);
            }

            throw;
        }
    }

    private static Snapshot Read(Movie movie) => new(movie.Name, movie.Overview, movie.OriginalTitle,
        movie.OriginalLanguage, movie.GetProviderId(MetadataProvider.Tmdb), movie.GetProviderId(MetadataProvider.TmdbCollection),
        movie.CollectionName);

    private static void SetMovie(Movie movie, Snapshot value)
    {
        movie.Name = value.Title;
        movie.Overview = value.Overview;
        movie.OriginalTitle = value.OriginalTitle;
        movie.OriginalLanguage = value.OriginalLanguage;
    }

    private static bool MatchesNfoText(XDocument xml, Snapshot value, Movie movie)
        => (movie.LockedFields.Contains(MetadataField.Name) || Value(xml, "title") == value.Title)
            && (movie.LockedFields.Contains(MetadataField.Overview) || Value(xml, "plot") == value.Overview)
            && Value(xml, "originaltitle") == value.OriginalTitle && Value(xml, "originallanguage") == value.OriginalLanguage;

    private static string? GetNfoTmdbId(XDocument xml) => Value(xml, "tmdbid")
        ?? xml.Root!.Elements("uniqueid").FirstOrDefault(x => string.Equals((string?)x.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase))?.Value;

    private static string? GetNfoCollectionId(XDocument xml) => Value(xml, "collectionnumber")
        ?? xml.Root!.Element("set")?.Element("tmdbid")?.Value;

    private static XDocument ReadNfo(byte[] nfo)
    {
        using var stream = new MemoryStream(nfo);
        var xml = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        return xml.Root?.Name == "movie" ? xml : throw new InvalidDataException("Invalid movie NFO.");
    }

    private static string? Value(XDocument xml, string name)
        => xml.Root!.Element(name)?.Value is { Length: > 0 } value ? value : null;

    private static void SetElement(XDocument xml, string name, string? value)
    {
        if (Value(xml, name) != value)
        {
            xml.Root!.SetElementValue(name, value);
        }
    }

    internal static byte[] SerializeNfo(XDocument xml)
    {
        using var stream = new MemoryStream();
        xml.Save(stream, SaveOptions.DisableFormatting);
        return stream.ToArray();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static T LoadJson<T>(string path) where T : class
        => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException($"Invalid {path}.");

    private static void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(value, Json));
    }

    internal static void WriteAtomic(string path, byte[] bytes, DateTime? modifiedAt = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (!OperatingSystem.IsWindows() && File.Exists(path))
            {
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            }

            if (modifiedAt.HasValue)
            {
                File.SetLastWriteTimeUtc(temporary, modifiedAt.Value);
            }

            File.Move(temporary, path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record Snapshot(string Title, string? Overview, string? OriginalTitle, string? OriginalLanguage,
        string? TmdbId, string? CollectionId, string? CollectionName);

    private sealed record Row(Guid Id, string Title, int? Year, string Path, DateTime SavedAt, Snapshot Before,
        Snapshot? After, string? Locale, string? NfoPath, string Status, string? Reason, string? NfoHash = null);

    private sealed record Report(Guid Id, DateTimeOffset GeneratedAt, Row[] Movies);

    private sealed record Selection(Guid PreviewId, Guid[] MovieIds);
}
