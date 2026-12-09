using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class IncomingNfoLocalizer(
    IServerApplicationPaths paths, ILibraryMonitor monitor, FirstImportLanguage preferences, ILogger<IncomingNfoLocalizer> logger)
{
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-backfill");
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    internal static IEnumerable<string> Sidecars<T>(string path) where T : BaseItem
    {
        if (typeof(T) == typeof(Series))
        {
            yield return Path.Combine(path, "tvshow.nfo");
            yield break;
        }

        if (typeof(T) == typeof(Season))
        {
            yield return Path.Combine(path, "season.nfo");
            yield break;
        }

        yield return Path.ChangeExtension(path, ".nfo");
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (directory is not null && (typeof(T) == typeof(Movie) || typeof(T) == typeof(MusicVideo)))
        {
            yield return Path.Combine(directory, "movie.nfo");
            if (typeof(T) == typeof(Movie))
            {
                yield return Path.Combine(directory, "VIDEO_TS", "VIDEO_TS.nfo");
                yield return Path.Combine(directory, Path.GetFileName(directory) + ".nfo");
            }
        }
    }

    internal async Task<ItemUpdateType> LocalizeAsync<T, TInfo>(
        T item, MetadataRefreshOptions options, Func<TInfo, CancellationToken, Task<MetadataResult<T>>> fetch,
        CancellationToken cancellationToken)
        where T : BaseItem, IHasLookupInfo<TInfo> where TInfo : ItemLookupInfo, new()
    {
        if (!options.IsAutomated || options.ReplaceAllMetadata || options.ForceSave
            || item.DateLastRefreshed != DateTime.MinValue || item.IsLocked || item.LockedFields.Length != 0
            || item.IsVirtualItem || item is Video video && (video.PrimaryVersionId.HasValue || video.LocalAlternateVersions.Length > 0)
            || string.IsNullOrEmpty(item.Path) || !File.Exists(Path.Combine(_directory, "rewrite-incoming-nfo")))
        {
            return ItemUpdateType.None;
        }

        var candidates = Sidecars<T>(item.Path).Distinct().Where(File.Exists).ToArray();
        if (candidates is not [var path] || new FileInfo(path) is not { LinkTarget: null, Length: <= 4 * 1024 * 1024 }
            || item.IsInMixedFolder && IgnoreCase.Equals(Path.GetFileName(path), "movie.nfo"))
        {
            return ItemUpdateType.None;
        }

        var original = File.ReadAllBytes(path);
        using var stream = new MemoryStream(original);
        XDocument nfo;
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { MaxCharactersInDocument = 4 * 1024 * 1024 });
            nfo = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return ItemUpdateType.None;
        }

        var root = nfo.Root;
        if (root is null || !MatchesType<T>(root.Name.LocalName)
            || Elements(root, "lockdata").Any(e => e.Value.Trim() == "1" || IgnoreCase.Equals(e.Value.Trim(), "true"))
            || Elements(root, "lockedfields").Any(e => !string.IsNullOrWhiteSpace(e.Value)))
        {
            return ItemUpdateType.None;
        }

        var info = item.GetLookupInfo();
        info.IsAutomated = true;
        info.Path = item.Path;

        if (info is SeasonInfo seasonInfo && !MatchesNumber(root, "seasonnumber", seasonInfo.IndexNumber)
            || info is EpisodeInfo episodeInfo && (!MatchesNumber(root, "season", episodeInfo.ParentIndexNumber)
                || !MatchesNumber(root, "episode", episodeInfo.IndexNumber)))
        {
            return ItemUpdateType.None;
        }

        var sidecarIds = ReadIds(root);
        foreach (var (key, value) in sidecarIds)
        {
            if (string.IsNullOrWhiteSpace(value)
                || info.ProviderIds.TryGetValue(key, out var current) && !IgnoreCase.Equals(current, value))
            {
                return ItemUpdateType.None;
            }

            info.ProviderIds[key] = value;
        }

        var hasSeriesId = info switch
        {
            SeasonInfo season => season.SeriesProviderIds.ContainsKey("Tmdb"),
            EpisodeInfo episode => episode.SeriesProviderIds.ContainsKey("Tmdb") && episode.IndexNumberEnd is null,
            _ => false
        };
        if (!hasSeriesId && !info.ProviderIds.ContainsKey("Tmdb") && !info.ProviderIds.ContainsKey("Imdb")
            && (item is not Series || !info.ProviderIds.ContainsKey("Tvdb")))
        {
            return ItemUpdateType.None;
        }

        var result = await fetch(info, cancellationToken).ConfigureAwait(false);
        if (!result.HasMetadata || string.IsNullOrWhiteSpace(result.Item.OriginalLanguage)
            || !result.Item.TryGetProviderId(MetadataProvider.Tmdb, out var tmdb)
            || info.ProviderIds.Any(x => x.Key is "Tmdb" or "Tvdb" or "Imdb"
                && !IgnoreCase.Equals(x.Value, result.Item.ProviderIds.GetValueOrDefault(x.Key))))
        {
            return ItemUpdateType.None;
        }

        var data = result.Item;
        var originalXml = new XDocument(nfo);
        SetText(root, data.Name, "title", "name", "localtitle");
        SetText(root, data.OriginalTitle, "originaltitle");
        SetText(root, data.OriginalLanguage, "originallanguage");
        SetText(root, data.Overview, "plot", "outline", "review");
        SetText(root, data.Tagline, "tagline");

        if (!info.ProviderIds.ContainsKey("Tmdb"))
        {
            SetText(root, tmdb, "tmdbid");
        }

        UpdateCast(root, result.People ?? []);
        var locale = item is Movie or Series && string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage)
            && Elements(root, "language").All(e => string.IsNullOrWhiteSpace(e.Value))
            ? OriginalLanguageMovieProvider.GetLocale(data.OriginalLanguage, info.MetadataLanguage)
            : null;
        if (locale is null && XNode.DeepEquals(nfo, originalXml))
        {
            item.OriginalLanguage = data.OriginalLanguage;
            return ItemUpdateType.None;
        }

        cancellationToken.ThrowIfCancellationRequested();
        monitor.ReportFileSystemChangeBeginning(path);
        try
        {
            if (File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            {
                if (locale is not null && preferences.TryRecord(item, tmdb, locale))
                {
                    SetText(root, locale, "language");
                }

                if (!XNode.DeepEquals(nfo, originalXml))
                {
                    MovieBackfill.WriteAtomic(path, MovieBackfill.SerializeNfo(nfo), File.GetLastWriteTimeUtc(path));
                    logger.LogInformation("Localized an incoming {Type} NFO for TMDb {Id} before its first import", typeof(T).Name, tmdb);
                }

                item.OriginalLanguage = data.OriginalLanguage;
            }
        }
        finally
        {
            monitor.ReportFileSystemChangeComplete(path, false);
        }

        // The local NFO reader still runs after this pre-refresh step and imports the revised file.
        return ItemUpdateType.None;
    }

    private static bool MatchesType<T>(string root) where T : BaseItem => typeof(T).Name switch
    {
        nameof(Series) => root == "tvshow",
        nameof(Season) => root == "season",
        nameof(Episode) => root == "episodedetails",
        nameof(MusicVideo) => root is "musicvideo" or "movie",
        _ => root == "movie"
    };

    private static IEnumerable<(string Key, string Value)> ReadIds(XElement root)
    {
        foreach (var (key, tag) in new[] { ("Tmdb", "tmdbid"), ("Imdb", "imdbid"), ("Tvdb", "tvdbid") })
        {
            foreach (var entry in Elements(root, tag)
                .Concat(Elements(root, "uniqueid").Where(x => IgnoreCase.Equals((string?)x.Attribute("type"), key))))
            {
                yield return (key, entry.Value.Trim());
            }
        }

        if (Elements(root, "id").FirstOrDefault()?.Value.Trim() is { } legacy && legacy.StartsWith("tt", StringComparison.Ordinal))
        {
            yield return ("Imdb", legacy);
        }
    }

    internal static IEnumerable<XElement> Elements(XElement root, string name)
        => root.Elements().Where(el => IgnoreCase.Equals(el.Name.LocalName, name));

    private static bool MatchesNumber(XElement root, string name, int? expected)
        => Elements(root, name).All(x => int.TryParse(x.Value, CultureInfo.InvariantCulture, out var number) && number == expected);

    internal static void SetText(XElement root, string? value, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var fields = names.SelectMany(name => Elements(root, name)).ToArray();
        foreach (var field in fields)
        {
            if (field.Value != value)
            {
                field.Value = value;
            }
        }

        if (!fields.Any(field => IgnoreCase.Equals(field.Name.LocalName, names[0])))
        {
            root.Add(new XElement(names[0], value));
        }
    }

    private static void UpdateCast(XElement root, IReadOnlyList<PersonInfo> people)
    {
        var cast = people.Where(p => p.Type == PersonKind.Actor).ToArray();
        var local = root.Elements("actor").Where(el => el.Element("type") is null
            || IgnoreCase.Equals(el.Element("type")?.Value, nameof(PersonKind.Actor))).ToArray();
        if (local.Length == 0)
        {
            foreach (var credit in cast)
            {
                root.Add(new XElement("actor", new XElement("name", credit.Name),
                    new XElement("role", credit.Role ?? string.Empty), new XElement("type", "Actor")));
            }

            return;
        }

        foreach (var entry in local)
        {
            var id = ReadIds(entry).FirstOrDefault(x => x.Key == "Tmdb").Value;
            var name = entry.Element("name")?.Value;
            var role = entry.Element("role")?.Value;
            var candidates = id is not null
                ? cast.Where(p => p.GetProviderId(MetadataProvider.Tmdb) == id)
                : cast.Where(p => IgnoreCase.Equals(p.Name, name));
            var matches = candidates.Select(p => p.Name).Distinct().ToArray();
            if (matches.Length == 0 && id is null && !string.IsNullOrWhiteSpace(role)
                && !IgnoreCase.Equals(role, "self") && !IgnoreCase.Equals(role, "(voice)")
                && local.Count(el => IgnoreCase.Equals(el.Element("role")?.Value, role)) == 1)
            {
                matches = cast.Where(p => IgnoreCase.Equals(p.Role, role)).Select(p => p.Name).Distinct().ToArray();
            }

            if (matches is [var originalName])
            {
                SetText(entry, originalName, "name");
            }
        }
    }
}

public abstract class IncomingNfoProvider<T, TInfo>(
    IncomingNfoLocalizer localizer, Func<TInfo, CancellationToken, Task<MetadataResult<T>>> fetch)
    : ICustomMetadataProvider<T>, IPreRefreshProvider
    where T : BaseItem, IHasLookupInfo<TInfo> where TInfo : ItemLookupInfo, new()
{
    public string Name => "Original Language Incoming NFO";
    public Task<ItemUpdateType> FetchAsync(T item, MetadataRefreshOptions options, CancellationToken ct)
        => localizer.LocalizeAsync(item, options, fetch, ct);
}

public sealed class IncomingMovieNfo(IncomingNfoLocalizer nfo, IServerApplicationPaths paths, ILibraryManager library,
    TmdbClientManager tmdb, IHttpClientFactory http, MovieCreditsBeforeNfo credits, FirstImportLanguage preferences,
    ILogger<OriginalLanguageMovieProvider> logger)
    : IncomingNfoProvider<Movie, MovieInfo>(nfo, new OriginalLanguageMovieProvider(paths, library, tmdb, http, credits, preferences, logger).GetIncomingNfoMetadata);

public sealed class IncomingSeriesNfo(IncomingNfoLocalizer nfo, ILibraryManager library, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : IncomingNfoProvider<Series, SeriesInfo>(nfo, new OriginalLanguageSeriesProvider(library, http, tmdb, imports).GetIncomingNfoMetadata);

public sealed class IncomingSeasonNfo(IncomingNfoLocalizer nfo, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : IncomingNfoProvider<Season, SeasonInfo>(nfo, new OriginalLanguageSeasonProvider(http, tmdb, imports).GetIncomingNfoMetadata);

public sealed class IncomingEpisodeNfo(IncomingNfoLocalizer nfo, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : IncomingNfoProvider<Episode, EpisodeInfo>(nfo, new OriginalLanguageEpisodeProvider(http, tmdb, imports).GetIncomingNfoMetadata);

public sealed class IncomingConcertNfo(IncomingNfoLocalizer nfo, ILibraryManager library, IHttpClientFactory http, TmdbClientManager tmdb, FirstVideoImport imports)
    : IncomingNfoProvider<MusicVideo, MusicVideoInfo>(nfo, new OriginalLanguageConcertProvider(library, http, tmdb, imports).GetIncomingNfoMetadata);
