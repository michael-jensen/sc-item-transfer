using ItemCopy.Api;
using ItemCopy.Cli;
using ItemCopy.Config;
using ItemCopy.Http;
using ItemCopy.Tests.Fakes;

namespace ItemCopy.Tests.Api;

public class AuthoringClientTests
{
    private const string Home = "/sitecore/content/MySite/Home";
    private const string Media = "/sitecore/media library/Project/MySite";

    private readonly FakeSitecore _fake = new();
    private readonly SitecoreEnvironment _source = new("DEV", FakeSitecore.SourceHost, "dev-client", "secret");

    private AuthoringClient Client()
    {
        var httpClient = new HttpClient(_fake);
        var ui = new Ui(new StringWriter(), TextReader.Null, interactive: false, verbose: false, color: false);
        var tokens = new TokenProvider(httpClient, FakeSitecore.AuthUrl, "https://api.test", new ManualTime());
        return new AuthoringClient(new SitecoreHttp(httpClient, tokens, new RetryPolicy { Delay = (_, _) => Task.CompletedTask }, ui));
    }

    [Fact]
    public async Task Looks_up_every_path_in_one_request()
    {
        _fake.SourceItems[Home] = "{11111111-1111-1111-1111-111111111111}";

        var found = await Client().GetItemsAsync(_source, "master", [Home, Media], CancellationToken.None);

        Assert.Equal(new ItemLookup("{11111111-1111-1111-1111-111111111111}", null), found[Home]);
        Assert.Equal(new ItemLookup(null, null), found[Media]);
        var query = Assert.Single(_fake.AuthoringQueries);
        Assert.Equal((FakeSitecore.SourceHost, "master"), (query.Host, query.Database));
        Assert.Equal([Home, Media], query.Paths);
    }

    [Fact]
    public async Task Finds_paths_whatever_their_case_and_looks_each_up_once()
    {
        _fake.SourceItems[Home] = "{11111111-1111-1111-1111-111111111111}";

        var found = await Client().GetItemsAsync(_source, "master", [Home, Home.ToUpperInvariant()], CancellationToken.None);

        Assert.NotNull(found[Home.ToLowerInvariant()].Id);
        Assert.Single(Assert.Single(_fake.AuthoringQueries).Paths);
    }

    [Fact]
    public async Task Sends_paths_as_variables_so_quotes_and_spaces_survive()
    {
        const string odd = "/sitecore/content/My \"Quoted\" Site/It's {here}";
        _fake.SourceItems[odd] = "{22222222-2222-2222-2222-222222222222}";

        var found = await Client().GetItemsAsync(_source, "master", [odd], CancellationToken.None);

        Assert.NotNull(found[odd].Id);
    }

    [Fact]
    public async Task Looks_in_the_given_database()
    {
        _fake.SourceItems[Home] = "{11111111-1111-1111-1111-111111111111}";

        var found = await Client().GetItemsAsync(_source, "web", [Home], CancellationToken.None);

        Assert.Null(found[Home].Id);
        Assert.Equal("web", Assert.Single(_fake.AuthoringQueries).Database);
    }

    [Fact]
    public async Task Reports_an_error_for_one_path_against_that_path()
    {
        _fake.SourceItems[Home] = "{11111111-1111-1111-1111-111111111111}";
        _fake.AuthoringItemErrors[Media] = "Access denied";

        var found = await Client().GetItemsAsync(_source, "master", [Home, Media], CancellationToken.None);

        Assert.NotNull(found[Home].Id);
        Assert.Equal(new ItemLookup(null, "Access denied"), found[Media]);
    }

    [Fact]
    public async Task Reports_errors_for_paths_even_when_the_api_drops_all_data()
    {
        _fake.SourceItems[Home] = "{11111111-1111-1111-1111-111111111111}";
        _fake.AuthoringItemErrors[Media] = "Item not found";
        _fake.AuthoringItemErrorNullsData = true;

        var found = await Client().GetItemsAsync(_source, "master", [Home, Media], CancellationToken.None);

        Assert.Equal(new ItemLookup(null, "Item not found"), found[Media]);
        Assert.Equal("{11111111-1111-1111-1111-111111111111}", found[Home].Id);
    }

    [Fact]
    public async Task Throws_when_the_query_fails_as_a_whole()
    {
        _fake.AuthoringRequestError = "The field 'item' does not exist on type 'Query'.";

        var ex = await Assert.ThrowsAsync<SitecoreApiException>(() => Client().GetItemsAsync(_source, "master", [Home], CancellationToken.None));

        Assert.Contains("The field 'item' does not exist", ex.Message);
    }

    [Fact]
    public async Task Throws_when_the_endpoint_is_unavailable()
    {
        _fake.AuthoringUnavailable.Add(FakeSitecore.SourceHost);

        var ex = await Assert.ThrowsAsync<SitecoreApiException>(() => Client().GetItemsAsync(_source, "master", [Home], CancellationToken.None));

        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task Sends_nothing_when_there_are_no_paths()
    {
        var found = await Client().GetItemsAsync(_source, "master", [], CancellationToken.None);

        Assert.Empty(found);
        Assert.Empty(_fake.Requests);
    }
}
