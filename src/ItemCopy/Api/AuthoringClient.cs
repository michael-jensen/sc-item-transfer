using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ItemCopy.Config;
using ItemCopy.Http;

namespace ItemCopy.Api;

/// <summary>The result of looking up one path: its item ID, or null if no item has that path, or the error the API gave for it.</summary>
public sealed record ItemLookup(string? Id, string? Error);

/// <summary>
/// Authoring and Management GraphQL API. Used only to look items up, which is fast and, unlike
/// creating a content transfer, starts nothing on the environment.
/// </summary>
public sealed class AuthoringClient(SitecoreHttp http)
{
    private const string Endpoint = "/sitecore/api/authoring/graphql/v1/";

    /// <summary>
    /// Looks up <paramref name="paths"/> in <paramref name="database"/>, normally with a single request.
    /// The result is keyed by path, case-insensitively. Throws <see cref="SitecoreApiException"/> if a
    /// request as a whole fails, for example because the endpoint isn't available.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ItemLookup>> GetItemsAsync(
        SitecoreEnvironment env, string database, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var result = new Dictionary<string, ItemLookup>(StringComparer.OrdinalIgnoreCase);
        var pending = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        while (pending.Count > 0)
        {
            // Each pass settles at least one path, so this ends.
            var (settled, unanswered) = await QueryAsync(env, database, pending, ct);
            foreach (var (path, lookup) in settled)
                result[path] = lookup;
            pending = unanswered;
        }
        return result;
    }

    /// <summary>
    /// One request. Returns the paths it settled, plus the paths left unanswered because an error for
    /// another path nulled the whole <c>data</c> object (GraphQL does that when <c>item</c> is non-null
    /// in the schema), which the caller asks about again.
    /// </summary>
    private async Task<(Dictionary<string, ItemLookup> Settled, List<string> Unanswered)> QueryAsync(
        SitecoreEnvironment env, string database, List<string> distinct, CancellationToken ct)
    {
        // Paths go in as variables, so quotes and other characters in item names need no escaping.
        var query = new StringBuilder("query($database: String!");
        for (var i = 0; i < distinct.Count; i++)
            query.Append($", $p{i}: String!");
        query.Append(") {");
        for (var i = 0; i < distinct.Count; i++)
            query.Append($" i{i}: item(where: {{ database: $database, path: $p{i} }}) {{ itemId }}");
        query.Append(" }");

        var variables = new Dictionary<string, string> { ["database"] = database };
        for (var i = 0; i < distinct.Count; i++)
            variables[$"p{i}"] = distinct[i];

        var action = $"Looking up {distinct.Count} item(s) in {env.Name}";
        using var response = await http.SendAsync(
            env,
            () => new HttpRequestMessage(HttpMethod.Post, new Uri(env.BaseUri, Endpoint))
            {
                Content = JsonContent.Create(new { query = query.ToString(), variables }),
            },
            ct);
        await SitecoreHttp.EnsureSuccessAsync(response, action, ct);
        var body = await SitecoreHttp.ReadJsonAsync<GraphQlResponse>(response, action, ct);

        var aliases = Enumerable.Range(0, distinct.Count).ToDictionary(i => $"i{i}", i => distinct[i]);
        var errorsByAlias = new Dictionary<string, string>();
        var otherErrors = new List<string>();
        foreach (var error in body.Errors ?? [])
        {
            var message = error.Message ?? "unknown error";
            if (error.Path is [{ ValueKind: JsonValueKind.String } first, ..] && first.GetString() is { } alias && aliases.ContainsKey(alias))
                errorsByAlias[alias] = message;
            else
                otherErrors.Add(message);
        }

        if (otherErrors.Count > 0 || body.Data is null && errorsByAlias.Count == 0)
            throw new SitecoreApiException($"{action} failed: {(otherErrors.Count > 0 ? string.Join(" ", otherErrors) : "the response had no data")}");

        var settled = new Dictionary<string, ItemLookup>(StringComparer.OrdinalIgnoreCase);
        var unanswered = new List<string>();
        foreach (var (alias, path) in aliases)
        {
            if (errorsByAlias.TryGetValue(alias, out var error))
                settled[path] = new ItemLookup(null, error);
            else if (body.Data is null)
                unanswered.Add(path);
            else if (body.Data.TryGetValue(alias, out var item))
                settled[path] = new ItemLookup(item?.ItemId, null);
            else
                throw new SitecoreApiException($"{action}: the response left out '{path}'.");
        }
        return (settled, unanswered);
    }

    private sealed class GraphQlResponse
    {
        public Dictionary<string, GraphQlItem?>? Data { get; set; }
        public List<GraphQlError>? Errors { get; set; }
    }

    private sealed class GraphQlItem
    {
        public string? ItemId { get; set; }
    }

    private sealed class GraphQlError
    {
        public string? Message { get; set; }
        public List<JsonElement>? Path { get; set; }
    }
}
