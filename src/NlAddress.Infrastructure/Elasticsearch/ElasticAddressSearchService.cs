using System.Text.RegularExpressions;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Aggregations;
using Elastic.Clients.Elasticsearch.Core.Search;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Options;
using NlAddress.Core.Addresses;
using NlAddress.Core.Search;

namespace NlAddress.Infrastructure.Elasticsearch;

/// <summary>Address search on Elasticsearch: search-as-you-type, fuzzy matching, facets, highlighting and geo queries.</summary>
public sealed partial class ElasticAddressSearchService(ElasticsearchClient client, IOptions<ElasticsearchOptions> options)
    : IAddressSearchService
{
    public string Provider => "Elasticsearch";
    private string Alias => options.Value.IndexAlias;

    /// <summary>
    /// Free-text fields. Not 'neighbourhood': names like "Lange Elisabethstraat, Mariaplaats en omgeving" would make a
    /// street query return addresses on other streets, and the SQL fallback matches DisplayName only.
    /// </summary>
    internal static readonly Field[] TextFields =
    [
        "displayName", "displayName._2gram", "displayName._3gram", "street^2", "street.prefix", "city",
    ];

    [GeneratedRegex(@"^\s*([1-9][0-9]{3})\s*([A-Za-z]{0,2})\s*$")]
    private static partial Regex PartialPostcodeRegex();

    [GeneratedRegex(@"\b([1-9][0-9]{0,4})\b")]
    private static partial Regex HouseNumberRegex();

    /// <summary>Each token is fuzzy-expanded per field, so long inputs are capped to keep query cost bounded.</summary>
    internal const int MaxTokens = 8;

    /// <summary>No edits below 3 characters, 1 edit for 3-5, 2 from 6: short tokens would otherwise match almost anything.</summary>
    internal const string FuzzinessSetting = "AUTO:3,6";

    internal static string LimitTokens(string text) =>
        string.Join(' ', text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Take(MaxTokens));

    public async Task<AddressSearchResult> SearchAsync(AddressSearchQuery query, CancellationToken ct = default)
    {
        var request = BuildSearchRequest(Alias, query, options.Value.SearchTimeout);
        var response = await client.SearchAsync<AddressDocument>(request, ct);
        EnsureValid(response);

        return new AddressSearchResult
        {
            Total = response.HitsMetadata?.Total?.Match(t => t?.Value ?? 0, n => n) ?? response.Hits.Count,
            Hits = response.Hits.Select(ToHit).ToList(),
            Facets = new Dictionary<string, IReadOnlyList<FacetBucket>>
            {
                ["province"] = Buckets(response, "province"),
                ["municipality"] = Buckets(response, "municipality"),
                ["city"] = Buckets(response, "city"),
            },
            Provider = Provider,
            TookMs = response.Took,
        };
    }

    /// <summary>Builds the search request. Internal so unit tests can assert on the generated DSL.</summary>
    internal static SearchRequest BuildSearchRequest(string index, AddressSearchQuery query, TimeSpan? timeout = null)
    {
        var must = new List<Query>();
        var should = new List<Query>();
        var filter = new List<Query>();

        var text = query.Text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            var postcode = PartialPostcodeRegex().Match(text);
            if (postcode.Success)
            {
                // "3511", "3511 K", "3511kz" → prefix on the normalized postcode keyword.
                var value = (postcode.Groups[1].Value + postcode.Groups[2].Value).ToLowerInvariant();
                filter.Add(new PrefixQuery { Field = "postalCode", Value = value });
            }
            else
            {
                text = LimitTokens(text);
                must.Add(new MultiMatchQuery
                {
                    Query = text,
                    Type = TextQueryType.BoolPrefix,
                    Fields = TextFields,
                    Operator = Operator.And,
                    Fuzziness = new Fuzziness(FuzzinessSetting),
                });

                // "Damrak 1" → boost the exact house number instead of requiring it as a token prefix.
                var number = HouseNumberRegex().Match(text);
                if (number.Success)
                    should.Add(new TermQuery { Field = "houseNumber", Value = int.Parse(number.Value), Boost = 3 });
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Province)) filter.Add(new TermQuery { Field = "province", Value = query.Province });
        if (!string.IsNullOrWhiteSpace(query.Municipality)) filter.Add(new TermQuery { Field = "municipality.keyword", Value = query.Municipality });
        if (!string.IsNullOrWhiteSpace(query.City)) filter.Add(new TermQuery { Field = "city.keyword", Value = query.City });
        if (PostalCode.TryNormalize(query.PostalCode, out var pc)) filter.Add(new TermQuery { Field = "postalCode", Value = pc.ToLowerInvariant() });

        var pageSize = Math.Clamp(query.PageSize, 1, AddressSearchQuery.MaxPageSize);
        var from = (int)Math.Min((Math.Max((long)query.Page, 1) - 1) * pageSize, AddressSearchQuery.MaxResultWindow - pageSize);

        return new SearchRequest(index)
        {
            From = from,
            Size = pageSize,
            Timeout = timeout is { } t ? $"{(long)t.TotalMilliseconds}ms" : null,
            TrackTotalHits = new TrackHits(true),
            Query = new BoolQuery
            {
                Must = must.Count > 0 ? must : [new MatchAllQuery()],
                Should = should.Count > 0 ? should : null,
                Filter = filter.Count > 0 ? filter : null,
            },
            Sort =
            [
                new SortOptions { Score = new ScoreSort { Order = SortOrder.Desc } },
                new SortOptions { Field = new FieldSort { Field = "street.keyword", Order = SortOrder.Asc } },
                new SortOptions { Field = new FieldSort { Field = "houseNumber", Order = SortOrder.Asc } },
            ],
            Aggregations = new Dictionary<string, Aggregation>
            {
                ["province"] = new TermsAggregation { Field = "province", Size = 12 },
                ["municipality"] = new TermsAggregation { Field = "municipality.keyword", Size = 20 },
                ["city"] = new TermsAggregation { Field = "city.keyword", Size = 20 },
            },
            Highlight = new Highlight
            {
                PreTags = ["<mark>"],
                PostTags = ["</mark>"],
                Fields = new Dictionary<Field, HighlightField>
                {
                    ["displayName"] = new HighlightField { NumberOfFragments = 0 },
                },
            },
        };
    }

    public async Task<IReadOnlyList<Suggestion>> SuggestAsync(string prefix, int size = 8, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return [];

        // Source filtering returns only id + displayName, so deserialize into SuggestionDocument: AddressDocument's
        // required properties would make deserialization throw.
        var response = await client.SearchAsync<SuggestionDocument>(new SearchRequest(Alias)
        {
            Size = Math.Clamp(size, 1, 20),
            Timeout = $"{(long)options.Value.SearchTimeout.TotalMilliseconds}ms",
            Query = new MultiMatchQuery
            {
                Query = LimitTokens(prefix.Trim()),
                Type = TextQueryType.BoolPrefix,
                Fields = new Field[] { "displayName", "displayName._2gram", "displayName._3gram" },
                Operator = Operator.And,
            },
            Source = new SourceConfig(new SourceFilter { Includes = new Field[] { "id", "displayName" } }),
            Highlight = new Highlight
            {
                PreTags = ["<mark>"],
                PostTags = ["</mark>"],
                Fields = new Dictionary<Field, HighlightField>
                {
                    ["displayName"] = new HighlightField { NumberOfFragments = 0, HighlightQuery = BuildSuggestHighlightQuery(prefix) },
                },
            },
        }, ct);
        EnsureValid(response);

        return response.Hits
            .Where(h => h.Source is not null)
            .Select(h => new Suggestion(h.Source!.Id, h.Source.DisplayName, FirstHighlight(h)))
            .ToList();
    }

    /// <summary>
    /// bool_prefix sends the last (prefix) term to the hidden <c>displayName._index_prefix</c> field, so a highlighter on
    /// <c>displayName</c> finds nothing for input like "keizersg". Highlight with one case-insensitive wildcard per typed
    /// token instead: it marks exactly the words that matched, including the one being typed.
    /// </summary>
    internal static Query BuildSuggestHighlightQuery(string prefix) => new BoolQuery
    {
        Should = LimitTokens(prefix.Trim())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => (Query)new WildcardQuery
            {
                Field = "displayName",
                Value = EscapeWildcard(token) + "*",
                CaseInsensitive = true,
            })
            .ToList(),
    };

    private static string EscapeWildcard(string token) =>
        token.Replace(@"\", @"\\").Replace("*", @"\*").Replace("?", @"\?");

    public async Task<AddressSearchResult> NearbyAsync(NearbyQuery query, CancellationToken ct = default)
    {
        var radius = Math.Clamp(query.RadiusMeters, 10, NearbyQuery.MaxRadiusMeters);
        var location = GeoLocation.LatitudeLongitude(new LatLonGeoLocation { Lat = query.Latitude, Lon = query.Longitude });

        var response = await client.SearchAsync<AddressDocument>(new SearchRequest(Alias)
        {
            Size = Math.Clamp(query.Size, 1, AddressSearchQuery.MaxPageSize),
            Timeout = $"{(long)options.Value.SearchTimeout.TotalMilliseconds}ms",
            TrackTotalHits = new TrackHits(true),
            Query = new BoolQuery
            {
                Filter = [new GeoDistanceQuery { Field = "location", Location = location, Distance = $"{radius}m" }],
            },
            Sort =
            [
                new SortOptions { GeoDistance = new GeoDistanceSort
                {
                    Field = "location",
                    Location = [location],
                    Order = SortOrder.Asc,
                    Unit = DistanceUnit.Meters,
                } },
            ],
        }, ct);
        EnsureValid(response);

        return new AddressSearchResult
        {
            Total = response.HitsMetadata?.Total?.Match(t => t?.Value ?? 0, n => n) ?? response.Hits.Count,
            Hits = response.Hits.Select(h => ToHit(h) with
            {
                DistanceMeters = h.Sort?.FirstOrDefault() is { } s && s.TryGetDouble(out var d) && d is { } m ? Math.Round(m, 1) : null,
            }).ToList(),
            Provider = Provider,
            TookMs = response.Took,
        };
    }

    private static AddressHit ToHit(Hit<AddressDocument> hit) =>
        new(hit.Source!.ToAddress(), hit.Score, FirstHighlight(hit));

    private static string? FirstHighlight<T>(Hit<T> hit) =>
        hit.Highlight?.TryGetValue("displayName", out var values) == true ? values.FirstOrDefault() : null;

    private static IReadOnlyList<FacetBucket> Buckets(SearchResponse<AddressDocument> response, string name) =>
        response.Aggregations?.GetStringTerms(name)?.Buckets
            .Select(b => new FacetBucket(b.Key.ToString(), b.DocCount))
            .ToList() ?? [];

    private static void EnsureValid<T>(SearchResponse<T> response)
    {
        if (!response.IsValidResponse)
            throw new InvalidOperationException($"Elasticsearch search failed: {response.ElasticsearchServerError?.Error?.Type ?? "no response"} {response.ElasticsearchServerError?.Error?.Reason}");
    }
}

/// <summary>The filtered _source of a suggestion hit (id + displayName only).</summary>
internal sealed record SuggestionDocument(string Id, string DisplayName);
