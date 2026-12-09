using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using MediaBrowser.Providers.Plugins.Tmdb;
using MediaBrowser.Providers.Plugins.Tmdb.TV;

namespace Jellyfin.Plugin.OriginalLanguage;

public abstract class OriginalLanguageTvProvider<T, TInfo>(
    IRemoteMetadataProvider<T, TInfo> native,
    TmdbClientManager tmdb,
    FirstVideoImport imports) : IRemoteMetadataProvider<T, TInfo>, IHasOrder
    where T : BaseItem, IHasLookupInfo<TInfo> where TInfo : ItemLookupInfo, new()
{
    public string Name => "TMDb (Original Language)";
    public int Order => 1;

    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct) => native.GetImageResponse(url, ct);
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(TInfo info, CancellationToken ct) => native.GetSearchResults(info, ct);

    public Task<MetadataResult<T>> GetMetadata(TInfo info, CancellationToken ct)
        => FetchAsync(info, false, ct);

    internal Task<MetadataResult<T>> GetIncomingNfoMetadata(TInfo info, CancellationToken ct)
        => FetchAsync(info, true, ct);

    private async Task<MetadataResult<T>> FetchAsync(TInfo info, bool incomingNfo, CancellationToken ct)
    {
        if (!info.IsAutomated)
        {
            return await native.GetMetadata(info, ct).ConfigureAwait(false);
        }

        if (!imports.Allows<T>(info, incomingNfo) || info is EpisodeInfo { IsMissingEpisode: true })
        {
            return new MetadataResult<T>();
        }

        var baseline = await native.GetMetadata(info, ct).ConfigureAwait(false);
        var id = info switch
        {
            EpisodeInfo episode => episode.SeriesProviderIds.GetValueOrDefault("Tmdb"),
            SeasonInfo season => season.SeriesProviderIds.GetValueOrDefault("Tmdb"),
            _ => baseline.HasMetadata ? baseline.Item.GetProviderId(MetadataProvider.Tmdb) : null
        };
        if (!baseline.HasMetadata || !int.TryParse(id, CultureInfo.InvariantCulture, out var seriesId))
        {
            return incomingNfo ? new MetadataResult<T>() : baseline;
        }

        var prior = info.MetadataLanguage;
        var series = await tmdb.GetSeriesAsync(seriesId, prior, null, info.MetadataCountryCode, ct).ConfigureAwait(false);
        var locale = OriginalLanguageMovieProvider.GetLocale(series?.OriginalLanguage, prior);
        if (series is null || locale is null)
        {
            return incomingNfo ? new MetadataResult<T>() : baseline;
        }

        MetadataResult<T> localized;
        try
        {
            info.MetadataLanguage = locale;
            localized = string.Equals(locale, prior, StringComparison.OrdinalIgnoreCase)
                ? baseline
                : await native.GetMetadata(info, ct).ConfigureAwait(false);
            if (!localized.HasMetadata || localized.Item.GetProviderId(MetadataProvider.Tmdb) != baseline.Item.GetProviderId(MetadataProvider.Tmdb))
            {
                return incomingNfo ? new MetadataResult<T>() : baseline;
            }

            var cast = (series.Credits?.Cast ?? []).Select(p => (p.Id, (string?)p.OriginalName));
            if (info is SeasonInfo { IndexNumber: int seasonNumber })
            {
                var season = await tmdb.GetSeasonAsync(seriesId, seasonNumber, locale, null, info.MetadataCountryCode, ct).ConfigureAwait(false);
                if (season is not null)
                {
                    if (!string.IsNullOrWhiteSpace(season.Name))
                    {
                        localized.Item.Name = season.Name;
                    }

                    cast = (season.Credits?.Cast ?? []).Select(p => (p.Id, (string?)p.OriginalName)).Concat(cast);
                }
            }
            else if (info is EpisodeInfo { IndexNumber: int number } episode)
            {
                var group = episode.SeriesProviderIds.GetValueOrDefault("TmdbEpisodeGroup") ?? string.Empty;
                var episodeData = await tmdb.GetEpisodeAsync(seriesId, episode.ParentIndexNumber ?? 1, number, group,
                    locale, null, info.MetadataCountryCode, ct).ConfigureAwait(false);
                cast = (episodeData?.Credits?.Cast ?? []).Select(p => (p.Id, (string?)p.OriginalName))
                    .Concat((episodeData?.Credits?.GuestStars ?? []).Select(p => (p.Id, (string?)p.OriginalName))).Concat(cast);
            }

            if (localized.Item is Series && !string.IsNullOrWhiteSpace(series.OriginalName))
            {
                localized.Item.Name = series.OriginalName;
            }

            localized.Item.OriginalLanguage = series.OriginalLanguage;
            if (!incomingNfo && string.IsNullOrWhiteSpace(localized.Item.Overview))
            {
                localized.Item.Overview = baseline.Item.Overview;
            }

            FirstVideoImport.UseOriginalNames(localized, cast);
            if (!incomingNfo)
            {
                imports.Track(info.Path, localized, localized.Item is Series ? (info, baseline.Item, locale) : null);
            }
            return localized;
        }
        finally
        {
            info.MetadataLanguage = prior;
        }
    }
}

public sealed class OriginalLanguageSeriesProvider(ILibraryManager library, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : OriginalLanguageTvProvider<Series, SeriesInfo>(new TmdbSeriesProvider(library, http, tmdb), tmdb, imports);

public sealed class OriginalLanguageSeasonProvider(IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : OriginalLanguageTvProvider<Season, SeasonInfo>(new TmdbSeasonProvider(http, tmdb), tmdb, imports);

public sealed class OriginalLanguageEpisodeProvider(IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : OriginalLanguageTvProvider<Episode, EpisodeInfo>(new TmdbEpisodeProvider(http, tmdb), tmdb, imports);
