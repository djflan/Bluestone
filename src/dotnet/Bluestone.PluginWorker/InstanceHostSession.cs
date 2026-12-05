using System.Threading.Channels;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.PluginWorker.Native;

namespace Bluestone.PluginWorker;

/// <summary>
/// Instance-host mode: serves control requests one at a time until the host sends Shutdown or the pipe closes.
/// Every request gets exactly one reply with the request's id; failures become <see cref="ErrorReply"/>. Requests are
/// carried out on the worker's main thread. What native plugins do on their own (edits from their editors, latency
/// changes, an editor closing) is sent as <see cref="PluginNotification"/> frames with request id 0.
/// </summary>
internal sealed class InstanceHostSession(
    Stream pipe,
    WorkerMainThread mainThread,
    Func<SetEditorKeyboard, ProtocolMessage>? routingForTest = null,
    TimeSpan? routingBarrierTimeoutForTest = null) : IDisposable
{
    private static readonly TimeSpan RoutingBarrierTimeout = TimeSpan.FromSeconds(10);
    private readonly Dictionary<PluginInstanceId, HostedInstance> _instances = [];
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Channel<PendingNotification> _notifications = Channel.CreateUnbounded<PendingNotification>(new UnboundedChannelOptions { SingleReader = true });
    private TaskCompletionSource? _routingBarrier;

    public void Dispose() => _write.Dispose();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = lifetime.Token;
        var notifier = Task.Run(() => SendNotificationsAsync(lifetime), CancellationToken.None);
        try
        {
            while (true)
            {
                var frame = await FrameCodec.ReadAsync(pipe, token).ConfigureAwait(false);
                if (frame is not { } request || request.Message is Shutdown)
                {
                    return;
                }

                if (request.Message is InduceTestFault fault)
                {
                    await WriteLockedAsync(() => WorkerFaults.InduceAsync(fault.Fault, pipe, token), token).ConfigureAwait(false);
                    continue;
                }

                var reply = mainThread.Invoke(() => Handle(request.Message));
                if (request.Message is SetEditorKeyboard)
                {
                    // WithEditor drained the native queue before switching destinations. Wait for those frames to
                    // reach the pipe before its reply, so the host observes them in the same routing generation.
                    var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref _routingBarrier, barrier);
                    try
                    {
                        if (!_notifications.Writer.TryWrite(new PendingNotification(null, barrier)))
                        {
                            throw new WorkerNotificationException("The notification writer stopped before the editor routing barrier.");
                        }

                        try
                        {
                            await barrier.Task.WaitAsync(routingBarrierTimeoutForTest ?? RoutingBarrierTimeout, token).ConfigureAwait(false);
                        }
                        catch (TimeoutException ex)
                        {
                            throw new WorkerNotificationException("The editor routing notification barrier timed out.", ex);
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _routingBarrier, null);
                    }
                }

                await WriteLockedAsync(() => FrameCodec.WriteAsync(pipe, request.RequestId, reply, token), token).ConfigureAwait(false);
            }
        }
        finally
        {
            _notifications.Writer.TryComplete();
            await lifetime.CancelAsync().ConfigureAwait(false);
            mainThread.Invoke(() =>
            {
                foreach (var instance in _instances.Values)
                {
                    instance.Dispose();
                }

                _instances.Clear();
            });
            try
            {
                await notifier.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    private async Task WriteLockedAsync(Func<Task> write, CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await write().ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task SendNotificationsAsync(CancellationTokenSource lifetime)
    {
        try
        {
            var token = lifetime.Token;
            await foreach (var pending in _notifications.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (pending.Barrier is { } barrier)
                {
                    barrier.TrySetResult();
                }
                else
                {
                    await WriteLockedAsync(() => FrameCodec.WriteAsync(pipe, 0, pending.Notification!, token), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            Volatile.Read(ref _routingBarrier)?.TrySetCanceled(lifetime.Token);
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (lifetime.IsCancellationRequested && (ex is IOException or ObjectDisposedException))
        {
            Volatile.Read(ref _routingBarrier)?.TrySetCanceled(lifetime.Token);
            throw new OperationCanceledException("The notification writer stopped during shutdown.", ex, lifetime.Token);
        }
        catch (Exception ex)
        {
            var failure = new WorkerNotificationException($"The plugin notification writer failed: {ex.Message}", ex);
            Volatile.Read(ref _routingBarrier)?.TrySetException(failure);
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw failure;
        }
    }

    internal sealed class WorkerNotificationException(string message, Exception? innerException = null) : Exception(message, innerException);

    private ProtocolMessage Handle(ProtocolMessage message) => message switch
    {
        Ping ping => new Pong(ping.Sequence),
        CreateInstance create => Create(create),
        DestroyInstance destroy => Destroy(destroy.InstanceId),
        CaptureState capture => WithInstance(capture.InstanceId, i => i.TrySaveState(out var state, out var error)
            ? new StateResult(i.Id, state!)
            : new ErrorReply(ErrorCode.PluginError, error ?? "The plugin did not save its state.")),
        RestoreState restore => WithInstance(restore.InstanceId, i => ReportingLatency(i, () =>
        {
            var error = i.TryLoadState(restore.State);
            return new RestoreStateResult(i.Id, error is null, error);
        })),
        SetParameter set => WithInstance(set.InstanceId, i => ReportingLatency(i, () => i.TrySetParameter(set.ParameterId, set.Value)
            ? new Ack()
            : new ErrorReply(ErrorCode.InvalidRequest, $"Unknown parameter {set.ParameterId}."))),
        GetParameters get => WithInstance(get.InstanceId, i => new ParameterValues(i.Id, [.. i.GetParameters()])),
        RenderEvents render => OfflineRender.Run(render),
        OpenEditor open => WithInstance(open.InstanceId, i =>
        {
            DrainNotifications(i);
            if (open.Generation <= i.LastEditorGeneration)
            {
                return new ErrorReply(ErrorCode.InvalidRequest, "The editor open request belongs to an older incarnation.");
            }

            return i.OpenEditor(open.Title, open.Generation) is { } error
                ? new ErrorReply(ErrorCode.NotSupported, error)
                : new Ack();
        }),
        CloseEditor close => WithInstance(close.InstanceId, i =>
        {
            DrainNotifications(i);
            return i.CloseEditor(close.Generation)
                ? new Ack()
                : new ErrorReply(ErrorCode.InvalidRequest, "The editor request belongs to an older or closed incarnation.");
        }),
        SetEditorVisible show => WithEditor(show.InstanceId, show.Generation, i => i.SetEditorVisible(show.Visible) is { } error
            ? new ErrorReply(ErrorCode.NotSupported, error)
            : new Ack()),
        SetEditorKeyboard keys when routingForTest is not null => routingForTest(keys),
        SetEditorKeyboard keys => WithEditor(keys.InstanceId, keys.Generation, i => i.RouteEditorKeys(keys.ToHost) is { } error
            ? new ErrorReply(ErrorCode.NotSupported, error)
            : new Ack()),
        SetEditorHeader header => WithEditor(header.InstanceId, header.Generation, i => i.SetEditorHeader(header.Bypass, header.Pin, header.Keys, header.Theme) is { } error
            ? new ErrorReply(ErrorCode.NotSupported, error)
            : new Ack()),
        _ => new ErrorReply(ErrorCode.InvalidRequest, $"{message.Type} is not a request this worker serves."),
    };

    // A parameter or state that changes a plugin's latency is announced, as native plugins announce theirs. The reply
    // is written first, so the host sees the notification after the request completes.
    private ProtocolMessage ReportingLatency(HostedInstance instance, Func<ProtocolMessage> action)
    {
        var before = instance.LatencyFrames;
        var reply = action();
        var after = instance.LatencyFrames;
        if (after != before)
        {
            EnqueueNotification(new PluginNotification(instance.Id, NotificationKind.LatencyChanged, 0, after));
        }

        return reply;
    }

    private ProtocolMessage Create(CreateInstance request)
    {
        if (_instances.ContainsKey(request.InstanceId))
        {
            return new ErrorReply(ErrorCode.InstanceExists, $"Instance {request.InstanceId} already exists.");
        }

        var plugin = HostedPlugins.Create(request.Plugin, request.ModulePath, out var createError);
        if (plugin is null)
        {
            return new ErrorReply(ErrorCode.PluginNotFound, createError ?? $"Plugin {request.Plugin} is not available in this worker.");
        }

        var options = request.Exchange;
        try
        {
            plugin.Prepare(request.SampleRate, options.MaxFrames, options.InputChannels, options.OutputChannels);
        }
        catch (NotSupportedException ex)
        {
            (plugin as IDisposable)?.Dispose();
            return new ErrorReply(ErrorCode.NotSupported, ex.Message);
        }

        string? stateError = null;
        if (request.State is { } state)
        {
            try
            {
                plugin.LoadState(state);
            }
            catch (InvalidDataException ex)
            {
                stateError = ex.Message;
            }
        }

        WorkerBlockExchange exchange;
        try
        {
            var path = Path.Combine(request.DataPlaneDirectory, $"{request.InstanceId}-g{request.Generation}.bluestone-exchange");
            exchange = WorkerBlockExchange.Create(path, options, request.Generation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            (plugin as IDisposable)?.Dispose();
            return new ErrorReply(ErrorCode.ExchangeFailed, $"Could not create the data-plane file: {ex.Message}");
        }

        var instance = new HostedInstance(request.InstanceId, plugin, exchange, request.SampleRate);
        _instances.Add(request.InstanceId, instance);
        instance.Start();
        if (plugin is NativePlugin)
        {
            var id = request.InstanceId;
            mainThread.AddIdleHandler(() =>
            {
                if (!_instances.TryGetValue(id, out var live) || live.IsDisposed)
                {
                    return false;
                }

                DrainNotifications(live);
                return true;
            });
        }

        return new InstanceCreated(request.InstanceId, plugin.LatencyFrames, plugin.Parameters, exchange.Path, request.Generation, stateError) { SidechainChannels = plugin.SidechainChannels, ProducesEvents = plugin.ProducesEvents };
    }

    private void DrainNotifications(HostedInstance instance) =>
        instance.DrainNotifications((kind, parameter, value, inputTime, sequence) =>
        {
            var editor = kind is NotificationKind.EditorKey or NotificationKind.EditorButton or NotificationKind.EditorCapsLock or NotificationKind.EditorClosed;
            var generation = instance.EditorGeneration != 0 ? instance.EditorGeneration : instance.LastEditorGeneration;
            EnqueueNotification(new PluginNotification(instance.Id, kind, parameter, value, inputTime, editor ? generation : 0, sequence));
            if (kind == NotificationKind.EditorClosed)
            {
                instance.EditorClosed();
            }
        });

    private void EnqueueNotification(PluginNotification notification) => _notifications.Writer.TryWrite(new PendingNotification(notification, null));

    private readonly record struct PendingNotification(PluginNotification? Notification, TaskCompletionSource? Barrier);

    private ProtocolMessage WithEditor(PluginInstanceId id, long generation, Func<HostedInstance, ProtocolMessage> action) =>
        WithInstance(id, instance =>
        {
            DrainNotifications(instance);
            return instance.EditorGeneration == generation
                ? action(instance)
                : new ErrorReply(ErrorCode.InvalidRequest, "The editor request belongs to an older or closed incarnation.");
        });

    private ProtocolMessage Destroy(PluginInstanceId id)
    {
        if (!_instances.Remove(id, out var instance))
        {
            return new ErrorReply(ErrorCode.InstanceNotFound, $"Instance {id} does not exist.");
        }

        instance.Dispose();
        return new Ack();
    }

    private ProtocolMessage WithInstance(PluginInstanceId id, Func<HostedInstance, ProtocolMessage> action) =>
        _instances.TryGetValue(id, out var instance)
            ? action(instance)
            : new ErrorReply(ErrorCode.InstanceNotFound, $"Instance {id} does not exist.");
}
