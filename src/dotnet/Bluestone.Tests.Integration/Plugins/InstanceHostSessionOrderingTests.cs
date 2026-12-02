using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Integration.Plugins;

public sealed class InstanceHostSessionOrderingProcessTests
{
    [Fact]
    public async Task WorkerOrderingTests_RunInAnIsolatedProcess()
    {
        var executable = Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "Bluestone.Tests.Integration.exe" : "Bluestone.Tests.Integration");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-noLogo", "-noColor", "-noAutoReporters", "-failSkips", "-explicit", "only", "-class", typeof(InstanceHostSessionOrderingTests).FullName! })
        {
            start.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated worker-ordering tests.");
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            throw;
        }

        var output = $"{await stdout}\n{await stderr}";
        Assert.True(process.ExitCode == 0, output);
        Assert.Matches(@"Total:\s*[1-9][0-9]*", output);
    }
}

public sealed class InstanceHostSessionOrderingTests
{
    private static readonly Assembly WorkerAssembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "Bluestone.PluginWorker.dll"));
    private static readonly Type SessionType = WorkerAssembly.GetType("Bluestone.PluginWorker.InstanceHostSession", throwOnError: true)!;
    private static readonly Type MainType = WorkerAssembly.GetType("Bluestone.PluginWorker.WorkerMainThread", throwOnError: true)!;
    private static readonly Type ProgramType = WorkerAssembly.GetType("Bluestone.PluginWorker.Program", throwOnError: true)!;

    [Fact(Explicit = true)]
    public async Task RoutingReply_WaitsForPreviouslyQueuedEditorKey()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var name = $"bluestone-order-{Guid.NewGuid():N}";
        await using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var worker = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connecting = host.WaitForConnectionAsync(ct);
        await worker.ConnectAsync(ct);
        await connecting;

        var instance = PluginInstanceId.New();
        var keyDown = new PluginNotification(instance, NotificationKind.EditorKey, 4, 256, 10, 1, 1);
        object? active = null;
        var routesToHost = true;
        var releaseWentToPlugin = false;
        ProtocolMessage Route(SetEditorKeyboard request)
        {
            Assert.Equal(instance, request.InstanceId);
            Assert.Equal(1, request.Generation);
            Assert.False(request.ToHost);
            Assert.True(routesToHost);
            Enqueue(active!, keyDown);
            routesToHost = request.ToHost;
            releaseWentToPlugin = !routesToHost;
            return new Ack();
        }

        await using var controlled = new ControlledWriteStream(worker);
        var (session, main, finished) = await StartSessionAsync(controlled, ct, Route);
        active = session;
        var first = new PluginNotification(instance, NotificationKind.StateDirty, 0, 0);
        Invoke(main, () => Enqueue(session, first));
        await controlled.Entered.Task.WaitAsync(ct);
        await FrameCodec.WriteAsync(host, 7, new SetEditorKeyboard(instance, false, 1), ct);
        await WaitUntilAsync(() => RoutingBarrierPending(session), ct);
        controlled.Release();

        try
        {
            var one = Assert.IsType<Frame>(await FrameCodec.ReadAsync(host, ct));
            var two = Assert.IsType<Frame>(await FrameCodec.ReadAsync(host, ct));
            var three = Assert.IsType<Frame>(await FrameCodec.ReadAsync(host, ct));
            Assert.Equal(first, one.Message);
            Assert.Equal(keyDown, two.Message);
            Assert.Equal(7u, three.RequestId);
            Assert.IsType<Ack>(three.Message);
            Assert.True(releaseWentToPlugin);
            await FrameCodec.WriteAsync(host, 8, new Shutdown(), ct);
            await finished.WaitAsync(ct);
        }
        finally
        {
            await limit.CancelAsync();
        }
    }

    [Theory(Explicit = true)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RoutingBarrier_FailedWriteCancellationOrTimeoutTerminatesSession(int failure)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var ct = limit.Token;
        var name = $"bluestone-order-{Guid.NewGuid():N}";
        await using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var worker = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connecting = host.WaitForConnectionAsync(ct);
        await worker.ConnectAsync(ct);
        await connecting;
        await using var controlled = new ControlledWriteStream(worker);
        controlled.FailWhenCanceled = failure == 3;
        var (session, main, finished) = await StartSessionAsync(
            controlled, sessionCancellation.Token, routingBarrierTimeoutForTest: failure == 2 ? TimeSpan.FromMilliseconds(100) : null);
        using var errors = new StringWriter();
        var programResult = RunConnectedAsync(() => finished, errors);
        var instance = PluginInstanceId.New();
        Invoke(main, () => Enqueue(session, new PluginNotification(instance, NotificationKind.EditorKey, 4, 256, 10, 1, 1)));
        await controlled.Entered.Task.WaitAsync(ct);
        await FrameCodec.WriteAsync(host, 7, new SetEditorKeyboard(instance, false, 1), ct);
        if (failure != 2)
        {
            await WaitUntilAsync(() => RoutingBarrierPending(session), ct);
        }

        if (failure == 0)
        {
            controlled.Fail();
            var error = await Record.ExceptionAsync(() => finished.WaitAsync(ct));
            Assert.NotNull(error);
            Assert.Equal("WorkerNotificationException", error.GetType().Name);
            Assert.Contains("notification", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(5, await programResult.WaitAsync(ct));
            Assert.Contains("notification", errors.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Simulated pipe write failure", errors.ToString(), StringComparison.Ordinal);
        }
        else if (failure is 1 or 3)
        {
            await sessionCancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finished.WaitAsync(ct));
            Assert.Equal(0, await programResult.WaitAsync(ct));
            Assert.Equal(string.Empty, errors.ToString());
        }
        else
        {
            var error = await Record.ExceptionAsync(() => finished.WaitAsync(ct));
            Assert.NotNull(error);
            Assert.Equal("WorkerNotificationException", error.GetType().Name);
            Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
            Assert.Equal(5, await programResult.WaitAsync(ct));
            Assert.Contains("notification", errors.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("timed out", errors.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Program_OrdinaryDisconnectRemainsSuccessful(bool disposed)
    {
        using var errors = new StringWriter();
        Exception disconnect = disposed ? new ObjectDisposedException("pipe") : new IOException("pipe closed");
        var result = await RunConnectedAsync(() => Task.FromException(disconnect), errors);

        Assert.Equal(0, result);
        Assert.Equal(string.Empty, errors.ToString());
    }

    [Fact(Explicit = true)]
    public async Task NotifierFailure_WhileWaitingForRequestReportsWorkerFailure()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var name = $"bluestone-order-{Guid.NewGuid():N}";
        await using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var worker = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connecting = host.WaitForConnectionAsync(ct);
        await worker.ConnectAsync(ct);
        await connecting;
        await using var controlled = new ControlledWriteStream(worker);
        var (session, main, finished) = await StartSessionAsync(controlled, ct);
        using var errors = new StringWriter();
        var result = RunConnectedAsync(() => finished, errors);
        var instance = PluginInstanceId.New();
        Invoke(main, () => Enqueue(session, new PluginNotification(instance, NotificationKind.EditorKey, 4, 256, 10, 1, 1)));
        await controlled.Entered.Task.WaitAsync(ct);
        controlled.Fail();

        Assert.Equal(5, await result.WaitAsync(ct));
        Assert.Contains("Simulated pipe write failure", errors.ToString(), StringComparison.Ordinal);
    }

    [Fact(Explicit = true)]
    public async Task RealRequestHandler_RejectsRetiredEditorGenerationsAfterClose()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var directory = Path.Combine(Path.GetTempPath(), $"bluestone-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var name = $"bluestone-order-{Guid.NewGuid():N}";
            await using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await using var worker = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var connecting = host.WaitForConnectionAsync(ct);
            await worker.ConnectAsync(ct);
            await connecting;
            var (_, _, finished) = await StartSessionAsync(worker, ct);
            var instance = PluginInstanceId.New();
            var create = new CreateInstance(instance, PluginTestHost.Sine, 48_000, new ExchangeOptions(64, 0, 1), 1, directory, null);
            Assert.IsType<InstanceCreated>(await RequestAsync(host, 1, create, ct));
            Assert.Equal(ErrorCode.NotSupported, Assert.IsType<ErrorReply>(await RequestAsync(host, 2, new OpenEditor(instance, "Test", 2), ct)).Code);
            Assert.IsType<Ack>(await RequestAsync(host, 3, new CloseEditor(instance, 3), ct));
            Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(await RequestAsync(host, 4, new SetEditorKeyboard(instance, false, 2), ct)).Code);
            Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(await RequestAsync(host, 5, new CloseEditor(instance, 2), ct)).Code);
            Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(await RequestAsync(host, 6, new OpenEditor(instance, "Test", 3), ct)).Code);
            await FrameCodec.WriteAsync(host, 7, new Shutdown(), ct);
            await finished.WaitAsync(ct);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<ProtocolMessage> RequestAsync(Stream host, uint requestId, ProtocolMessage request, CancellationToken cancellationToken)
    {
        await FrameCodec.WriteAsync(host, requestId, request, cancellationToken);
        var reply = Assert.IsType<Frame>(await FrameCodec.ReadAsync(host, cancellationToken));
        Assert.Equal(requestId, reply.RequestId);
        return reply.Message;
    }

    private static async Task<(object Session, object Main, Task Finished)> StartSessionAsync(
        Stream pipe,
        CancellationToken cancellationToken,
        Func<SetEditorKeyboard, ProtocolMessage>? routingForTest = null,
        TimeSpan? routingBarrierTimeoutForTest = null)
    {
        var ready = new TaskCompletionSource<(object, object)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var main = (IDisposable)Activator.CreateInstance(
                    MainType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [TextWriter.Null], null)!;
                using var session = (IDisposable)Activator.CreateInstance(
                    SessionType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    [pipe, main, routingForTest, routingBarrierTimeoutForTest], null)!;
                var running = (Task)SessionType.GetMethod("RunAsync")!.Invoke(session, [cancellationToken])!;
                ready.SetResult((session, main));
                MainType.GetMethod("Run")!.Invoke(main, [running]);
                running.GetAwaiter().GetResult();
                finished.TrySetResult();
            }
#pragma warning disable CA1031 // Report all worker-thread failures to the test.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ready.TrySetException(ex);
                finished.TrySetException(ex);
            }
        })
        { IsBackground = true };
        thread.Start();
        var (session, main) = await ready.Task.WaitAsync(cancellationToken);
        return (session, main, finished.Task);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        while (!predicate())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static bool RoutingBarrierPending(object session) =>
        SessionType.GetField("_routingBarrier", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(session) is not null;

    private static void Enqueue(object session, PluginNotification notification) =>
        SessionType.GetMethod("EnqueueNotification", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, [notification]);

    private static void Invoke(object main, Action action) =>
        MainType.GetMethod("Invoke", [typeof(Action)])!.Invoke(main, [action]);

    private static Task<int> RunConnectedAsync(Func<Task> run, TextWriter errors) =>
        (Task<int>)ProgramType.GetMethod("RunConnectedAsync", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [run, errors])!;

    private sealed class ControlledWriteStream(Stream inner) : Stream
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool FailWhenCanceled { get; set; }

        public void Release() => _completion.TrySetResult();

        public void Fail() => _completion.TrySetException(new IOException("Simulated pipe write failure."));

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => throw new NotSupportedException();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try
            {
                await _completion.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException ex) when (FailWhenCanceled)
            {
                throw new IOException("Pipe closed during shutdown.", ex);
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
