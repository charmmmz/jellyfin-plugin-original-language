using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using MediaBrowser.Providers.Plugins.Tmdb;
using MediaBrowser.Providers.Plugins.Tmdb.Movies;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class OriginalLanguageConcertProvider(ILibraryManager library, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : IRemoteMetadataProvider<MusicVideo, MusicVideoInfo>
{
    private readonly TmdbMovieProvider _movie = new(library, tmdb, http);

    public string Name => "TMDb (Original Language)";
    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct) => _movie.GetImageResponse(url, ct);
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MusicVideoInfo info, CancellationToken ct) =>
        info.IsAutomated ? Task.FromResult(Enumerable.Empty<RemoteSearchResult>()) : _movie.GetSearchResults(MovieLookup(info), ct);

    public Task<MetadataResult<MusicVideo>> GetMetadata(MusicVideoInfo info, CancellationToken ct)
        => FetchAsync(info, false, ct);

    internal Task<MetadataResult<MusicVideo>> GetIncomingNfoMetadata(MusicVideoInfo info, CancellationToken ct)
        => FetchAsync(info, true, ct);

    private async Task<MetadataResult<MusicVideo>> FetchAsync(MusicVideoInfo info, bool incomingNfo, CancellationToken ct)
    {
        var empty = new MetadataResult<MusicVideo>();
        if (!imports.Allows<MusicVideo>(info, incomingNfo))
        {
            return empty;
        }

        var lookup = MovieLookup(info);
        if (!lookup.TryGetProviderId(MetadataProvider.Tmdb, out var id))
        {
            var hint = ConcertId.Match(Path.GetFileName(info.Path));
            if (!hint.Success && Path.GetDirectoryName(info.Path) is { } directory)
            {
                hint = ConcertId.Match(Path.GetFileName(directory));
            }

            if (hint.Success)
            {
                id = hint.Groups["id"].Value;
                lookup.SetProviderId(MetadataProvider.Tmdb, id);
            }
        }

        var initial = await _movie.GetMetadata(lookup, ct).ConfigureAwait(false);
        var matchedId = initial.HasMetadata ? initial.Item.GetProviderId(MetadataProvider.Tmdb) : null;
        if (!int.TryParse(matchedId, CultureInfo.InvariantCulture, out var movieId))
        {
            return empty;
        }

        if (!string.IsNullOrEmpty(id) && id != matchedId)
        {
            return empty;
        }

        if (string.IsNullOrEmpty(id) && !lookup.TryGetProviderId(MetadataProvider.Imdb, out _))
        {
            var parsed = library.ParseName(info.Name);
            var year = lookup.Year ?? parsed.Year;
            var requested = Normalize(parsed.Name);
            if (year is null || initial.Item.ProductionYear != year || requested.Length == 0
                || (requested != Normalize(initial.Item.Name) && requested != Normalize(initial.Item.OriginalTitle)))
            {
                return empty;
            }

            var match = await tmdb.GetMovieAsync(movieId, lookup.MetadataLanguage, null, info.MetadataCountryCode, ct).ConfigureAwait(false);
            if (match?.Genres?.Any(genre => genre.Id == 10402) != true)
            {
                return empty;
            }
        }

        id = matchedId!;
        lookup.SetProviderId(MetadataProvider.Tmdb, id);
        var language = OriginalLanguageMovieProvider.GetLocale(initial.Item.OriginalLanguage, info.MetadataLanguage);
        if (incomingNfo && language is null)
        {
            return empty;
        }

        lookup.MetadataLanguage = language ?? info.MetadataLanguage;
        var localized = language is not null && !string.Equals(language, info.MetadataLanguage, StringComparison.OrdinalIgnoreCase)
            ? await _movie.GetMetadata(lookup, ct).ConfigureAwait(false)
            : initial;
        if (!localized.HasMetadata || localized.Item.GetProviderId(MetadataProvider.Tmdb) != id)
        {
            if (incomingNfo)
            {
                return empty;
            }

            localized = initial;
        }

        var source = localized.Item;
        var result = new MetadataResult<MusicVideo>
        {
            HasMetadata = true,
            ResultLanguage = localized.ResultLanguage,
            Item = new MusicVideo
            {
                Name = string.IsNullOrWhiteSpace(source.OriginalTitle) ? source.Name : source.OriginalTitle,
                OriginalTitle = source.OriginalTitle,
                OriginalLanguage = source.OriginalLanguage,
                Overview = !incomingNfo && string.IsNullOrWhiteSpace(source.Overview) ? initial.Item.Overview : source.Overview,
                Tagline = source.Tagline,
                ProviderIds = new Dictionary<string, string>(source.ProviderIds, StringComparer.OrdinalIgnoreCase),
                PremiereDate = source.PremiereDate,
                ProductionYear = source.ProductionYear,
                CommunityRating = source.CommunityRating,
                Genres = source.Genres
            },
            People = localized.People
        };
        var details = await tmdb.GetMovieAsync(movieId, lookup.MetadataLanguage, null, info.MetadataCountryCode, ct).ConfigureAwait(false);
        FirstVideoImport.UseOriginalNames(result, (details?.Credits?.Cast ?? []).Select(p => (p.Id, (string?)p.OriginalName)));
        if (!incomingNfo)
        {
            imports.Track(info.Path, result);
        }
        return result;
    }

    private static MovieInfo MovieLookup(MusicVideoInfo info) => new()
    {
        Name = info.Name,
        Path = info.Path,
        Year = info.Year,
        MetadataLanguage = info.MetadataLanguage,
        MetadataCountryCode = info.MetadataCountryCode,
        IsAutomated = info.IsAutomated,
        ProviderIds = new Dictionary<string, string>(info.ProviderIds, StringComparer.OrdinalIgnoreCase)
    };

    private static string Normalize(string? title) =>
        string.Concat((title ?? string.Empty).Normalize().Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static readonly Regex ConcertId = new(@"\[(?:tmdbid-|tmdb-)(?<id>[0-9]+)\]|\{(?:tmdbid-|tmdb-)(?<id>[0-9]+)\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
