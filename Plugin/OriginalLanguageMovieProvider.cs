using System.Globalization;
using System.IO;
using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using MediaBrowser.Providers.Plugins.Tmdb;
using MediaBrowser.Providers.Plugins.Tmdb.Movies;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class OriginalLanguageMovieProvider(
    IServerApplicationPaths paths,
    ILibraryManager libraryManager,
    TmdbClientManager tmdb,
    IHttpClientFactory httpClientFactory,
    MovieCreditsBeforeNfo movieCredits,
    FirstImportLanguage preferences,
    ILogger<OriginalLanguageMovieProvider> logger)
    : IRemoteMetadataProvider<Movie, MovieInfo>, IHasOrder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _settingsDirectory = Path.Combine(paths.DataPath, "original-language-backfill");
    private readonly TmdbMovieProvider _provider = new(libraryManager, tmdb, httpClientFactory);

    public string Name => "TMDb (Original Language)";

    public int Order => 1;

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        => _provider.GetImageResponse(url, cancellationToken);

    public async Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo, CancellationToken cancellationToken)
    {
        var results = await _provider.GetSearchResults(searchInfo, cancellationToken).ConfigureAwait(false);
        foreach (var result in results)
        {
            result.SearchProviderName = Name;
        }

        return results;
    }

    public Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken cancellationToken)
        => FetchAsync(info, false, cancellationToken);

    internal Task<MetadataResult<Movie>> GetIncomingNfoMetadata(MovieInfo info, CancellationToken cancellationToken)
        => FetchAsync(info, true, cancellationToken);

    private async Task<MetadataResult<Movie>> FetchAsync(MovieInfo info, bool incomingNfo, CancellationToken cancellationToken)
    {
        var existing = string.IsNullOrEmpty(info.Path) ? null : libraryManager.FindByPath(info.Path, null) as Movie;
        var settingsPath = Path.Combine(_settingsDirectory, "new-movies.json");
        var firstImport = File.Exists(settingsPath);
        if (firstImport)
        {
            var settings = JsonSerializer.Deserialize<NewMovies>(File.ReadAllBytes(settingsPath), Json);
            if (settings is null || !IsFirstImport(info, existing, settings)
                || !incomingNfo && IncomingNfoLocalizer.Sidecars<Movie>(info.Path).Any(File.Exists))
            {
                return new MetadataResult<Movie>();
            }
        }
        else if (incomingNfo || File.Exists(Path.Combine(_settingsDirectory, "backfill-only")))
        {
            return new MetadataResult<Movie>();
        }

        var baseline = await _provider.GetMetadata(info, cancellationToken).ConfigureAwait(false);
        if (!baseline.HasMetadata || !int.TryParse(
                baseline.Item.GetProviderId(MetadataProvider.Tmdb), CultureInfo.InvariantCulture, out var tmdbId))
        {
            return incomingNfo ? new MetadataResult<Movie>() : baseline;
        }

        if (!info.IsAutomated || !string.IsNullOrWhiteSpace(existing?.PreferredMetadataLanguage))
        {
            return incomingNfo ? new MetadataResult<Movie>() : baseline;
        }

        var originalLanguage = baseline.Item.OriginalLanguage;
        var locale = GetLocale(originalLanguage, info.MetadataLanguage);
        if (locale is null)
        {
            return incomingNfo ? new MetadataResult<Movie>() : baseline;
        }

        try
        {
            var localized = string.Equals(locale, info.MetadataLanguage, StringComparison.OrdinalIgnoreCase)
                ? baseline
                : await _provider.GetMetadata(WithLanguage(info, tmdbId, locale), cancellationToken).ConfigureAwait(false);
            if (!localized.HasMetadata || localized.Item.GetProviderId(MetadataProvider.Tmdb) != tmdbId.ToString(CultureInfo.InvariantCulture))
            {
                return incomingNfo ? new MetadataResult<Movie>() : baseline;
            }

            if (!string.IsNullOrWhiteSpace(baseline.Item.OriginalTitle))
            {
                localized.Item.Name = baseline.Item.OriginalTitle;
            }

            if (!incomingNfo && string.IsNullOrWhiteSpace(localized.Item.Overview))
            {
                localized.Item.Overview = baseline.Item.Overview;
            }

            if (!incomingNfo && string.IsNullOrWhiteSpace(localized.Item.Tagline))
            {
                localized.Item.Tagline = baseline.Item.Tagline;
            }

            await ApplyOriginalCastNames(localized, tmdbId, locale, info.MetadataCountryCode, cancellationToken).ConfigureAwait(false);
            if (!incomingNfo)
            {
                var preferred = firstImport ? preferences.VerifiedLocale(info, baseline.Item, locale) : null;
                movieCredits.Track(info.Path, tmdbId, localized.People, preferred);
            }
            logger.LogInformation("Selected original locale {Locale} for TMDb movie {MovieId}", locale, tmdbId);
            return localized;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Original language lookup for TMDb movie {MovieId} failed, using the library language", tmdbId);
            return incomingNfo ? new MetadataResult<Movie>() : baseline;
        }
    }

    private static bool IsFirstImport(MovieInfo info, Movie? existing, NewMovies settings)
    {
        if (!info.IsAutomated || string.IsNullOrEmpty(info.Path) || !Path.IsPathFullyQualified(info.Path)
            || settings.LibraryRoots is not { Length: > 0 } || settings.ExistingPaths is null
            || existing is not null && (existing.DateLastRefreshed != DateTime.MinValue || existing.IsLocked
                || !string.IsNullOrWhiteSpace(existing.PreferredMetadataLanguage)))
        {
            return false;
        }

        var path = Path.GetFullPath(info.Path);
        if (!settings.LibraryRoots.Any(root => path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal))
            || settings.PilotPath is not null && !string.Equals(path, settings.PilotPath, StringComparison.Ordinal)
            || settings.ExistingPaths.Contains(path))
        {
            return false;
        }

        return true;
    }

    private sealed record NewMovies(string[] LibraryRoots, HashSet<string> ExistingPaths, string? PilotPath);

    private async Task ApplyOriginalCastNames(MetadataResult<Movie> metadata, int tmdbId, string locale, string? country, CancellationToken cancellationToken)
    {
        if (metadata.People is not { Count: > 0 } people)
        {
            return;
        }

        var details = await tmdb.GetMovieAsync(tmdbId, locale, null, country, cancellationToken).ConfigureAwait(false);
        if (details?.Credits?.Cast is not { Count: > 0 } cast)
        {
            return;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var credit in cast)
        {
            if (credit.Id > 0 && !string.IsNullOrWhiteSpace(credit.OriginalName))
            {
                names.TryAdd(credit.Id.ToString(CultureInfo.InvariantCulture), credit.OriginalName.Trim());
            }
        }

        foreach (var person in people)
        {
            var personId = person.GetProviderId(MetadataProvider.Tmdb);
            if (person.Type == Jellyfin.Data.Enums.PersonKind.Actor && personId is not null && names.TryGetValue(personId, out var name))
            {
                person.Name = name;
            }
        }
    }

    internal static string? GetLocale(string? original, string? current)
    {
        if (original is not { Length: 2 } || original == "xx")
        {
            return null;
        }

        if (original == "cn")
        {
            return "zh-HK";
        }

        if (string.Equals(original, current?.Split('-')[0], StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        try
        {
            return CultureInfo.CreateSpecificCulture(original).Name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static MovieInfo WithLanguage(MovieInfo info, int tmdbId, string locale)
    {
        var localized = new MovieInfo
        {
            Name = info.Name,
            OriginalTitle = info.OriginalTitle,
            Path = info.Path,
            Year = info.Year,
            PremiereDate = info.PremiereDate,
            MetadataLanguage = locale,
            MetadataCountryCode = info.MetadataCountryCode,
            IsAutomated = info.IsAutomated,
            ProviderIds = new Dictionary<string, string>(info.ProviderIds, StringComparer.OrdinalIgnoreCase)
        };
        localized.SetProviderId(MetadataProvider.Tmdb, tmdbId.ToString(CultureInfo.InvariantCulture));
        return localized;
    }
}
