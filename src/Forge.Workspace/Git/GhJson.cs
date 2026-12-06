using System.Text.Json.Serialization;

namespace Forge.Workspace;

// Wire shapes of the gh output the one-shot surface reads as JSON. They are deliberately loose: every member is nullable
// or defaulted, unknown members are ignored, and enum-like values stay strings so an unfamiliar one can never fail the
// whole document (GhParsers maps them with an Unknown fallback).

internal sealed class GhPullRequestDto
{
    public int? Number { get; set; }

    public string? Url { get; set; }

    public string? State { get; set; }

    public string? Title { get; set; }

    public string? Body { get; set; }

    public string? HeadRefName { get; set; }

    public string? BaseRefName { get; set; }

    public string? HeadRefOid { get; set; }

    public bool? IsDraft { get; set; }

    public bool? IsCrossRepository { get; set; }
}

internal sealed class GhCheckDto
{
    public string? Name { get; set; }

    public string? State { get; set; }

    public string? Bucket { get; set; }

    public string? Link { get; set; }

    public string? Workflow { get; set; }

    public string? Description { get; set; }
}

/// <summary>
/// Source-generated metadata for every gh JSON shape; reflection-based serialization is unavailable under Native AOT.
/// Member names match case-insensitively and unknown members are skipped.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip)]
[JsonSerializable(typeof(GhPullRequestDto))]
[JsonSerializable(typeof(List<GhCheckDto?>))]
internal sealed partial class GhJsonContext : JsonSerializerContext;
