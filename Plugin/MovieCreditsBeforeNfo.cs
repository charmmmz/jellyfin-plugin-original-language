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
        services.AddSingleton<FirstImportLanguage>();
        services.AddSingleton<FirstVideoImport>();
        services.AddSingleton<IncomingNfoLocalizer>();
        services.AddSingleton<MovieBackfill>();
    }
}

public sealed class MovieCreditsBeforeNfo
{
    private readonly ConcurrentDictionary<string, PendingImport> _pending = new(StringComparer.Ordinal);

    public void Track(string? path, int tmdbId, IReadOnlyList<PersonInfo>? people, string? preferredLanguage)
    {
        if (!string.IsNullOrEmpty(path) && (people is { Count: > 0 } || preferredLanguage is not null))
        {
            _pending[path] = new PendingImport(tmdbId.ToString(CultureInfo.InvariantCulture), people ?? [], preferredLanguage);
        }
    }

    internal PendingImport? Take(Movie movie)
    {
        if (string.IsNullOrEmpty(movie.Path) || !_pending.TryRemove(movie.Path, out var refresh))
        {
            return null;
        }

        return movie.GetProviderId(MetadataProvider.Tmdb) == refresh.TmdbId
            ? refresh
            : null;
    }

    internal sealed record PendingImport(string TmdbId, IReadOnlyList<PersonInfo> People, string? PreferredLanguage);
}

public sealed class StoreMovieCreditsProvider(
    MovieCreditsBeforeNfo movieCredits,
    FirstImportLanguage preferences,
    ILibraryManager libraryManager,
    IProviderManager providerManager) : ICustomMetadataProvider<Movie>
{
    public string Name => "Original Language Credits";

    public async Task<ItemUpdateType> FetchAsync(Movie movie, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        var pending = movieCredits.Take(movie);
        if (pending is null)
        {
            return ItemUpdateType.None;
        }

        // Jellyfin 12.4 saves the file before persisting credits in SaveItemAsync.
        // Persist these scoped credits early so the first native NFO includes them.
        if (pending.People.Count > 0
            && providerManager.GetMetadataSavers(movie, libraryManager.GetLibraryOptions(movie))
                .Any(saver => string.Equals(saver.Name, "Nfo", StringComparison.OrdinalIgnoreCase)))
        {
            await libraryManager.UpdatePeopleAsync(movie, pending.People, cancellationToken).ConfigureAwait(false);
        }

        return options.IsAutomated && preferences.TryApply(movie, pending.TmdbId, pending.PreferredLanguage)
            ? ItemUpdateType.MetadataImport
            : ItemUpdateType.None;
    }
}
