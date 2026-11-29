using System.IO.Pipes;
using System.Security.Principal;
using Shouldly;
using Twig.Core;
using Twig.Infrastructure.Services;
using Xunit;

namespace Twig.Server.Tests;

public sealed class ExplicitItemReadTests
{
    [Theory]
    [InlineData("""{"version":1,"operation":"prepare"}""", "invalid-request")]
    [InlineData("""{"version":2,"operation":"prepare","connection":"{connection}","id":"42"}""", "unsupported-version")]
    [InlineData("""{"version":1,"operation":"prepare","connection":"{connection}","id":"42","fields":{"Title":{"kind":"integer","value":"1","dataType":null}}}""", "invalid-request")]
    [InlineData("""{"version":1,"operation":"observe","connection":"{connection}","id":"42","handle":"{connection}","bench":"ambient"}""", "invalid-request")]
    public async Task MalformedFieldEditIsRefusedOnTypedOwnerPipe(string request, string outcome)
    {
        await using var fixture = new ReadFixture((_, _, _) => throw new ShouldAssertException("Unexpected item read."));
        var (kind, response) = await fixture.SendFrame(FrameKind.FieldEdit,
            request.Replace("{connection}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal));
        kind.ShouldBe(FrameKind.FieldEditReply);
        using var json = System.Text.Json.JsonDocument.Parse(response);
        json.RootElement.GetProperty("outcome").GetString().ShouldBe(outcome);
    }

    [Fact]
    public async Task OwnerReadsOnlyTheRequestedConnectionAndItemWithoutABench()
    {
        var connection = Guid.NewGuid();
        var calls = 0;
        await using var fixture = new ReadFixture((target, id, _) =>
        {
            calls++;
            var key = ItemKey.Remote(new("twig"), "fixture", "42");
            return Task.FromResult(target != connection ? Result<WorkItem>.Fail(ErrorCode.PolicyViolation, "denied")
                : id != "42" ? Result<WorkItem>.Fail(ErrorCode.NotFound, "missing")
                : Result<WorkItem>.Ok(new(key, "Fixture", FieldValues.Empty.Set("Twig.Title", FieldValue.String("private title")),
                    new(key, "revision"))));
        });

        var found = await fixture.Send($$"""{"version":1,"connection":"{{connection:D}}","id":"42"}""");
        found.Outcome.ShouldBe("found");
        found.Item.ShouldNotBeNull().Fields["Twig.Title"].Value.GetString().ShouldBe("private title");
        calls.ShouldBe(1);

        var denied = await fixture.Send($$"""{"version":1,"connection":"{{Guid.NewGuid():D}}","id":"42"}""");
        denied.Outcome.ShouldBe("denied");
        denied.Item.ShouldBeNull();

        var missing = await fixture.Send($$"""{"version":1,"connection":"{{connection:D}}","id":"43"}""");
        missing.Outcome.ShouldBe("not-found");
        missing.Item.ShouldBeNull();
    }

    [Theory]
    [InlineData("{", "invalid-request")]
    [InlineData("null", "invalid-request")]
    [InlineData("""{"version":0,"connection":"{connection}","id":"42"}""", "invalid-request")]
    [InlineData("""{"version":2,"connection":"{connection}","id":"42"}""", "unsupported-version")]
    [InlineData("""{"version":1,"connection":"00000000-0000-0000-0000-000000000000","id":"42"}""", "invalid-request")]
    [InlineData("""{"version":1,"connection":"{connection}","id":null}""", "invalid-request")]
    [InlineData("""{"version":1,"connection":"{connection}","id":" 42"}""", "invalid-request")]
    [InlineData("""{"version":1,"connection":"{connection}","id":"42","id":"43"}""", "invalid-request")]
    [InlineData("""{"version":1,"connection":"{connection}","id":"42","bench":"ambient"}""", "invalid-request")]
    public async Task InvalidMessagesNeverReachTheReadCapability(string json, string outcome)
    {
        await using var fixture = new ReadFixture((_, _, _) => throw new ShouldAssertException("Unexpected item read."));
        var refused = await fixture.Send(json.Replace("{connection}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal));
        refused.Outcome.ShouldBe(outcome);
        refused.Item.ShouldBeNull();
    }

    private sealed class ReadFixture : IAsyncDisposable
    {
        private readonly string name = $"twig-test-read-{Guid.NewGuid():N}";
        private readonly Guid boot = Guid.NewGuid();
        private readonly CommandListener listener;

        internal ReadFixture(Func<Guid, string, CancellationToken, Task<Result<WorkItem>>> read)
        {
            var home = Path.Combine(Path.GetTempPath(), name);
            var endpoint = new OwnerCommandEndpoint(boot, home, new UserBenchStore(Path.Combine(home, "benches.db")),
                itemReader: read);
            listener = new(name, endpoint.ServeAsync, default);
        }

        internal async Task<ItemReadReply> Send(string json)
        {
            var (kind, response) = await SendFrame(FrameKind.ItemRead, json);
            kind.ShouldBe(FrameKind.ItemReadReply);
            return ItemReadWire.DecodeReply(response);
        }

        internal async Task<(FrameKind, string)> SendFrame(FrameKind kind, string json)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(timeout.Token);
            await CommandProtocol.WriteAsync(pipe, FrameKind.Negotiate, "local-execution-v2", timeout.Token);
            (await CommandProtocol.ReadAsync(pipe, timeout.Token)).ShouldBe((FrameKind.Negotiate, $"local-execution-v2/{boot:D}"));
            await CommandProtocol.WriteAsync(pipe, kind, json, timeout.Token);
            return await CommandProtocol.ReadAsync(pipe, timeout.Token);
        }

        public ValueTask DisposeAsync() => listener.DisposeAsync();
    }
}
