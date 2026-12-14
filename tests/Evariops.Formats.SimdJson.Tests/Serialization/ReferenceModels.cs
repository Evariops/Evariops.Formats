using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

// Typed models of the reference files (twitter, citm_catalog, canada) and of the record of D. Lemire's compressed-NDJSON
// demo. Shared with the benchmarks (linked into bench/Evariops.Formats.SimdJson.Benchmarks).

// ---------------------------------------------------------------- twitter.json: 8 classes, 65 properties read

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class TwitterRoot
{
    public List<Tweet>? Statuses { get; set; }
    public SearchMetadata? SearchMetadata { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class SearchMetadata
{
    public double CompletedIn { get; set; }
    public long MaxId { get; set; }
    public string? MaxIdStr { get; set; }
    public string? NextResults { get; set; }
    public string? Query { get; set; }
    public string? RefreshUrl { get; set; }
    public int Count { get; set; }
    public long SinceId { get; set; }
    public string? SinceIdStr { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class Tweet
{
    public string? CreatedAt { get; set; }
    public long Id { get; set; }
    public string? IdStr { get; set; }
    public string? Text { get; set; }
    public string? Source { get; set; }
    public bool Truncated { get; set; }
    public long? InReplyToStatusId { get; set; }
    public long? InReplyToUserId { get; set; }
    public string? InReplyToScreenName { get; set; }
    public TwitterUser? User { get; set; }
    public int RetweetCount { get; set; }
    public int FavoriteCount { get; set; }
    public Entities? Entities { get; set; }
    public bool Favorited { get; set; }
    public bool Retweeted { get; set; }
    public string? Lang { get; set; }
    public Tweet? RetweetedStatus { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class TwitterUser
{
    public long Id { get; set; }
    public string? IdStr { get; set; }
    public string? Name { get; set; }
    public string? ScreenName { get; set; }
    public string? Location { get; set; }
    public string? Description { get; set; }
    public string? Url { get; set; }
    public bool Protected { get; set; }
    public int FollowersCount { get; set; }
    public int FriendsCount { get; set; }
    public int ListedCount { get; set; }
    public string? CreatedAt { get; set; }
    public int FavouritesCount { get; set; }
    public int? UtcOffset { get; set; }
    public string? TimeZone { get; set; }
    public bool GeoEnabled { get; set; }
    public bool Verified { get; set; }
    public int StatusesCount { get; set; }
    public string? Lang { get; set; }
    public string? ProfileBackgroundColor { get; set; }
    public string? ProfileImageUrl { get; set; }
    public string? ProfileImageUrlHttps { get; set; }
    public bool DefaultProfile { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class Entities
{
    public List<Hashtag>? Hashtags { get; set; }
    public List<UrlEntity>? Urls { get; set; }
    public List<UserMention>? UserMentions { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class Hashtag
{
    public string? Text { get; set; }
    public List<int>? Indices { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class UrlEntity
{
    public string? Url { get; set; }
    public string? ExpandedUrl { get; set; }
    public string? DisplayUrl { get; set; }
    public List<int>? Indices { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class UserMention
{
    public string? ScreenName { get; set; }
    public string? Name { get; set; }
    public long Id { get; set; }
    public string? IdStr { get; set; }
    public List<int>? Indices { get; set; }
}

// ---------------------------------------------------------------- citm_catalog.json: dictionaries

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmCatalog
{
    public Dictionary<string, string>? AreaNames { get; set; }
    public Dictionary<string, string>? AudienceSubCategoryNames { get; set; }
    public Dictionary<string, string>? BlockNames { get; set; }
    public Dictionary<string, CitmEvent>? Events { get; set; }
    public List<CitmPerformance>? Performances { get; set; }
    public Dictionary<string, string>? SeatCategoryNames { get; set; }
    public Dictionary<string, string>? SubTopicNames { get; set; }
    public Dictionary<string, string>? SubjectNames { get; set; }
    public Dictionary<string, string>? TopicNames { get; set; }
    public Dictionary<string, List<long>>? TopicSubTopics { get; set; }
    public Dictionary<string, string>? VenueNames { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmEvent
{
    public string? Description { get; set; }
    public long Id { get; set; }
    public string? Logo { get; set; }
    public string? Name { get; set; }
    public List<long>? SubTopicIds { get; set; }
    public string? SubjectCode { get; set; }
    public string? Subtitle { get; set; }
    public List<long>? TopicIds { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmPerformance
{
    public long EventId { get; set; }
    public long Id { get; set; }
    public string? Logo { get; set; }
    public string? Name { get; set; }
    public List<CitmPrice>? Prices { get; set; }
    public List<CitmSeatCategory>? SeatCategories { get; set; }
    public string? SeatMapImage { get; set; }
    public long Start { get; set; }
    public string? VenueCode { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmPrice
{
    public long Amount { get; set; }
    public long AudienceSubCategoryId { get; set; }
    public long SeatCategoryId { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmSeatCategory
{
    public List<CitmArea>? Areas { get; set; }
    public long SeatCategoryId { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CitmArea
{
    public long AreaId { get; set; }
    public List<long>? BlockIds { get; set; }
}

// ---------------------------------------------------------------- canada.json: double[][][]

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class FeatureCollection
{
    public string? Type { get; set; }
    public List<Feature>? Features { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Feature
{
    public string? Type { get; set; }
    public Dictionary<string, string>? Properties { get; set; }
    public Geometry? Geometry { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Geometry
{
    public string? Type { get; set; }
    public double[][][]? Coordinates { get; set; }
}

// ---------------------------------------------------------------- D. Lemire's compressed-NDJSON demo: one record per line

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class DemoRecord
{
    public long Id { get; set; }
    public bool Active { get; set; }
    public DemoUser? User { get; set; }
    public long Score { get; set; }
    public string? Note { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class DemoUser
{
    public string? Name { get; set; }
    public List<string>? Tags { get; set; }
}
