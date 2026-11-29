namespace Twig.Server.Tests;

public sealed class NativeBenchReplyDeadlineTests
{
    [Xunit.Theory]
    [Xunit.InlineData("deadline")]
    [Xunit.InlineData("owner")]
    [Xunit.InlineData("request")]
    public async Task PendingSuccessfulFrameCancelsWithoutWritingASecondFrame(string stop)
    {
        var clock = new ManualDeadline();
        using var owner = new CancellationTokenSource();
        using var request = new CancellationTokenSource();
        using var pipe = new PendingFrame();
        var expiresAt = clock.GetUtcNow().AddSeconds(1);

        var sending = OwnerNativeBenchEndpoint.WriteSuccessfulReplyAsync(pipe, "{\"outcome\":\"current\"}",
            expiresAt, owner.Token, request.Token, clock);
        await pipe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        switch (stop)
        {
            case "deadline": clock.Expire(); break;
            case "owner": owner.Cancel(); break;
            case "request": request.Cancel(); break;
        }

        await Xunit.Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
        Xunit.Assert.Equal(1, pipe.WriteCount);
        Xunit.Assert.Equal(new byte[] { (byte)FrameKind.NativeBenchReadReply }, pipe.ToArray());
    }

    private sealed class PendingFrame : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int WriteCount { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            WriteByte(buffer.Span[0]);
            Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ManualDeadline : TimeProvider
    {
        private readonly DateTimeOffset initial = DateTimeOffset.UtcNow;
        private ManualTimer? timer;
        private DateTimeOffset? expired;

        public override DateTimeOffset GetUtcNow() => expired ?? initial;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Xunit.Assert.Equal(TimeSpan.FromSeconds(1), dueTime);
            Xunit.Assert.Equal(Timeout.InfiniteTimeSpan, period);
            return timer = new(callback, state);
        }

        internal void Expire()
        {
            expired = initial.AddSeconds(1);
            Xunit.Assert.IsType<ManualTimer>(timer).Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
