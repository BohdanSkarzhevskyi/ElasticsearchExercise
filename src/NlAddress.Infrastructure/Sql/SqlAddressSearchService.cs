using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using NlAddress.Core.Addresses;
using NlAddress.Core.Search;

namespace NlAddress.Infrastructure.Sql;

/// <summary>
/// Fallback search on Azure SQL, used when no Elasticsearch cluster is configured (e.g. the Azure demo environment).
/// Deliberately simple: token AND-matching with LIKE, GROUP BY facets and geography distance.
/// </summary>
public sealed partial class SqlAddressSearchService(SqlConnectionFactory db) : IAddressSearchService
{
    public string Provider => "AzureSql";

    [GeneratedRegex(@"^\s*([1-9][0-9]{3})\s*([A-Za-z]{0,2})\s*$")]
    private static partial Regex PartialPostcodeRegex();

    public async Task<AddressSearchResult> SearchAsync(AddressSearchQuery query, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (where, parameters) = BuildWhere(query);
        var pageSize = Math.Clamp(query.PageSize, 1, AddressSearchQuery.MaxPageSize);
        parameters.Add("offset", (int)Math.Min(query.From, AddressSearchQuery.MaxResultWindow - pageSize));
        parameters.Add("pageSize", pageSize);

        // Two statements instead of five: the LIKE '%token%' predicates cannot use an index, so every extra
        // statement is another scan. GROUPING SETS computes the total and all three facets in one pass.
        var sql = $"""
            SELECT {SqlAddressRepository.AddressColumns}
            FROM dbo.Addresses {where}
            ORDER BY Street, HouseNumber, HouseLetter, HouseNumberAddition
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;

            SELECT Province, Municipality, City,
                   GROUPING_ID(Province, Municipality, City) AS GroupingId,
                   COUNT_BIG(*) AS Count
            FROM dbo.Addresses {where}
            GROUP BY GROUPING SETS ((Province), (Municipality), (City), ());
            """;

        var (hits, groups) = await db.RunAsync(async (connection, token) =>
        {
            await using var grid = await connection.QueryMultipleAsync(new CommandDefinition(sql, parameters, cancellationToken: token));
            var page = (await grid.ReadAsync<Address>()).Select(a => new AddressHit(a, null, null)).ToList();
            var rows = (await grid.ReadAsync<FacetRow>()).AsList();
            return (page, rows);
        }, ct);

        var (total, facets) = ToFacets(groups);
        return new AddressSearchResult
        {
            Total = total,
            Hits = hits,
            Facets = facets,
            Provider = Provider,
            TookMs = sw.ElapsedMilliseconds,
        };
    }

    /// <summary>Splits GROUPING SETS rows into the total and per-field facets (top N by count, like the ES terms aggs).</summary>
    internal static (long Total, Dictionary<string, IReadOnlyList<FacetBucket>> Facets) ToFacets(IReadOnlyList<FacetRow> rows)
    {
        // GROUPING_ID(Province, Municipality, City): bit set = column aggregated away.
        // (Province) → 0b011 = 3, (Municipality) → 0b101 = 5, (City) → 0b110 = 6, () → 0b111 = 7.
        static IReadOnlyList<FacetBucket> Top(IEnumerable<FacetRow> source, Func<FacetRow, string?> value, int n) =>
            source.Where(r => value(r) is not null)
                .OrderByDescending(r => r.Count).ThenBy(r => value(r), StringComparer.Ordinal)
                .Take(n)
                .Select(r => new FacetBucket(value(r)!, r.Count))
                .ToList();

        var total = rows.FirstOrDefault(r => r.GroupingId == 7)?.Count ?? 0;
        return (total, new Dictionary<string, IReadOnlyList<FacetBucket>>
        {
            ["province"] = Top(rows.Where(r => r.GroupingId == 3), r => r.Province, 12),
            ["municipality"] = Top(rows.Where(r => r.GroupingId == 5), r => r.Municipality, 20),
            ["city"] = Top(rows.Where(r => r.GroupingId == 6), r => r.City, 20),
        });
    }

    internal sealed record FacetRow
    {
        public string? Province { get; init; }
        public string? Municipality { get; init; }
        public string? City { get; init; }
        public int GroupingId { get; init; }
        public long Count { get; init; }
    }

    public async Task<IReadOnlyList<Suggestion>> SuggestAsync(string prefix, int size = 8, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return [];
        var (where, parameters) = BuildWhere(new AddressSearchQuery { Text = prefix });
        parameters.Add("size", Math.Clamp(size, 1, 20));

        var rows = await db.RunAsync((connection, token) => connection.QueryAsync<(string Id, string DisplayName)>(new CommandDefinition(
            $"SELECT TOP (@size) Id, DisplayName FROM dbo.Addresses {where} ORDER BY DisplayName",
            parameters, cancellationToken: token)), ct);
        return rows.Select(r => new Suggestion(r.Id, r.DisplayName, null)).ToList();
    }

    public async Task<AddressSearchResult> NearbyAsync(NearbyQuery query, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var radius = Math.Clamp(query.RadiusMeters, 10, NearbyQuery.MaxRadiusMeters);

        // Bounding box first (cheap, sargable), then exact geodesic distance with the geography type.
        var latDelta = radius / 111_320d;
        var lonDelta = radius / (111_320d * Math.Cos(query.Latitude * Math.PI / 180));

        var rows = await db.RunAsync((connection, token) => connection.QueryAsync<NearbyRow>(new CommandDefinition(
            $"""
            DECLARE @origin geography = geography::Point(@lat, @lon, 4326);
            SELECT TOP (@size) *
            FROM (
                SELECT {SqlAddressRepository.AddressColumns},
                       geography::Point(Latitude, Longitude, 4326).STDistance(@origin) AS DistanceMeters
                FROM dbo.Addresses
                WHERE Latitude BETWEEN @minLat AND @maxLat
                  AND Longitude BETWEEN @minLon AND @maxLon
            ) d
            WHERE d.DistanceMeters <= @radius
            ORDER BY d.DistanceMeters
            """,
            new
            {
                lat = query.Latitude, lon = query.Longitude, radius,
                size = Math.Clamp(query.Size, 1, AddressSearchQuery.MaxPageSize),
                minLat = query.Latitude - latDelta, maxLat = query.Latitude + latDelta,
                minLon = query.Longitude - lonDelta, maxLon = query.Longitude + lonDelta,
            }, cancellationToken: token)), ct);

        var hits = rows.Select(r => new AddressHit(r.ToAddress(), null, null, Math.Round(r.DistanceMeters, 1))).ToList();
        return new AddressSearchResult { Total = hits.Count, Hits = hits, Provider = Provider, TookMs = sw.ElapsedMilliseconds };
    }

    internal static (string Where, DynamicParameters Parameters) BuildWhere(AddressSearchQuery query)
    {
        var clauses = new List<string>();
        var p = new DynamicParameters();

        var text = query.Text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            var postcode = PartialPostcodeRegex().Match(text);
            if (postcode.Success)
            {
                clauses.Add("PostalCode LIKE @postcodePrefix");
                p.Add("postcodePrefix", (postcode.Groups[1].Value + postcode.Groups[2].Value).ToUpperInvariant() + "%");
            }
            else
            {
                var tokens = text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Take(6).ToArray();
                for (var i = 0; i < tokens.Length; i++)
                {
                    clauses.Add($"DisplayName LIKE @t{i} ESCAPE '\\'");
                    p.Add($"t{i}", "%" + EscapeLike(tokens[i]) + "%");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Province)) { clauses.Add("Province = @province"); p.Add("province", query.Province); }
        if (!string.IsNullOrWhiteSpace(query.Municipality)) { clauses.Add("Municipality = @municipality"); p.Add("municipality", query.Municipality); }
        if (!string.IsNullOrWhiteSpace(query.City)) { clauses.Add("City = @city"); p.Add("city", query.City); }
        if (PostalCode.TryNormalize(query.PostalCode, out var pc)) { clauses.Add("PostalCode = @postalCode"); p.Add("postalCode", pc); }

        return (clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses), p);
    }

    internal static string EscapeLike(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '%' or '_' or '[' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private sealed record NearbyRow
    {
        public string Id { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string Street { get; init; } = "";
        public int HouseNumber { get; init; }
        public string? HouseLetter { get; init; }
        public string? HouseNumberAddition { get; init; }
        public string PostalCode { get; init; } = "";
        public string City { get; init; } = "";
        public string Municipality { get; init; } = "";
        public string? MunicipalityCode { get; init; }
        public string Province { get; init; } = "";
        public string? ProvinceCode { get; init; }
        public string? Neighbourhood { get; init; }
        public string? District { get; init; }
        public string? AddressableObjectId { get; init; }
        public double? Latitude { get; init; }
        public double? Longitude { get; init; }
        public double DistanceMeters { get; init; }

        public Address ToAddress() => new()
        {
            Id = Id, DisplayName = DisplayName, Street = Street, HouseNumber = HouseNumber, HouseLetter = HouseLetter,
            HouseNumberAddition = HouseNumberAddition, PostalCode = PostalCode, City = City, Municipality = Municipality,
            MunicipalityCode = MunicipalityCode, Province = Province, ProvinceCode = ProvinceCode,
            Neighbourhood = Neighbourhood, District = District, AddressableObjectId = AddressableObjectId,
            Latitude = Latitude, Longitude = Longitude,
        };
    }
}
