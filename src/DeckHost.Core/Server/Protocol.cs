using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeckHost.Core.Server;

/// <summary>Wire protocol v1 (SPEC §1). All frames are JSON text with a "type" field.</summary>
public static class Protocol
{
    public const int Version = 1;

    /// <summary>Custom WebSocket close codes (4000-4999 are application-defined).</summary>
    public static class Close
    {
        public const int BadFrame = 4400;
        public const int AuthFailed = 4401;
        public const int Revoked = 4403;
        public const int AuthTimeout = 4408;
        public const int Replaced = 4409;
        public const int PairingDone = 4410;
        public const int ServerStopping = 4503;
    }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

internal sealed record ClientFrame
{
    public string? Type { get; init; }
    public int? V { get; init; }
    // auth
    public string? DeviceId { get; init; }
    public string? Token { get; init; }
    // pair
    public string? Pin { get; init; }
    public string? Name { get; init; }
    // action
    public string? ActionId { get; init; }
    public string? Id { get; init; }
    public double? T { get; init; }
    public string? ConfirmNonce { get; init; }
    public JsonElement? Args { get; init; }
    // query
    public string[]? ActionIds { get; init; }
}
