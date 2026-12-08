using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class FirstVideoImport(IServerApplicationPaths paths, ILibraryManager library)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.Combine(paths.DataPath, "original-language-backfill", "new-library-video.json");
    private readonly ConcurrentDictionary<(Type Type, string Path), PendingNfo> _pending = new();

    public bool Allows<T>(ItemLookupInfo info, bool incomingNfo = false) where T : BaseItem
    {
        if (!info.IsAutomated || string.IsNullOrEmpty(info.Path) || !Path.IsPathFullyQualified(info.Path) || !File.Exists(_path))
        {
            return false;
        }

        var path = Path.GetFullPath(info.Path);
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(_path), Json);
        var media = typeof(T) == typeof(MusicVideo) ? "concerts" : "television";
        if (settings?.Libraries is null || settings.ExistingPaths is null
            || !settings.Libraries.TryGetValue(media, out var roots)
            || !roots.Any(root => path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            || settings.ExistingPaths.TryGetValue(typeof(T).Name, out var existingPaths) && existingPaths.Contains(path))
        {
            return false;
        }

        var existing = library.FindByPath(path, Directory.Exists(path)) as T;
        return (existing is null || existing.DateLastRefreshed == DateTime.MinValue && !existing.IsLocked
                && string.IsNullOrWhiteSpace(existing.PreferredMetadataLanguage))
            && (incomingNfo || !IncomingNfoLocalizer.Sidecars<T>(path).Any(File.Exists));
    }

    public void Track<T>(string path, MetadataResult<T> result) where T : BaseItem
    {
        if (result.Item.TryGetProviderId(MetadataProvider.Tmdb, out var providerId))
        {
            _pending[(typeof(T), path)] = new PendingNfo(providerId, result.People ?? []);
        }
    }

    public async Task SaveAsync<T>(T item, IProviderManager providers, CancellationToken cancellationToken) where T : BaseItem
    {
        if (string.IsNullOrEmpty(item.Path) || !_pending.TryRemove((typeof(T), item.Path), out var result)
            || item.GetProviderId(MetadataProvider.Tmdb) != result.TmdbId || item.IsLocked || item.IsVirtualItem
            || IncomingNfoLocalizer.Sidecars<T>(item.Path).Any(File.Exists))
        {
            return;
        }

        if (result.People.Count > 0)
        {
            await library.UpdatePeopleAsync(item, result.People, cancellationToken).ConfigureAwait(false);
        }

        // TV libraries can keep their global NFO saver disabled. Only this confirmed first import needs a sidecar.
        var saver = providers.GetMetadataSavers(item, new LibraryOptions { MetadataSavers = ["Nfo"] })
            .OfType<IMetadataFileSaver>().FirstOrDefault(s => s.Name == "Nfo");
        if (saver is not null && !File.Exists(saver.GetSavePath(item)))
        {
            await saver.SaveAsync(item, cancellationToken).ConfigureAwait(false);
        }
    }

    public static void UseOriginalNames<T>(MetadataResult<T> result, IEnumerable<(int Id, string? Name)> choices) where T : BaseItem
    {
        if (result.People is not { Count: > 0 } people)
        {
            return;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, name) in choices)
        {
            if (id > 0 && !string.IsNullOrWhiteSpace(name))
            {
                names.TryAdd(id.ToString(CultureInfo.InvariantCulture), name.Trim());
            }
        }

        foreach (var person in people)
        {
            if (person.Type == PersonKind.Actor && person.TryGetProviderId(MetadataProvider.Tmdb, out var id)
                && names.TryGetValue(id, out var name))
            {
                person.Name = name;
            }
        }
    }

    private sealed record Settings(Dictionary<string, string[]> Libraries, Dictionary<string, HashSet<string>> ExistingPaths);
    private sealed record PendingNfo(string TmdbId, IReadOnlyList<PersonInfo> People);
}

public abstract class FirstImportNfoProvider<T>(FirstVideoImport imports, IProviderManager providers) : ICustomMetadataProvider<T>
    where T : BaseItem
{
    public string Name => "Original Language First Import NFO";
    public async Task<ItemUpdateType> FetchAsync(T item, MetadataRefreshOptions options, CancellationToken ct)
    {
        await imports.SaveAsync(item, providers, ct).ConfigureAwait(false);
        return ItemUpdateType.None;
    }
}

public sealed class FirstSeriesNfo(FirstVideoImport imports, IProviderManager providers) : FirstImportNfoProvider<Series>(imports, providers);
public sealed class FirstSeasonNfo(FirstVideoImport imports, IProviderManager providers) : FirstImportNfoProvider<Season>(imports, providers);
public sealed class FirstEpisodeNfo(FirstVideoImport imports, IProviderManager providers) : FirstImportNfoProvider<Episode>(imports, providers);
public sealed class FirstConcertNfo(FirstVideoImport imports, IProviderManager providers) : FirstImportNfoProvider<MusicVideo>(imports, providers);
