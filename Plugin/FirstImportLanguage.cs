using System.IO;
using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class FirstImportLanguage(IServerApplicationPaths paths, ILibraryManager library, ILogger<FirstImportLanguage> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-backfill", "preferred-languages");

    internal string? VerifiedLocale(ItemLookupInfo lookup, BaseItem matched, string locale)
    {
        var verified = false;
        foreach (var provider in new[] { MetadataProvider.Tmdb, MetadataProvider.Imdb, MetadataProvider.Tvdb })
        {
            if (!lookup.TryGetProviderId(provider, out var expected))
            {
                continue;
            }

            if (!string.Equals(expected, matched.GetProviderId(provider), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            verified = true;
        }

        if (verified)
        {
            return locale;
        }

        if (string.IsNullOrWhiteSpace(lookup.Name))
        {
            return null;
        }

        var parsed = library.ParseName(lookup.Name);
        var title = NormalizeTitle(parsed.Name);
        return title.Length > 0
            && (lookup.Year ?? parsed.Year) is int year && year == matched.ProductionYear
            && (title == NormalizeTitle(matched.Name) || title == NormalizeTitle(matched.OriginalTitle))
            ? locale
            : null;
    }

    internal bool TryRecord(BaseItem item, string tmdbId, string? locale)
    {
        if (item is not (Movie or Series) || item.Id == Guid.Empty || item.IsLocked || item.LockedFields.Length != 0
            || item.IsVirtualItem || item.DateLastRefreshed != DateTime.MinValue
            || !string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage) || string.IsNullOrWhiteSpace(locale))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(_directory);
            MovieBackfill.WriteAtomic(RecordPath(item), JsonSerializer.SerializeToUtf8Bytes(new Assignment(tmdbId, locale), Json));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Could not record the original language preference for {ItemId}", item.Id);
            return false;
        }
    }

    internal bool TryApply(BaseItem item, string tmdbId, string? locale)
    {
        if (!TryRecord(item, tmdbId, locale))
        {
            return false;
        }

        item.PreferredMetadataLanguage = locale!;
        return true;
    }

    internal bool HasExplicitPreference(BaseItem item)
    {
        if (string.IsNullOrWhiteSpace(item.PreferredMetadataLanguage))
        {
            return false;
        }

        try
        {
            var path = RecordPath(item);
            return !File.Exists(path)
                || !string.Equals(JsonSerializer.Deserialize<Assignment>(File.ReadAllBytes(path), Json)?.Language,
                    item.PreferredMetadataLanguage, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(error, "Could not read the language preference record for {ItemId}", item.Id);
            return true;
        }
    }

    private string RecordPath(BaseItem item) => Path.Combine(_directory, item.Id.ToString("N") + ".json");

    private static string NormalizeTitle(string? title) =>
        string.Concat((title ?? string.Empty).Normalize().Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private sealed record Assignment(string TmdbId, string Language);
}
