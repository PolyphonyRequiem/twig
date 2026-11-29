using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using Twig.Server.Definitions;
using Membership = Twig.Server.Definitions.BenchMembership;

namespace Twig.Server;

internal static class OwnerNativeBenchEndpoint
{
    internal static async Task ServeAsync(Stream client, string json, NativeBenchConsumer? consumer, CancellationToken ct)
    {
        var (reply, expiry) = OperatingSystem.IsWindows() && client is NamedPipeServerStream pipe && consumer is not null
            ? await ReadAsync(pipe, json, consumer, ct) : (Refuse("denied"), default);
        var response = JsonSerializer.Serialize(reply, NativeBenchReadJson.Default.NativeBenchReadReply);
        if (reply.Capture is not null)
        {
            if (consumer is not null && consumer.MayPublish(expiry))
            {
                await WriteSuccessfulReplyAsync(client, response, expiry, consumer.Stopping, ct, TimeProvider.System);
                return;
            }
            response = JsonSerializer.Serialize(Refuse("denied"), NativeBenchReadJson.Default.NativeBenchReadReply);
        }
        ct.ThrowIfCancellationRequested();
        await CommandProtocol.WriteAsync(client, FrameKind.NativeBenchReadReply, response, ct);
    }

    internal static async Task WriteSuccessfulReplyAsync(Stream client, string response, DateTimeOffset expiresAt,
        CancellationToken stopping, CancellationToken request, TimeProvider clock)
    {
        var remaining = expiresAt - clock.GetUtcNow();
        using var deadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(request, stopping, deadline.Token);
        write.Token.ThrowIfCancellationRequested();
        // A canceled write may already have emitted bytes. The listener closes the pipe; never write a replacement frame.
        await CommandProtocol.WriteAsync(client, FrameKind.NativeBenchReadReply, response, write.Token);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<(NativeBenchReadReply Reply, DateTimeOffset ExpiresAt)> ReadAsync(NamedPipeServerStream pipe, string json,
        NativeBenchConsumer consumer, CancellationToken ct)
    {
        static (NativeBenchReadReply, DateTimeOffset) Deny(string outcome) => (Refuse(outcome), default);
        using var identity = Identify(pipe);
        if (identity is null) return Deny("denied");
        NativeBenchReadRequest? request;
        try { request = JsonSerializer.Deserialize(json, NativeBenchReadJson.Default.NativeBenchReadRequest); }
        catch (JsonException) { return Deny("invalid-request"); }
        if (request is not { Version: > 0, Bearer: { } bearer, Origin: { Length: <= 2048 } originText }
            || request.Authority == Guid.Empty || request.Bench == Guid.Empty || request.Actor == Guid.Empty
            || !NativeBenchReadWire.IsLowerHex(bearer, 64)
            || !Uri.TryCreate(originText, UriKind.Absolute, out var origin)
            || request.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
            return Deny("invalid-request");
        if (request.Version != NativeBenchReadWire.Version) return Deny("unsupported-version");

        var credential = new BenchIssuerRequestCredential(request.Actor, request.Authority, origin, bearer, request.ExpiresAt);
        var result = await consumer.ResolveAsync(new WindowsPrincipal(identity), credential, new(request.Authority, request.Bench), ct);
        if (result is Membership.Refused refused) return Deny(refused.Reason switch
        {
            BenchFailure.InvalidRequest => "invalid-request",
            BenchFailure.Denied => "denied",
            BenchFailure.NotFound => "not-found",
            BenchFailure.Changed => "changed",
            BenchFailure.Unavailable or BenchFailure.Incomplete or BenchFailure.Unresolved or BenchFailure.Ambiguous => "unavailable",
            _ => throw new InvalidDataException("Unrecognized native Bench read outcome.")
        });
        if (result is not Membership.Current current)
            return Deny("unavailable");
        var keys = current.Members;
        if (keys.Length > NativeBenchReadWire.MaximumItems || keys.Any(key =>
                key.Provider?.Value != "twig" || key.ResourceScope != consumer.ResourceScope || key.NativeId is null))
            return Deny("unavailable");
        return (new(NativeBenchReadWire.Version, "current", new(request.Authority, request.Bench,
            current.Revision, consumer.ResourceScope, [.. keys.Select(key => key.NativeId!)])), request.ExpiresAt);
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
