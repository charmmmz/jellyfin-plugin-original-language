using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using MediaBrowser.Providers.Plugins.Tmdb;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class ActorBackfill(
    IServerApplicationPaths paths,
    ILibraryManager library,
    IPeopleRepository credits,
    IProviderManager providers,
    ILibraryMonitor monitor,
    TmdbClientManager tmdb,
    ILogger<ActorBackfill> logger) : IScheduledTask
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _directory = Path.Combine(paths.DataPath, "original-language-actors");

    public string Name => "Apply Selected Original Language Actors";
    public string Key => "OriginalLanguageActorsApply";
    public string Description => "Update confirmed performers and their existing movie and television credits.";
    public string Category => "Original Language Metadata";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var selectionPath = Path.Combine(_directory, "selection.json");
        var recoveryPath = Path.Combine(_directory, "restore-credits.json");
        if (File.Exists(recoveryPath))
        {
            if (File.Exists(selectionPath))
            {
                throw new InvalidDataException("Submit either an actor selection or a credits recovery, one at a time.");
            }

            RestoreCredits(recoveryPath, progress, cancellationToken);
            return;
        }

        var selection = JsonSerializer.Deserialize<Selection[]>(File.ReadAllBytes(selectionPath), Json);
        if (selection is not { Length: > 0 and <= 25 }
            || selection.Select(actor => actor.TmdbPersonId).Distinct().Count() != selection.Length)
        {
            throw new InvalidDataException("Select one to twenty-five actors with distinct TMDb person IDs.");
        }

        var run = Path.Combine(_directory, "runs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        File.Move(selectionPath, Path.Combine(run, "selection.json"));
        var results = new List<Result>();
        foreach (var row in selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var plan = await PrepareAsync(row, cancellationToken).ConfigureAwait(false);
                if (plan.Error is not null)
                {
                    results.Add(new Result(row.PersonId, null, [], plan.Error));
                    logger.LogWarning("Skipped original-language actor {ActorId}: {Reason}", row.PersonId, plan.Error);
                }
                else
                {
                    var result = await ApplyAsync(row, plan.Actor!, plan.Edits, run).ConfigureAwait(false);
                    results.Add(result);
                    logger.LogInformation("Applied original-language actor {ActorId} ({Name}) to {WorkCount} works",
                        result.PersonId, row.DisplayName, result.WorkIds.Length);
                }
            }
            catch (Exception error) when (error is not (OperationCanceledException or AggregateException))
            {
                results.Add(new Result(row.PersonId, null, [], error.Message));
                logger.LogWarning(error, "Could not backfill performer {ActorId}", row.PersonId);
            }

            MovieBackfill.WriteAtomic(Path.Combine(run, "results.json"), JsonSerializer.SerializeToUtf8Bytes(results, Json));
            progress.Report(results.Count * 100d / selection.Length);
        }
    }

    private async Task<Plan> PrepareAsync(Selection row, CancellationToken cancellationToken)
    {
        var actor = library.GetItemById<Person>(row.PersonId);
        var source = row.SourceWorkId.HasValue
            ? library.GetItemById<BaseItem>(row.SourceWorkId.Value)
            : library.GetItemById<Movie>(row.SourceMovieId);
        var providerId = row.TmdbPersonId.ToString(CultureInfo.InvariantCulture);
        var previousId = row.PreviousTmdbPersonId?.ToString(CultureInfo.InvariantCulture) ?? providerId;
        var correctingIdentity = previousId != providerId;
        var creditRole = row.CreditRole;
        if (actor is null || source is null || actor.IsLocked || actor.GetProviderId(MetadataProvider.Tmdb) != previousId
            || !string.Equals(actor.Name, row.CurrentName, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(row.DisplayName) || row.DisplayName != row.DisplayName.Trim()
            || StringComparer.OrdinalIgnoreCase.Equals(actor.Name, row.DisplayName)
            || !int.TryParse(source.GetProviderId(MetadataProvider.Tmdb), CultureInfo.InvariantCulture, out var sourceId))
        {
            return Plan.Skip("The person, name or source work no longer matches the selection.");
        }

        if (creditRole is not null && (!correctingIdentity || source is not Series
            || !row.IncludeTelevision || !row.RequireNfo || string.IsNullOrWhiteSpace(creditRole)
            || row.WorkIds is not { Length: > 0 } || row.WorkIds.Distinct().Count() != row.WorkIds.Length))
        {
            return Plan.Skip("A role correction requires a series, a verified replacement ID, and existing NFOs.");
        }

        var originalName = await GetSourceCreditNameAsync(source, sourceId, row.TmdbPersonId, creditRole, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(originalName)
            || (!string.Equals(row.DisplayName, originalName.Trim(), StringComparison.Ordinal)
                && (!Uri.TryCreate(row.BirthNameSource, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)))
        {
            return Plan.Skip("The performer's TMDb ID or proposed name could not be confirmed from the source credits.");
        }

        var target = library.GetPerson(row.DisplayName);
        if (target is not null && (target.IsLocked || target.GetProviderId(MetadataProvider.Tmdb) != providerId))
        {
            return Plan.Skip("The intended name already belongs to a locked or different person.");
        }

        var works = creditRole is null
            ? library.GetItemList(new InternalItemsQuery { PersonIds = [actor.Id], Recursive = true, IsVirtualItem = false })
            : (row.WorkIds ?? []).Distinct().Select(id => library.GetItemById<BaseItem>(id))
                  .OfType<BaseItem>().Where(work => !work.IsVirtualItem && IsPartOfSeries(work, source.Id)).ToArray();
        var castByWork = credits.GetPeopleByItems(works.Select(item => item.Id).ToArray());
        var actorWorks = works.Where(work => castByWork.TryGetValue(work.Id, out var people)
            && people.Any(person => IsSelectedActor(person, row.CurrentName, creditRole))).ToArray();
        if (row.WorkIds is not { Length: > 0 } || !row.WorkIds.Contains(source.Id)
            || (correctingIdentity && creditRole is null
                ? row.WorkIds.Length != 1 || !actorWorks.Any(work => work.Id == source.Id)
                : !actorWorks.Select(work => work.Id).ToHashSet().SetEquals(row.WorkIds)))
        {
            return Plan.Skip("The actor's linked work IDs differ from the selection. Review the updated credits before applying.");
        }

        var edits = new List<Edit>();
        var nfoPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var work in actorWorks.Where(work => row.WorkIds.Contains(work.Id)))
        {
            var television = row.IncludeTelevision && work is Series or Season or Episode;
            var path = GetNfoPath(work, television);
            if (work.IsLocked || work.LockedFields.Contains(MetadataField.Cast)
                || (path is null ? row.RequireNfo || !television : !nfoPaths.Add(path))
                || work is Video video && (video.PrimaryVersionId.HasValue || video.LocalAlternateVersions.Length > 0))
            {
                return Plan.Skip($"Work {work.Id} is locked, has no eligible NFO, or shares metadata with another version.");
            }

            var before = castByWork[work.Id];
            if (before.Any(person => IsSelectedActor(person, row.DisplayName)))
            {
                return Plan.Skip($"Work {work.Id} already contains credits under both names.");
            }

            var after = before.Select(person => IsSelectedActor(person, row.CurrentName, creditRole) ? Rename(person, row.DisplayName) : person)
                .ToArray();
            if (path is null)
            {
                edits.Add(new Edit(work.Id, null, before, after, [], [], default));
                continue;
            }

            var modifiedAt = File.GetLastWriteTimeUtc(path);
            var original = File.ReadAllBytes(path);
            using var stream = new MemoryStream(original);
            var nfo = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            if (nfo.Root?.Name.LocalName is not ("movie" or "tvshow" or "season" or "episodedetails" or "musicvideo"))
            {
                return Plan.Skip($"Work {work.Id} has an unexpected NFO root.");
            }

            var selectedCredits = before.Where(person => IsSelectedActor(person, row.CurrentName, creditRole)).ToArray();
            if (!UpdateNfo(nfo.Root, row, selectedCredits))
            {
                return Plan.Skip($"Work {work.Id} contains an ambiguous actor or role in its NFO.");
            }

            CompleteNfoCredits(nfo.Root, after);
            edits.Add(new Edit(work.Id, path, before, after, original, MovieBackfill.SerializeNfo(nfo), modifiedAt));
        }

        return new Plan(actor, edits.ToArray(), null);
    }

    private static bool IsPartOfSeries(BaseItem item, Guid seriesId) => item switch
    {
        Series series => series.Id == seriesId,
        Season season => season.Series?.Id == seriesId,
        Episode episode => episode.Series?.Id == seriesId,
        _ => false
    };

    private async Task<string?> GetSourceCreditNameAsync(
        BaseItem source, int sourceId, int personId, string? creditRole, CancellationToken cancellationToken)
    {
        var locale = creditRole is null ? OriginalLanguageMovieProvider.GetLocale(source.GetInheritedOriginalLanguage(), null) ?? "en-US" : "en-US";
        var country = source.GetPreferredMetadataCountryCode();
        if (source is Movie)
        {
            var movie = await tmdb.GetMovieAsync(sourceId, locale, null, country, cancellationToken).ConfigureAwait(false);
            return movie?.Id == sourceId ? movie.Credits?.Cast?.FirstOrDefault(p => p.Id == personId)?.OriginalName : null;
        }

        if (source is Series)
        {
            var series = await tmdb.GetSeriesAsync(sourceId, locale, null, country, cancellationToken).ConfigureAwait(false);
            return series?.Id == sourceId
                ? series.Credits?.Cast?.FirstOrDefault(p => p.Id == personId && (creditRole is null
                    || string.Equals(p.Character, creditRole, StringComparison.OrdinalIgnoreCase)))?.OriginalName
                : null;
        }

        if (source is Episode { Series: { } parent, ParentIndexNumber: int season, IndexNumber: int number }
            && int.TryParse(parent.GetProviderId(MetadataProvider.Tmdb), CultureInfo.InvariantCulture, out var seriesId))
        {
            var order = parent.GetProviderId("TmdbEpisodeGroup") ?? string.Empty;
            var episode = await tmdb.GetEpisodeAsync(seriesId, season, number, order, locale, null, country, cancellationToken)
                .ConfigureAwait(false);
            if (episode?.Id != sourceId)
            {
                return null;
            }

            return episode.Credits?.Cast?.FirstOrDefault(p => p.Id == personId)?.OriginalName
                   ?? episode.Credits?.GuestStars?.FirstOrDefault(p => p.Id == personId)?.OriginalName;
        }

        return null;
    }

    private string? GetNfoPath(BaseItem work, bool television)
    {
        var path = providers.GetMetadataSavers(work, library.GetLibraryOptions(work)).OfType<IMetadataFileSaver>()
            .FirstOrDefault(saver => saver.Name.Equals("Nfo", StringComparison.OrdinalIgnoreCase))?.GetSavePath(work);
        if (path is null && television && !string.IsNullOrEmpty(work.Path))
        {
            path = work switch
            {
                Series => Path.Combine(work.Path, "tvshow.nfo"),
                Season => Path.Combine(work.Path, "season.nfo"),
                Episode => Path.ChangeExtension(work.Path, ".nfo"),
                _ => null
            };
        }

        return File.Exists(path) ? path : null;
    }

    private async Task<Result> ApplyAsync(Selection row, Person actor, Edit[] edits, string run)
    {
        var directory = Path.Combine(run, actor.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "before-person.json"), JsonSerializer.SerializeToUtf8Bytes(
            new { actor.Id, actor.Name, actor.ProviderIds, actor.Overview, actor.ProductionLocations, actor.PrimaryImagePath }, Json));

        foreach (var edit in edits)
        {
            var name = Path.Combine(directory, edit.WorkId.ToString("N"));
            if (edit.Path is not null)
            {
                File.WriteAllBytes(name + ".nfo", edit.Original);
            }

            File.WriteAllBytes(name + ".json", JsonSerializer.SerializeToUtf8Bytes(new { edit.Path, edit.Before }, Json));
        }

        var target = library.GetPerson(row.DisplayName);
        if (target is null)
        {
            target = library.GetOrCreatePerson(row.DisplayName);
            if (row.PreviousTmdbPersonId is int previousId && previousId != row.TmdbPersonId)
            {
                target.SetProviderId(MetadataProvider.Tmdb, row.TmdbPersonId.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                await CopyPersonMetadata(actor, target).ConfigureAwait(false);
            }

            await target.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        }

        if (target.IsLocked || target.GetProviderId(MetadataProvider.Tmdb) != row.TmdbPersonId.ToString(CultureInfo.InvariantCulture))
        {
            throw new InvalidDataException("The target profile no longer matches the verified actor.");
        }

        var touched = new List<Edit>();
        try
        {
            foreach (var edit in edits)
            {
                var latest = credits.GetPeopleByItems([edit.WorkId]).GetValueOrDefault(edit.WorkId) ?? [];
                if (!SameCredits(latest, edit.Before)
                    || edit.Path is not null && !File.ReadAllBytes(edit.Path).AsSpan().SequenceEqual(edit.Original))
                {
                    throw new InvalidDataException($"Work {edit.WorkId} changed since approval.");
                }

                touched.Add(edit);
                WriteCredits(edit, edit.Modified, edit.After);
            }
        }
        catch (Exception error)
        {
            var errors = new List<Exception> { error };
            foreach (var edit in touched)
            {
                try
                {
                    WriteCredits(edit, edit.Original, edit.Before);
                }
                catch (Exception restoreError)
                {
                    errors.Add(restoreError);
                }
            }

            if (errors.Count > 1)
            {
                throw new AggregateException("Actor update rollback requires attention. The original credits and NFOs are in the run backup.", errors);
            }

            throw;
        }

        return new Result(actor.Id, target.Id, edits.Select(edit => edit.WorkId).ToArray(), null);
    }

    private async Task CopyPersonMetadata(Person actor, Person target)
    {
        target.ProviderIds = new Dictionary<string, string>(actor.ProviderIds, StringComparer.OrdinalIgnoreCase);
        target.Overview = actor.Overview;
        target.ProductionLocations = [.. actor.ProductionLocations];
        target.PremiereDate = actor.PremiereDate;
        target.EndDate = actor.EndDate;
        if (File.Exists(actor.PrimaryImagePath))
        {
            var mime = Path.GetExtension(actor.PrimaryImagePath).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                _ => "image/jpeg"
            };
            await using var image = File.OpenRead(actor.PrimaryImagePath);
            await providers.SaveImage(target, image, mime, ImageType.Primary, null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void WriteCredits(Edit edit, byte[] sidecar, IReadOnlyList<PersonInfo> people)
    {
        if (edit.Path is not null)
        {
            monitor.ReportFileSystemChangeBeginning(edit.Path);
        }

        try
        {
            WriteCreditsNfo(edit, sidecar);
            credits.UpdatePeople(edit.WorkId, people);
            var saved = credits.GetPeopleByItems([edit.WorkId]).GetValueOrDefault(edit.WorkId) ?? [];
            if (!SameCredits(saved, people))
            {
                throw new InvalidDataException($"The saved credits do not match the expected credits for work {edit.WorkId}.");
            }
        }
        finally
        {
            if (edit.Path is not null)
            {
                monitor.ReportFileSystemChangeComplete(edit.Path, false);
            }
        }
    }

    private static bool IsSelectedActor(PersonInfo person, string name, string? role = null)
        => person.Type is PersonKind.Actor or PersonKind.GuestStar
           && string.Equals(person.Name, name, StringComparison.OrdinalIgnoreCase)
           && (role is null || string.Equals(person.Role, role, StringComparison.OrdinalIgnoreCase));

    private static bool SameCredits(IEnumerable<PersonInfo> left, IEnumerable<PersonInfo> right)
        => left.Select(x => (x.Name, x.Type, Role: x.Role ?? string.Empty, x.SortOrder))
            .SequenceEqual(right.Select(x => (x.Name, x.Type, Role: x.Role ?? string.Empty, x.SortOrder)));

    private static PersonInfo Rename(PersonInfo person, string name) => new()
    {
        ItemId = person.ItemId,
        Name = name,
        Type = person.Type,
        Role = person.Role ?? string.Empty,
        SortOrder = person.SortOrder
    };

    private static bool UpdateNfo(XElement root, Selection row, IReadOnlyList<PersonInfo> selectedCredits)
    {
        var actors = root.Elements("actor").Where(actor =>
            ReadPersonType(actor) is PersonKind.Actor or PersonKind.GuestStar
            && (StringComparer.OrdinalIgnoreCase.Equals((string?)actor.Element("name"), row.CurrentName)
                || StringComparer.OrdinalIgnoreCase.Equals((string?)actor.Element("name"), row.DisplayName))).ToList();
        if (row.CreditRole is not null)
        {
            if (actors.Any(actor => string.IsNullOrWhiteSpace((string?)actor.Element("role"))))
            {
                return false;
            }

            actors.RemoveAll(actor => !string.Equals((string?)actor.Element("role"), row.CreditRole, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var credit in selectedCredits)
        {
            var matching = actors.Where(actor => ReadPersonType(actor) == credit.Type && string.Equals((string?)actor.Element("role") ?? string.Empty,
                credit.Role ?? string.Empty, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length > 1)
            {
                return false;
            }

            var actor = matching.SingleOrDefault();
            if (actor is null && selectedCredits.Count == 1 && actors.Count == 1
                && ReadPersonType(actors[0]) == credit.Type && string.IsNullOrWhiteSpace((string?)actors[0].Element("role")))
            {
                actor = actors[0];
            }

            if (actor is null)
            {
                actor = new XElement("actor", new XElement("name", row.DisplayName),
                    new XElement("role", credit.Role ?? string.Empty), new XElement("type", credit.Type));
                root.Add(actor);
            }
            else
            {
                if (row.PreviousTmdbPersonId is int previousId && previousId != row.TmdbPersonId)
                {
                    actor.Elements().Where(element => element.Name.LocalName is "imdbid" or "tmdbid" or "uniqueid" or "thumb").Remove();
                }

                actor.SetElementValue("name", row.DisplayName);
                actors.Remove(actor);
            }

            if (row.PreviousTmdbPersonId is int oldId && oldId != row.TmdbPersonId)
            {
                actor.SetElementValue("tmdbid", row.TmdbPersonId.ToString(CultureInfo.InvariantCulture));
            }
        }

        return actors.Count == 0;
    }

    private static void WriteCreditsNfo(Edit edit, byte[] content)
    {
        if (edit.Path is not null)
        {
            MovieBackfill.WriteAtomic(edit.Path, content, edit.ModifiedAt);
        }
    }

    private static PersonKind ReadPersonType(XElement element)
        => Enum.TryParse<PersonKind>((string?)element.Element("type"), true, out var kind) ? kind : PersonKind.Actor;

    private static void CompleteNfoCredits(XElement root, IReadOnlyList<PersonInfo> people)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        foreach (var person in people)
        {
            if (person.Type is PersonKind.Director or PersonKind.Writer)
            {
                var tag = person.Type == PersonKind.Director ? "director" : "credits";
                var exists = root.Elements(tag).Concat(person.Type == PersonKind.Writer ? root.Elements("writer") : [])
                    .SelectMany(element => element.Value.Split('|', StringSplitOptions.TrimEntries))
                    .Contains(person.Name, names);
                if (!exists)
                {
                    root.Add(new XElement(tag, person.Name));
                }

                continue;
            }

            var candidates = root.Elements("actor").Where(element => ReadPersonType(element) == person.Type
                && names.Equals((string?)element.Element("name"), person.Name)).ToArray();
            var matching = candidates.FirstOrDefault(element => names.Equals((string?)element.Element("role") ?? string.Empty,
                person.Role ?? string.Empty));
            if (matching is not null)
            {
                if (matching.Element("sortorder") is null && person.SortOrder.HasValue)
                {
                    matching.Add(new XElement("sortorder", person.SortOrder.Value));
                }

                continue;
            }

            if (candidates is [var only] && string.IsNullOrWhiteSpace((string?)only.Element("role"))
                && people.Count(credit => credit.Type == person.Type && names.Equals(credit.Name, person.Name)) == 1)
            {
                only.SetElementValue("role", person.Role);
                if (only.Element("sortorder") is null && person.SortOrder.HasValue)
                {
                    only.Add(new XElement("sortorder", person.SortOrder.Value));
                }

                continue;
            }

            var actor = new XElement("actor", new XElement("name", person.Name), new XElement("type", person.Type));
            if (!string.IsNullOrWhiteSpace(person.Role))
            {
                actor.Add(new XElement("role", person.Role));
            }

            if (person.SortOrder.HasValue)
            {
                actor.Add(new XElement("sortorder", person.SortOrder.Value));
            }

            root.Add(actor);
        }
    }

    private void RestoreCredits(string selectionPath, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var selection = JsonSerializer.Deserialize<Recovery[]>(File.ReadAllBytes(selectionPath), Json);
        if (selection is not { Length: > 0 and <= 5 }
            || selection.Select(item => item.WorkId).Distinct().Count() != selection.Length)
        {
            throw new InvalidDataException("Choose one to five distinct works from the actor run backups.");
        }

        var edits = selection.Select(PrepareRecovery).ToArray();
        var backup = Path.Combine(_directory, "recovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        File.Move(selectionPath, Path.Combine(backup, "selection.json"));
        for (var index = 0; index < edits.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edit = edits[index];
            var stem = Path.Combine(backup, edit.WorkId.ToString("N"));
            if (edit.Path is not null)
            {
                File.WriteAllBytes(stem + ".nfo", edit.Original);
            }

            File.WriteAllBytes(stem + ".json", JsonSerializer.SerializeToUtf8Bytes(edit.Before, Json));
            var latest = credits.GetPeopleByItems([edit.WorkId]).GetValueOrDefault(edit.WorkId) ?? [];
            if (!SameCredits(latest, edit.Before)
                || edit.Path is not null && !File.ReadAllBytes(edit.Path).AsSpan().SequenceEqual(edit.Original))
            {
                throw new InvalidDataException($"Work {edit.WorkId} changed before the credits could be restored.");
            }

            try
            {
                WriteCredits(edit, edit.Modified, edit.After);
            }
            catch
            {
                WriteCredits(edit, edit.Original, edit.Before);
                throw;
            }

            logger.LogInformation("Restored {CreditCount} credits for {WorkId} from the original actor backfill",
                edit.After.Count, edit.WorkId);
            progress.Report((index + 1) * 100d / edits.Length);
        }
    }

    private Edit PrepareRecovery(Recovery row)
    {
        var directory = Path.Combine(_directory, "runs", row.RunId.ToString("N"));
        var originalSelection = JsonSerializer.Deserialize<Selection[]>(File.ReadAllBytes(Path.Combine(directory, "selection.json")), Json)!;
        var actor = originalSelection.Single(item => item.PersonId == row.PersonId && item.WorkIds.Contains(row.WorkId));
        var result = JsonSerializer.Deserialize<Result[]>(File.ReadAllBytes(Path.Combine(directory, "results.json")), Json)!
            .Single(item => item.PersonId == row.PersonId && item.SkippedReason is null && item.WorkIds.Contains(row.WorkId));
        var target = result.TargetPersonId is Guid targetId ? library.GetItemById<Person>(targetId) : null;
        var work = library.GetItemById(row.WorkId);
        if (work is null || work.IsLocked || work.LockedFields.Contains(MetadataField.Cast)
            || target is null || target.Name != actor.DisplayName
            || target.GetProviderId(MetadataProvider.Tmdb) != actor.TmdbPersonId.ToString(CultureInfo.InvariantCulture))
        {
            throw new InvalidDataException("The work or person no longer matches the actor run backup.");
        }

        var stem = Path.Combine(directory, row.PersonId.ToString("N"), row.WorkId.ToString("N"));
        var saved = JsonSerializer.Deserialize<CreditBackup>(File.ReadAllBytes(stem + ".json"), Json)!;
        var television = actor.IncludeTelevision && work is Series or Season or Episode;
        var path = GetNfoPath(work, television);
        if (path != saved.Path || path is null && !television)
        {
            throw new InvalidDataException("The NFO path no longer matches the actor run backup.");
        }

        var restored = saved.Before.Select(person => IsSelectedActor(person, actor.CurrentName) ? Rename(person, actor.DisplayName) : person).ToArray();
        var current = credits.GetPeopleByItems([row.WorkId]).GetValueOrDefault(row.WorkId) ?? [];
        if (!current.Any(person => IsSelectedActor(person, actor.DisplayName))
            || current.Any(person => !restored.Any(previous => person.Name == previous.Name && person.Type == previous.Type
                && (person.Role ?? string.Empty) == (previous.Role ?? string.Empty))))
        {
            throw new InvalidDataException("Current credits are not a subset of the actor run backup with the confirmed rename.");
        }

        if (path is null)
        {
            return new Edit(row.WorkId, null, current, restored, [], [], default);
        }

        var modifiedAt = File.GetLastWriteTimeUtc(path);
        var original = File.ReadAllBytes(path);
        using var stream = new MemoryStream(original);
        var nfo = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        if (nfo.Root?.Name.LocalName is not ("movie" or "tvshow" or "season" or "episodedetails" or "musicvideo"))
        {
            throw new InvalidDataException("Unexpected NFO type in the actor run backup.");
        }

        CompleteNfoCredits(nfo.Root, restored);
        return new Edit(row.WorkId, path, current, restored, original, MovieBackfill.SerializeNfo(nfo), modifiedAt);
    }

    private sealed record Recovery(Guid RunId, Guid PersonId, Guid WorkId);

    private sealed record CreditBackup(string? Path, PersonInfo[] Before);

    private sealed record Selection(Guid PersonId, int TmdbPersonId, string CurrentName, string DisplayName, Guid SourceMovieId,
        Guid[] WorkIds, string? BirthNameSource, int? PreviousTmdbPersonId = null, bool IncludeTelevision = false,
        Guid? SourceWorkId = null, bool RequireNfo = false, string? CreditRole = null);

    private sealed record Plan(Person? Actor, Edit[] Edits, string? Error)
    {
        public static Plan Skip(string reason) => new(null, [], reason);
    }

    private sealed record Edit(Guid WorkId, string? Path, IReadOnlyList<PersonInfo> Before, IReadOnlyList<PersonInfo> After,
        byte[] Original, byte[] Modified, DateTime ModifiedAt);

    private sealed record Result(Guid PersonId, Guid? TargetPersonId, Guid[] WorkIds, string? SkippedReason);
}
