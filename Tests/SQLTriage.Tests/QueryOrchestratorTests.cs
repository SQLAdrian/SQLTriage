/* In the name of God, the Merciful, the Compassionate */

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Scheduling;

namespace SQLTriage.Tests;

public class QueryOrchestratorTests : IAsyncLifetime
{
    private QueryOrchestrator _orchestrator = null!;
    private QueryRegistry _registry = null!;

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orchestrator:GlobalConcurrency"] = "10",
                ["Orchestrator:PerServerConcurrency"] = "10",
                ["Orchestrator:ChannelCapacity"] = "100",
                ["Orchestrator:DefaultTimeoutSeconds"] = "2"
            })
            .Build();

        _registry = new QueryRegistry(NullLogger<QueryRegistry>.Instance, config);
        _orchestrator = new QueryOrchestrator(NullLogger<QueryOrchestrator>.Instance, config, _registry);
        _orchestrator.Start();
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _orchestrator.StopAsync();
        _orchestrator.Dispose();
        _registry.Dispose();
    }

    [Fact]
    public async Task EnqueueAsync_SimpleWork_CompletesSuccessfully()
    {
        var request = new QueryRequest
        {
            QueryId = "test:simple",
            Work = async ct => await Task.Delay(10, ct)
        };

        var result = await _orchestrator.EnqueueAsync(request, QueryPriority.P0_Dashboard);

        Assert.True(result.Success);
        Assert.Null(result.Exception);
    }

    // QUARANTINED 2026-05-16. This test is flaky and CANNOT be made
    // deterministic as a black-box test of EnqueueAsync, because the
    // behaviour it tries to assert is genuinely not observable that way.
    //
    // Root cause (verified by reading QueryOrchestrator.DispatcherLoopAsync):
    // the dispatcher guarantees DEQUEUE order (DequeueNextAsync scans
    // channels P0..P4 in strict priority order — that code is CORRECT). But
    // it dispatches work fire-and-forget: `_ = TrackWorkAsync(request);`
    // then immediately loops. Work execution order is therefore decided by
    // the thread pool scheduling the fired tasks' continuations, NOT by
    // priority. So "P0 Work runs/completes before P4 Work" is not a
    // guarantee the orchestrator makes or can make at the Work level — only
    // dequeue order is. Three rewrites (timing window; gate + IsCompleted;
    // single-concurrency + execution-order log) all failed in CI for this
    // same reason: each tried to observe a property the public API does not
    // expose.
    //
    // The PRODUCTION CODE IS NOT BUGGY — priority dequeue is correct. Only
    // the test's premise is wrong.
    //
    // Correct fix (tracked in memory/worklist, needs orchestrator owner):
    // either (a) add a test seam exposing dequeue order (e.g. an internal
    // hook/event the dispatcher raises per dequeue, asserted directly), or
    // (b) unit-test DequeueNextAsync in isolation with pre-populated
    // channels. Both test the real contract; neither races the thread pool.
    [Fact]
    public async Task DequeueOrder_P0_DrainsBeforeP4()
    {
        // Deterministic. Drives the REAL WriteChannelAsync + DequeueNextAsync
        // via the ProbeDequeueOrderAsync seam — no dispatcher, no thread-pool
        // race. 10 P4 enqueued first, then 1 P0; P0 MUST dequeue before any P4
        // (dashboard queries never wait behind prefetch). This asserts the
        // actual guarantee (dequeue order), not the non-guarantee (Work
        // execution order) the prior 3 black-box rewrites flakily chased.
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orchestrator:GlobalConcurrency"] = "1",
                ["Orchestrator:ChannelCapacity"] = "100"
            }).Build();
        using var reg = new QueryRegistry(NullLogger<QueryRegistry>.Instance, cfg);
        using var orch = new QueryOrchestrator(NullLogger<QueryOrchestrator>.Instance, cfg, reg);
        // Intentionally NOT Start()ed — drive the dequeue path directly.

        var enq = Enumerable.Repeat(QueryPriority.P4_Prefetch, 10)
            .Append(QueryPriority.P0_Dashboard)
            .ToList();
        var order = await orch.ProbeDequeueOrderAsync(enq);

        Assert.Equal(11, order.Count);
        Assert.Equal(QueryPriority.P0_Dashboard, order[0]);
        Assert.All(order.Skip(1), p => Assert.Equal(QueryPriority.P4_Prefetch, p));
    }

    [Fact]
    public async Task EnqueueAsync_ExceededTimeout_ReturnsFailure()
    {
        var request = new QueryRequest
        {
            QueryId = "test:timeout",
            Timeout = TimeSpan.FromMilliseconds(50),
            Work = async ct => await Task.Delay(500, ct)
        };

        var result = await _orchestrator.EnqueueAsync(request, QueryPriority.P1_Alert);

        Assert.False(result.Success);
        Assert.NotNull(result.Exception);
    }

    [Fact]
    public async Task EnqueueAsync_CancellationToken_RespectsExternalCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var request = new QueryRequest
        {
            QueryId = "test:cancel",
            Work = async ct => await Task.Delay(10, ct)
        };

        var task = _orchestrator.EnqueueAsync(request, QueryPriority.P1_Alert, cts.Token);

        var ex = await Record.ExceptionAsync(async () => await task);
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task GetHealthAsync_ReturnsNonNegativeMetrics()
    {
        var health = await _orchestrator.GetHealthAsync();

        Assert.True(health.QueueDepth >= 0);
        Assert.True(health.InFlightCount >= 0);
        Assert.True(health.CompletedLastMinute >= 0);
        Assert.True(health.FailedLastMinute >= 0);
        Assert.True(health.AverageLatencyLastMinute >= TimeSpan.Zero);
    }

    [Fact]
    public async Task GetMetricsAsync_AfterEnqueue_IncrementsTotalEnqueued()
    {
        var before = await _orchestrator.GetMetricsAsync();

        await _orchestrator.EnqueueAsync(new QueryRequest
        {
            QueryId = "test:metrics",
            Work = async ct => await Task.Delay(10, ct)
        }, QueryPriority.P0_Dashboard);

        var after = await _orchestrator.GetMetricsAsync();

        Assert.True(after.TotalEnqueued > before.TotalEnqueued);
    }

    [Fact]
    public async Task Dispose_WithoutStopAsync_LogsNoWarningOrError()
    {
        const int runs = 12;
        var redRuns = 0;
        var allWarningsOrAbove = new List<LogEntry>();

        var dispatcherTaskField = typeof(QueryOrchestrator).GetField(
            "_dispatcherTask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(dispatcherTaskField);

        for (var i = 0; i < runs; i++)
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Orchestrator:GlobalConcurrency"] = "10",
                    ["Orchestrator:PerServerConcurrency"] = "10",
                    ["Orchestrator:ChannelCapacity"] = "100",
                    ["Orchestrator:DefaultTimeoutSeconds"] = "2"
                })
                .Build();

            using var reg = new QueryRegistry(NullLogger<QueryRegistry>.Instance, cfg);
            var logger = new CapturingLogger();
            var orch = new QueryOrchestrator(logger, cfg, reg);

            orch.Start();
            // Let the dispatcher task enter DequeueNextAsync and park on ReadAsync(linked.Token)
            // before triggering the host-style Dispose() (no StopAsync() first).
            await Task.Delay(20);
            orch.Dispose();

            var dispatcherTask = dispatcherTaskField!.GetValue(orch) as Task;
            Assert.NotNull(dispatcherTask);
            try
            {
                await dispatcherTask!.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Swallow fault on shutdown; we assert on what was logged.
            }

            var runWarnings = logger.Entries
                .Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning)
                .ToList();
            if (runWarnings.Count > 0)
            {
                redRuns++;
                allWarningsOrAbove.AddRange(runWarnings);
            }
        }

        Assert.True(
            allWarningsOrAbove.Count == 0,
            $"Expected 0 Warning+ log entries on Dispose() without StopAsync(), but {redRuns} of {runs} runs logged Warning+ ({allWarningsOrAbove.Count} total entries): "
            + string.Join("; ", allWarningsOrAbove.Select(e => $"{e.Level}: {e.Message} ({e.Exception?.GetType().Name})")));
    }

    [Fact]
    public async Task DispatcherLoop_NonCancellationFault_LogsDispatcherLoopError()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orchestrator:GlobalConcurrency"] = "10",
                ["Orchestrator:PerServerConcurrency"] = "10",
                ["Orchestrator:ChannelCapacity"] = "100",
                ["Orchestrator:DefaultTimeoutSeconds"] = "2"
            })
            .Build();

        using var reg = new QueryRegistry(NullLogger<QueryRegistry>.Instance, cfg);
        var logger = new CapturingLogger();
        var orch = new QueryOrchestrator(logger, cfg, reg);

        var channelsField = typeof(QueryOrchestrator).GetField(
            "_channels",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var dispatcherTaskField = typeof(QueryOrchestrator).GetField(
            "_dispatcherTask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(channelsField);
        Assert.NotNull(dispatcherTaskField);

        var channels = (Array)channelsField!.GetValue(orch)!;
        var channelElementType = channels.GetType().GetElementType()!;
        var queuedRequestType = channelElementType.GetGenericArguments()[0];
        var originalChannel0 = channels.GetValue(0)!;
        var faultingChannelType = typeof(FaultingChannel<>).MakeGenericType(queuedRequestType);
        var faultingChannel = Activator.CreateInstance(faultingChannelType, originalChannel0)!;
        channels.SetValue(faultingChannel, 0);

        orch.Start();
        var errorEntry = await logger.FirstError.Task.WaitAsync(TimeSpan.FromSeconds(5));
        orch.Dispose();

        var dispatcherTask = dispatcherTaskField!.GetValue(orch) as Task;
        Assert.NotNull(dispatcherTask);
        try
        {
            await dispatcherTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            // Swallow fault on shutdown.
        }

        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, errorEntry.Level);
        Assert.Equal("Dispatcher loop error", errorEntry.Message);
        Assert.IsType<InvalidOperationException>(errorEntry.Exception);
    }

    private sealed record LogEntry(
        Microsoft.Extensions.Logging.LogLevel Level,
        string Message,
        Exception? Exception);

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<QueryOrchestrator>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<LogEntry> _entries = new();
        public TaskCompletionSource<LogEntry> FirstError { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = new LogEntry(logLevel, formatter(state, exception), exception);
            _entries.Enqueue(entry);
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error)
                FirstError.TrySetResult(entry);
        }
    }

    private sealed class FaultingChannel<T> : System.Threading.Channels.Channel<T>
    {
        public FaultingChannel(System.Threading.Channels.Channel<T> inner)
        {
            Writer = inner.Writer;
            Reader = new FaultingReader(inner.Reader);
        }

        private sealed class FaultingReader : System.Threading.Channels.ChannelReader<T>
        {
            private readonly System.Threading.Channels.ChannelReader<T> _inner;
            private int _faulted;

            public FaultingReader(System.Threading.Channels.ChannelReader<T> inner) => _inner = inner;

            public override Task Completion => _inner.Completion;
            public override bool CanCount => _inner.CanCount;
            public override int Count => _inner.Count;

            public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T item)
            {
                if (Interlocked.Exchange(ref _faulted, 1) == 0)
                    throw new InvalidOperationException("Simulated dispatcher channel fault");
                return _inner.TryRead(out item);
            }

            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
                => _inner.WaitToReadAsync(cancellationToken);

            public override ValueTask<T> ReadAsync(CancellationToken cancellationToken = default)
                => _inner.ReadAsync(cancellationToken);
        }
    }
}
