using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hangar.Providers.Scoop;

public sealed class ScoopManifestDocument
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("homepage")]
    public string? Homepage { get; set; }

    [JsonPropertyName("license")]
    public JsonElement? License { get; set; }

    [JsonPropertyName("url")]
    public JsonElement? Url { get; set; }

    [JsonPropertyName("hash")]
    public JsonElement? Hash { get; set; }

    [JsonPropertyName("extract_dir")]
    public JsonElement? ExtractDir { get; set; }

    [JsonPropertyName("bin")]
    public JsonElement? Bin { get; set; }

    [JsonPropertyName("persist")]
    public JsonElement? Persist { get; set; }

    [JsonPropertyName("shortcuts")]
    public JsonElement? Shortcuts { get; set; }

    [JsonPropertyName("architecture")]
    public ScoopArchitectureBlock? Architecture { get; set; }

    [JsonPropertyName("innosetup")]
    public bool? InnoSetup { get; set; }

    [JsonPropertyName("installer")]
    public JsonElement? Installer { get; set; }

    [JsonPropertyName("pre_install")]
    public JsonElement? PreInstall { get; set; }

    [JsonPropertyName("post_install")]
    public JsonElement? PostInstall { get; set; }
}

public sealed class ScoopArchitectureBlock
{
    [JsonPropertyName("64bit")]
    public ScoopArchitectureVariant? X64 { get; set; }

    [JsonPropertyName("arm64")]
    public ScoopArchitectureVariant? Arm64 { get; set; }

    [JsonPropertyName("32bit")]
    public ScoopArchitectureVariant? X86 { get; set; }
}

public sealed class ScoopArchitectureVariant
{
    [JsonPropertyName("url")]
    public JsonElement? Url { get; set; }

    [JsonPropertyName("hash")]
    public JsonElement? Hash { get; set; }

    [JsonPropertyName("extract_dir")]
    public JsonElement? ExtractDir { get; set; }

    [JsonPropertyName("bin")]
    public JsonElement? Bin { get; set; }

    [JsonPropertyName("shortcuts")]
    public JsonElement? Shortcuts { get; set; }

    [JsonPropertyName("installer")]
    public JsonElement? Installer { get; set; }

    [JsonPropertyName("pre_install")]
    public JsonElement? PreInstall { get; set; }

    [JsonPropertyName("post_install")]
    public JsonElement? PostInstall { get; set; }
}

public sealed class ScoopInstallInfoDocument
{
    [JsonPropertyName("bucket")]
    public string? Bucket { get; set; }

    [JsonPropertyName("architecture")]
    public string? Architecture { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("hold")]
    public bool? Hold { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ScoopManifestDocument))]
[JsonSerializable(typeof(ScoopInstallInfoDocument))]
public sealed partial class ScoopJsonContext : JsonSerializerContext;
