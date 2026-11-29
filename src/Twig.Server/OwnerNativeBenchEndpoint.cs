using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using Twig.Core;
using Twig.Server.Definitions;

namespace Twig.Server;

internal static class OwnerNativeBenchEndpoint
{
    internal static async Task ServeAsync(Stream client, string json, NativeBenchConsumer? consumer, CancellationToken ct)
    {
        var reply = OperatingSystem.IsWindows() && client is NamedPipeServerStream pipe && consumer is not null
            ? await ReadAsync(pipe, json, consumer, ct) : Refuse("denied");
        await CommandProtocol.WriteAsync(client, FrameKind.NativeBenchReadReply,
            JsonSerializer.Serialize(reply, NativeBenchReadJson.Default.NativeBenchReadReply), ct);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<NativeBenchReadReply> ReadAsync(NamedPipeServerStream pipe, string json,
        NativeBenchConsumer consumer, CancellationToken ct)
    {
        using var identity = Identify(pipe);
        if (identity is null) return Refuse("denied");
        NativeBenchReadRequest? request;
        try { request = JsonSerializer.Deserialize(json, NativeBenchReadJson.Default.NativeBenchReadRequest); }
        catch (JsonException) { return Refuse("invalid-request"); }
        if (request is not { Version: > 0, Bearer: { } bearer, Origin: { Length: <= 2048 } originText }
            || request.Authority == Guid.Empty || request.Bench == Guid.Empty || request.Actor == Guid.Empty
            || !NativeBenchReadWire.IsLowerHex(bearer, 64)
            || !Uri.TryCreate(originText, UriKind.Absolute, out var origin)
            || request.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
            return Refuse("invalid-request");
        if (request.Version != NativeBenchReadWire.Version) return Refuse("unsupported-version");

        var credential = new BenchIssuerRequestCredential(request.Actor, request.Authority, origin, bearer, request.ExpiresAt);
        var result = await consumer.CaptureAsync(new WindowsPrincipal(identity), credential, new(request.Authority, request.Bench), [], ct);
        if (!result.IsSuccess) return Refuse(result.Error.Code switch
        {
            ErrorCode.InvalidInput => "invalid-request",
            ErrorCode.PolicyViolation => "denied",
            ErrorCode.NotFound => "not-found",
            ErrorCode.Conflict or ErrorCode.SchemaChanged or ErrorCode.DigestMismatch => "changed",
            ErrorCode.Unavailable or ErrorCode.StorageUnavailable or ErrorCode.Unsupported or ErrorCode.Partial or ErrorCode.Indeterminate => "unavailable",
            _ => throw new InvalidDataException("Unrecognized native Bench read outcome.")
        });
        var keys = result.Value.CandidateKeys;
        if (keys.Length > NativeBenchReadWire.MaximumItems || keys.Any(key =>
                key.Provider?.Value != "twig" || key.ResourceScope != consumer.ResourceScope || key.NativeId is null))
            return Refuse("unavailable");
        return new(NativeBenchReadWire.Version, "captured", new(request.Authority, request.Bench,
            result.Value.DefinitionRevision, consumer.ResourceScope, [.. keys.Select(key => key.NativeId!)]));
    }

    [SupportedOSPlatform("windows")]
    private static WindowsIdentity? Identify(NamedPipeServerStream pipe)
    {
        WindowsIdentity? requester = null;
        var completed = false;
        RequireNoImpersonation();
        try
        {
            pipe.RunAsClient(() => requester = WindowsIdentity.GetCurrent(ifImpersonating: true));
            completed = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or SecurityException)
        {
            return null;
        }
        finally
        {
            // A reversion failure cannot escape to an async continuation or a pooled worker.
            RequireNoImpersonation();
            if (!completed) requester?.Dispose();
        }
        return requester;
    }

    [SupportedOSPlatform("windows")]
    private static void RequireNoImpersonation()
    {
        try
        {
            using var current = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (current is null) return;
        }
        catch (Exception)
        {
            Environment.FailFast("The isolated Twig owner could not inspect the command thread token.");
        }
        Environment.FailFast("The isolated Twig owner could not prove that the command thread reverted its client token.");
    }

    private static NativeBenchReadReply Refuse(string outcome) => new(NativeBenchReadWire.Version, outcome, null);
}
