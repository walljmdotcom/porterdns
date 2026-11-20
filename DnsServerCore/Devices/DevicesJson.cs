#nullable enable

using System.Text.Json.Serialization;

namespace DnsServerCore.Devices;

/// <summary>The files the device and vendor registries keep in the config folder. These aren't API models.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never
)]
[JsonSerializable(typeof(DeviceFile))]
[JsonSerializable(typeof(VendorRegistryState))]
internal sealed partial class DevicesJson : JsonSerializerContext;
