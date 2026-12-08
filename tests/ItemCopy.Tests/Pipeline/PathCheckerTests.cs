using ItemCopy.Api;
using ItemCopy.Cli;
using ItemCopy.Config;
using ItemCopy.Http;
using ItemCopy.Pipeline;
using ItemCopy.Tests.Fakes;

namespace ItemCopy.Tests.Pipeline;

public class PathCheckerTests
{
    private const string Content = "/sitecore/content";
    private const string Site = "/sitecore/content/MySite";
    private const string Home = "/sitecore/content/MySite/Home";
    private const string About = "/sitecore/content/MySite/Home/About";
    private const string Team = "/sitecore/content/MySite/Home/About/Team";
    private const string MediaFolder = "/sitecore/media library/Project";
    private const string Media = "/sitecore/media library/Project/MySite";

    private readonly FakeSitecore _fake = new();
    private readonly SitecoreEnvironment _source = new("DEV", FakeSitecore.SourceHost, "dev-client", "secret");
    private readonly SitecoreEnvironment _destination = new("SIT", FakeSitecore.DestinationHost, "sit-client", "secret");

    public PathCheckerTests()
    {
        // Source tree: every path used in these tests, with stable IDs.
        foreach (var path in new[] { Content, Site, Home, About, Team, MediaFolder, Media })
            _fake.SourceItems[path] = Id(path);
    }

    /// <summary>A stable ID per path, so the same item has the same ID in both environments.</summary>
    private static string Id(string path) => $"{{{new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant())))}}}";

    private void InDestination(params string[] paths)
    {
        foreach (var path in paths)
            _fake.DestinationItems[path] = Id(path);
    }

    private TimeSpan? _timeLimit;
    private CancellationToken _ct = CancellationToken.None;

    private Task<PathCheckResult> CheckAsync(params JobItem[] items)
    {
        var httpClient = new HttpClient(_fake);
        var ui = new Ui(new StringWriter(), TextReader.Null, interactive: false, verbose: false, color: false);
        var tokens = new TokenProvider(httpClient, FakeSitecore.AuthUrl, "https://api.test", new ManualTime());
        var authoring = new AuthoringClient(new SitecoreHttp(httpClient, tokens, new RetryPolicy { Delay = (_, _) => Task.CompletedTask }, ui));
        return new PathChecker(authoring, _timeLimit).CheckAsync(new Job("DEV", "SIT", "master", items), _source, _destination, _ct);
    }

    private static JobItem Item(string path, TransferScope scope = TransferScope.ItemAndDescendants) =>
        new(path, scope, MergeStrategy.OverrideExistingItem);

    [Fact]
    public async Task Passes_when_every_path_exists_and_every_parent_is_in_the_destination()
    {
        InDestination(Site, MediaFolder);

        var check = await CheckAsync(Item(Home), Item(Media));

        Assert.Empty(check.Problems);
        Assert.Empty(check.Warnings);
        Assert.Equal(2, _fake.AuthoringQueries.Count); // one per environment
    }

    [Fact]
    public async Task Reports_a_path_missing_from_the_source()
    {
        InDestination(Site, MediaFolder);
        const string missing = "/sitecore/media library/Project/Sample";

        var check = await CheckAsync(Item(Home), Item(missing));

        var problem = Assert.Single(check.Problems);
        Assert.Equal($"'{missing}' doesn't exist in DEV's master database.", problem);
    }

    [Fact]
    public async Task Reports_every_missing_path_at_once()
    {
        InDestination(Site);

        var check = await CheckAsync(Item("/sitecore/content/MySite/Nope1"), Item("/sitecore/content/MySite/Nope2"));

        Assert.Equal(2, check.Problems.Count);
    }

    [Fact]
    public async Task Reports_a_parent_missing_from_the_destination()
    {
        var check = await CheckAsync(Item(Home));

        var problem = Assert.Single(check.Problems);
        Assert.Equal($"'{Home}' would be copied but not appear in the content tree: its parent '{Site}' doesn't exist in SIT's master database. Add '{Site}' to the job before it.", problem);
    }

    [Fact]
    public async Task Accepts_a_parent_that_an_earlier_item_copies()
    {
        InDestination(Site);

        var check = await CheckAsync(Item(Home, TransferScope.SingleItem), Item(About));

        Assert.Empty(check.Problems);
        // About's parent (Home) is copied first, so only Home's parent is looked up in the destination.
        Assert.Equal([Site], _fake.AuthoringQueries.Single(q => q.Host == FakeSitecore.DestinationHost).Paths);
    }

    [Fact]
    public async Task Accepts_a_parent_inside_an_earlier_item_and_descendants_tree()
    {
        InDestination(Site);

        var check = await CheckAsync(Item(Home, TransferScope.ItemAndDescendants), Item(Team, TransferScope.SingleItem));

        Assert.Empty(check.Problems);
    }

    [Fact]
    public async Task Does_not_count_a_parent_below_an_earlier_single_item()
    {
        InDestination(Site);

        var check = await CheckAsync(Item(Home, TransferScope.SingleItem), Item(Team));

        Assert.Contains($"its parent '{About}' doesn't exist in SIT's master database", Assert.Single(check.Problems));
    }

    [Fact]
    public async Task Reports_a_parent_that_an_earlier_item_deletes()
    {
        InDestination(Content, Site, Home);

        var check = await CheckAsync(new JobItem(Site, TransferScope.SingleItem, MergeStrategy.OverrideExistingTree), Item(About));

        Assert.Equal(
            $"'{About}' would be copied but not appear in the content tree: '{Site}' (OverrideExistingTree, SingleItem) deletes its parent '{Home}' first. " +
            $"Copy '{Home}' again in between, or give '{Site}' the ItemAndDescendants scope.",
            Assert.Single(check.Problems));
    }

    [Fact]
    public async Task Accepts_a_deleted_parent_that_a_later_item_copies_again_first()
    {
        InDestination(Content, Site, Home);

        var check = await CheckAsync(new JobItem(Site, TransferScope.SingleItem, MergeStrategy.OverrideExistingTree), Item(Home, TransferScope.SingleItem), Item(About));

        Assert.Empty(check.Problems);
    }

    [Fact]
    public async Task Says_when_a_later_item_copies_the_missing_parent()
    {
        InDestination(Site);

        var check = await CheckAsync(Item(About), Item(Home));

        var problem = Assert.Single(check.Problems);
        Assert.Equal($"'{About}' would be copied but not appear in the content tree: its parent '{Home}' doesn't exist in SIT's master database. Move '{Home}' before it.", problem);
    }

    [Fact]
    public async Task Reports_a_parent_with_a_different_id_in_the_destination()
    {
        _fake.DestinationItems[Site] = "{99999999-9999-9999-9999-999999999999}";

        var check = await CheckAsync(Item(Home));

        Assert.Equal($"'{Home}' would be copied but not appear in the content tree: its parent '{Site}' has a different ID in SIT than in DEV.", Assert.Single(check.Problems));
    }

    [Fact]
    public async Task Compares_ids_whatever_their_format()
    {
        _fake.DestinationItems[Site] = Guid.Parse(Id(Site)).ToString("N").ToUpperInvariant();

        var check = await CheckAsync(Item(Home));

        Assert.Empty(check.Problems);
    }

    [Fact]
    public async Task Does_not_check_the_parent_of_a_path_missing_from_the_source()
    {
        var check = await CheckAsync(Item("/sitecore/content/Nowhere/Home"));

        Assert.Single(check.Problems);
        Assert.DoesNotContain(_fake.AuthoringQueries, q => q.Host == FakeSitecore.DestinationHost);
    }

    [Fact]
    public async Task Reports_a_lookup_error_as_a_problem()
    {
        InDestination(Site);
        _fake.SourceItemErrors[Home] = "Access denied";

        var check = await CheckAsync(Item(Home));

        Assert.Equal($"Couldn't look up '{Home}' in DEV: Access denied", Assert.Single(check.Problems));
    }

    [Fact]
    public async Task Reports_a_parent_whose_source_id_cannot_be_looked_up()
    {
        _fake.DestinationItems[Site] = "{99999999-9999-9999-9999-999999999999}";
        _fake.SourceItemErrors[Site] = "Access denied";

        var check = await CheckAsync(Item(Home));

        Assert.Equal(
            $"Couldn't look up '{Site}', the parent of '{Home}', in DEV, so its ID can't be compared with SIT's: Access denied",
            Assert.Single(check.Problems));
    }

    [Fact]
    public async Task Warns_and_lets_the_run_continue_when_the_source_cannot_be_checked()
    {
        _fake.AuthoringUnavailable.Add(FakeSitecore.SourceHost);

        var check = await CheckAsync(Item(Home));

        Assert.Empty(check.Problems);
        Assert.StartsWith("Couldn't check that the paths exist in DEV", Assert.Single(check.Warnings));
    }

    [Fact]
    public async Task Gives_up_on_a_source_that_does_not_answer_in_time()
    {
        _fake.AuthoringHangs.Add(FakeSitecore.SourceHost);
        _timeLimit = TimeSpan.FromMilliseconds(200);

        var check = await CheckAsync(Item(Home)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(check.Problems);
        var warning = Assert.Single(check.Warnings);
        Assert.StartsWith("Couldn't check that the paths exist in DEV", warning);
        Assert.EndsWith("No answer within 0.2 seconds.", warning);
    }

    [Fact]
    public async Task Keeps_source_problems_when_the_destination_does_not_answer_in_time()
    {
        _fake.AuthoringHangs.Add(FakeSitecore.DestinationHost);
        _timeLimit = TimeSpan.FromMilliseconds(200);

        var check = await CheckAsync(Item(Home), Item("/sitecore/content/MySite/Nope")).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(check.Problems);
        Assert.StartsWith("Couldn't check the parents in SIT", Assert.Single(check.Warnings));
    }

    [Fact]
    public async Task Ctrl_c_cancels_the_check_instead_of_skipping_it()
    {
        _fake.AuthoringHangs.Add(FakeSitecore.SourceHost);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        _ct = cts.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CheckAsync(Item(Home)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Keeps_source_problems_when_the_destination_cannot_be_checked()
    {
        _fake.AuthoringUnavailable.Add(FakeSitecore.DestinationHost);

        var check = await CheckAsync(Item(Home), Item("/sitecore/content/MySite/Nope"));

        Assert.Single(check.Problems);
        Assert.StartsWith("Couldn't check the parents in SIT", Assert.Single(check.Warnings));
    }
}
