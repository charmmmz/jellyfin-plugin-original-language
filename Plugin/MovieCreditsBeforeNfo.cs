using System.Collections.Concurrent;
using System.Globalization;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class PluginServices : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<MovieCreditsBeforeNfo>();
        services.AddSingleton<FirstVideoImport>();
        services.AddSingleton<IncomingNfoLocalizer>();
        services.AddSingleton<MovieBackfill>();
    }
}

public sealed class MovieCreditsBeforeNfo
{
    private readonly ConcurrentDictionary<string, (int Id, IReadOnlyList<PersonInfo> People)> _pending = new(StringComparer.Ordinal);

    public void Track(string? path, int tmdbId, IReadOnlyList<PersonInfo>? people)
    {
        if (!string.IsNullOrEmpty(path) && people is { Count: > 0 })
        {
            _pending[path] = (tmdbId, people);
        }
    }

    internal IReadOnlyList<PersonInfo>? Take(Movie movie)
    {
        if (string.IsNullOrEmpty(movie.Path) || !_pending.TryRemove(movie.Path, out var refresh))
        {
            return null;
        }

        return movie.GetProviderId(MetadataProvider.Tmdb) == refresh.Id.ToString(CultureInfo.InvariantCulture)
            ? refresh.People
            : null;
    }
}

public sealed class StoreMovieCreditsProvider(
    MovieCreditsBeforeNfo movieCredits,
    ILibraryManager libraryManager,
    IProviderManager providerManager) : ICustomMetadataProvider<Movie>
{
    public string Name => "Original Language Credits";

    public async Task<ItemUpdateType> FetchAsync(Movie movie, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        var people = movieCredits.Take(movie);
        if (people is null || !providerManager.GetMetadataSavers(movie, libraryManager.GetLibraryOptions(movie))
                .Any(saver => string.Equals(saver.Name, "Nfo", StringComparison.OrdinalIgnoreCase)))
        {
            return ItemUpdateType.None;
        }

        // Jellyfin 12.4 saves the file before persisting credits in SaveItemAsync.
        // Persist these scoped credits early so the first native NFO includes them.
        await libraryManager.UpdatePeopleAsync(movie, people, cancellationToken).ConfigureAwait(false);
        return ItemUpdateType.None;
    }
}
