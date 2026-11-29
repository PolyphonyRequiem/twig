using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Twig;

internal sealed class NativeBenchReadRequest(int version, Guid authority, Guid bench, Guid actor, string? origin,
    string? bearer, DateTimeOffset expiresAt)
{
    public int Version { get; } = version;
    public Guid Authority { get; } = authority;
    public Guid Bench { get; } = bench;
    public Guid Actor { get; } = actor;
    public string? Origin { get; } = origin;
    public string? Bearer { get; } = bearer;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

internal sealed record NativeBenchReadReply(int Version, string Outcome, NativeBenchReadCapture? Capture);
internal sealed record NativeBenchReadCapture(Guid Authority, Guid Bench, string Revision, string ResourceScope, string[] Items);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NativeBenchReadRequest))]
[JsonSerializable(typeof(NativeBenchReadReply))]
internal sealed partial class NativeBenchReadJson : JsonSerializerContext;

internal static class NativeBenchReadWire
{
    internal const int Version = 1;
    internal const int MaximumItems = 4096;

    internal static async Task<NativeBenchReadReply> ReadAsync(Stream verifiedOwnerPipe, NativeBenchReadRequest request,
        CancellationToken ct)
    {
        await CommandProtocol.WriteAsync(verifiedOwnerPipe, FrameKind.NativeBenchRead,
            JsonSerializer.Serialize(request, NativeBenchReadJson.Default.NativeBenchReadRequest), ct);
        var (kind, json) = await CommandProtocol.ReadAsync(verifiedOwnerPipe, ct, 128 * 1024);
        if (kind != FrameKind.NativeBenchReadReply) throw new InvalidDataException("Unexpected native Bench read reply.");
        var reply = DecodeReply(json);
        if (reply.Capture is { } capture && (capture.Authority != request.Authority || capture.Bench != request.Bench))
            throw new InvalidDataException("The read reply did not identify the requested Bench.");
        return reply;
    }

    internal static NativeBenchReadReply DecodeReply(string json)
    {
        var reply = JsonSerializer.Deserialize(json, NativeBenchReadJson.Default.NativeBenchReadReply);
        if (reply is not { Version: Version } || !(reply.Outcome switch
            {
                "captured" => reply.Capture is { } capture && capture.Authority != Guid.Empty && capture.Bench != Guid.Empty
                    && IsLowerHex(capture.Revision, 32) && ValidScope(capture.ResourceScope)
                    && capture.Items is { Length: <= MaximumItems }
                    && capture.Items.All(ValidId) && capture.Items.SequenceEqual(capture.Items.Distinct().Order(StringComparer.Ordinal)),
                "invalid-request" or "unsupported-version" or "denied" or "not-found" or "changed" or "unavailable"
                    => reply.Capture is null,
                _ => false,
            }))
            throw new InvalidDataException("Invalid native Bench read reply.");
        return reply;
    }

    internal static bool IsLowerHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool ValidScope(string? value) => value is not null && value.StartsWith("twig://", StringComparison.Ordinal)
        && Guid.TryParseExact(value.AsSpan("twig://".Length), "D", out var scope) && scope != Guid.Empty && value == $"twig://{scope:D}";

    private static bool ValidId(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && id > 0 && value == id.ToString(CultureInfo.InvariantCulture);
}
