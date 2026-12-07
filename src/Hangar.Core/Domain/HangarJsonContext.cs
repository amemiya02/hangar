using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hangar.Core.Domain;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InstalledPackageRecord))]
[JsonSerializable(typeof(PackageVersionRecord))]
[JsonSerializable(typeof(PersistMappingRecord))]
[JsonSerializable(typeof(ShimRegistrationRecord))]
[JsonSerializable(typeof(ShortcutRegistrationRecord))]
[JsonSerializable(typeof(ETagCacheEntry))]
[JsonSerializable(typeof(AuditLogRecord))]
[JsonSerializable(typeof(ReleaseDescriptor))]
[JsonSerializable(typeof(ReleaseAsset))]
[JsonSerializable(typeof(PackageUpdateInfo))]
[JsonSerializable(typeof(PackageSearchResult))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<InstalledPackageRecord>))]
[JsonSerializable(typeof(List<PackageUpdateInfo>))]
[JsonSerializable(typeof(List<PackageSearchResult>))]
public sealed partial class HangarJsonContext : JsonSerializerContext;
