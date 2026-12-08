using ItemCopy.Api;
using ItemCopy.Config;

namespace ItemCopy.Pipeline;

/// <summary><see cref="Problems"/> stop the run. <see cref="Warnings"/> say what couldn't be checked.</summary>
public sealed record PathCheckResult(IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

/// <summary>
/// Checks a job against the environments before anything is created, so a run doesn't stop partway
/// on a path that could never work: every path must exist in the source, and every item's parent
/// must exist in the destination with the same ID, unless an earlier item copies it. An earlier
/// item that deletes the parent counts too.
/// </summary>
public sealed class PathChecker(AuthoringClient authoring, TimeSpan? timeLimit = null)
{
    /// <summary>
    /// How long the whole check may take, retries included, before the run carries on without it.
    /// Generous because a GraphQL endpoint's first request after a restart can be slow.
    /// </summary>
    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _timeLimit = timeLimit ?? DefaultTimeLimit;

    public async Task<PathCheckResult> CheckAsync(Job job, SitecoreEnvironment source, SitecoreEnvironment destination, CancellationToken ct)
    {
        // Lookups use the limited token; the catch filters use ct, so Ctrl+C still cancels the command.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeLimit);

        var problems = new List<string>();
        var warnings = new List<string>();
        var items = job.Items;
        var parents = items.Select(i => ParentOf(i.Path)).ToList();

        IReadOnlyDictionary<string, ItemLookup> inSource;
        try
        {
            // Parents too, for their IDs.
            inSource = await authoring.GetItemsAsync(source, job.Database, [.. items.Select(i => i.Path), .. parents.OfType<string>()], limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            warnings.Add($"Couldn't check that the paths exist in {source.Name}, so a missing path will only show up when its turn comes. {Reason(ex, limit)}");
            return new PathCheckResult(problems, warnings);
        }

        // Items whose parent must already be in the destination: they exist in the source, and no earlier item writes or deletes their parent.
        var needParent = new List<int>();
        for (var i = 0; i < items.Count; i++)
        {
            var path = items[i].Path;
            var found = inSource[path];
            if (found.Error is not null)
            {
                problems.Add($"Couldn't look up '{path}' in {source.Name}: {found.Error}");
                continue;
            }
            if (found.Id is null)
            {
                problems.Add($"'{path}' doesn't exist in {source.Name}'s {job.Database} database.");
                continue;
            }
            if (parents[i] is not { } parent)
                continue;

            // The last earlier item that writes or deletes the parent decides whether it's there when this item loads.
            var last = items.Take(i).LastOrDefault(earlier => Copies(earlier, parent) || Deletes(earlier, parent));
            if (last is null)
                needParent.Add(i);
            else if (!Copies(last, parent))
                problems.Add($"{NotInTree(path)}: '{last.Path}' (OverrideExistingTree, SingleItem) deletes its parent '{parent}' first. Copy '{parent}' again in between, or give '{last.Path}' the ItemAndDescendants scope.");
        }

        if (needParent.Count == 0)
            return new PathCheckResult(problems, warnings);

        IReadOnlyDictionary<string, ItemLookup> inDestination;
        try
        {
            inDestination = await authoring.GetItemsAsync(destination, job.Database, [.. needParent.Select(i => parents[i]!)], limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            warnings.Add($"Couldn't check the parents in {destination.Name}, so an item whose parent is missing there would be copied but not appear in the content tree. {Reason(ex, limit)}");
            return new PathCheckResult(problems, warnings);
        }

        foreach (var i in needParent)
        {
            var path = items[i].Path;
            var parent = parents[i]!;
            var there = inDestination[parent];

            if (there.Error is not null)
            {
                problems.Add($"Couldn't look up '{parent}', the parent of '{path}', in {destination.Name}: {there.Error}");
            }
            else if (there.Id is null)
            {
                var later = items.Skip(i + 1).FirstOrDefault(l => Copies(l, parent));
                var fix = later is null ? $"Add '{parent}' to the job before it." : $"Move '{later.Path}' before it.";
                problems.Add($"{NotInTree(path)}: its parent '{parent}' doesn't exist in {destination.Name}'s {job.Database} database. {fix}");
            }
            else if (inSource[parent] is not { Id: { } sourceId })
            {
                // The child exists in the source, so its parent does too; without its ID the destination's copy can't be vouched for.
                var detail = inSource[parent].Error ?? "the lookup returned no item";
                problems.Add($"Couldn't look up '{parent}', the parent of '{path}', in {source.Name}, so its ID can't be compared with {destination.Name}'s: {detail}");
            }
            else if (!SameId(sourceId, there.Id))
            {
                problems.Add($"{NotInTree(path)}: its parent '{parent}' has a different ID in {destination.Name} than in {source.Name}.");
            }
        }

        return new PathCheckResult(problems, warnings);
    }

    private string Reason(Exception ex, CancellationTokenSource limit) =>
        limit.IsCancellationRequested
            ? $"No answer within {(_timeLimit.TotalMinutes >= 1 ? $"{_timeLimit.TotalMinutes:0.#} minutes" : $"{_timeLimit.TotalSeconds:0.#} seconds")}."
            : ex.Message;

    private static string NotInTree(string path) => $"'{path}' would be copied but not appear in the content tree";

    /// <summary>The parent path, or null for a path with none (<c>/sitecore</c>).</summary>
    internal static string? ParentOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : null;
    }

    /// <summary>True if running <paramref name="item"/> writes the item at <paramref name="path"/>.</summary>
    private static bool Copies(JobItem item, string path) =>
        string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)
        || item.Scope == TransferScope.ItemAndDescendants && JobValidator.IsAncestor(item.Path, path);

    /// <summary>True if running <paramref name="item"/> deletes the existing item at <paramref name="path"/> without writing it again.</summary>
    private static bool Deletes(JobItem item, string path) =>
        item is { MergeStrategy: MergeStrategy.OverrideExistingTree, Scope: TransferScope.SingleItem }
        && JobValidator.IsAncestor(item.Path, path);

    /// <summary>Compares item IDs whether or not they have braces, hyphens or upper case.</summary>
    private static bool SameId(string a, string b) =>
        Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y)
            ? x == y
            : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
