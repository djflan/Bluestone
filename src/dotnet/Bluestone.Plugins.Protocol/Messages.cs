using System.Collections.Immutable;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Plugins.Protocol;

public enum MessageType : ushort
{
    Hello = 1,
    HelloAck = 2,
    Ping = 3,
    Pong = 4,
    CreateInstance = 5,
    InstanceCreated = 6,
    DestroyInstance = 7,
    CaptureState = 8,
    StateResult = 9,
    RestoreState = 10,
    RestoreStateResult = 11,
    SetParameter = 12,
    GetParameters = 13,
    ParameterValues = 14,
    Ack = 15,
    Error = 16,
    Shutdown = 17,
    ScanModule = 18,
    ScanResult = 19,
    InduceTestFault = 20,
    RenderEvents = 21,
    RenderedEvents = 22,
    OpenEditor = 23,
    CloseEditor = 24,
    PluginNotification = 25,
    SetEditorVisible = 26,
    SetEditorKeyboard = 27,
    SetEditorHeader = 28,
}

/// <summary>What a worker process was launched to do.</summary>
public enum WorkerMode : byte
{
    InstanceHost = 1,
    Scanner = 2,
}

public enum ErrorCode : ushort
{
    Internal = 1,
    InvalidRequest = 2,
    PluginNotFound = 3,
    InstanceNotFound = 4,
    InstanceExists = 5,
    ExchangeFailed = 6,
    StateRejected = 7,
    NotSupported = 8,
    PluginError = 9,
}

/// <summary>Why a module could not be scanned. A scanner process only ever reports <see cref="Malformed"/>; the host decides the others.</summary>
public enum ScanFailureKind : byte
{
    Crashed = 1,
    TimedOut = 2,
    Malformed = 3,
    ProtocolError = 4,

    /// <summary>The module cannot run in this worker (for example a binary for another processor architecture). Cached, not quarantined.</summary>
    Unsupported = 5,
}

/// <summary>Failure behaviours a worker can be told to show. Test-only: reachable only through <see cref="InduceTestFault"/>.</summary>
public enum TestFault : byte
{
    /// <summary>The worker calls <see cref="Environment.FailFast(string)"/>.</summary>
    FailFast = 1,

    /// <summary>The worker stops answering on both planes but stays alive.</summary>
    Hang = 2,

    /// <summary>The worker writes bytes that are not a valid frame to the control pipe.</summary>
    GarbageFrames = 3,
}

/// <summary>A control-plane message. The request id travels in the frame header, not in the message.</summary>
public abstract record ProtocolMessage
{
    public abstract MessageType Type { get; }
}

/// <summary>First message, sent by the worker after it connects. The token proves it is the process the host launched.</summary>
public sealed record Hello(int ProtocolVersion, string Token, int ProcessId, WorkerMode Mode) : ProtocolMessage
{
    public override MessageType Type => MessageType.Hello;
}

public sealed record HelloAck(int ProtocolVersion) : ProtocolMessage
{
    public override MessageType Type => MessageType.HelloAck;
}

public sealed record Ping(long Sequence) : ProtocolMessage
{
    public override MessageType Type => MessageType.Ping;
}

public sealed record Pong(long Sequence) : ProtocolMessage
{
    public override MessageType Type => MessageType.Pong;
}

/// <summary>
/// Creates a plugin instance. The worker creates the data-plane file in <paramref name="DataPlaneDirectory"/>, stamped with
/// <paramref name="Generation"/>, and restores <paramref name="State"/> if given. <paramref name="ModulePath"/> is the
/// plugin binary (a VST3 bundle or CLAP module) for third-party plugins; null for the built-in reference plugins.
/// </summary>
public sealed record CreateInstance(
    PluginInstanceId InstanceId,
    PluginIdentity Plugin,
    double SampleRate,
    ExchangeOptions Exchange,
    uint Generation,
    string DataPlaneDirectory,
    PluginStateData? State,
    string? ModulePath = null) : ProtocolMessage
{
    public override MessageType Type => MessageType.CreateInstance;
}

/// <summary>
/// Reply to <see cref="CreateInstance"/>. <paramref name="StateRestoreError"/> is set when the given state was rejected;
/// the instance then runs with default parameters.
/// </summary>
public sealed record InstanceCreated(
    PluginInstanceId InstanceId,
    int LatencyFrames,
    ImmutableArray<ParameterDescriptor> Parameters,
    string DataPlanePath,
    uint Generation,
    string? StateRestoreError) : ProtocolMessage
{
    public override MessageType Type => MessageType.InstanceCreated;

    /// <summary>
    /// The channels of the plugin's sidechain, or 0 when it has none: its first auxiliary input bus, or, for a plugin
    /// created without a main input (an instrument), its first audio input bus, main or auxiliary.
    /// </summary>
    public int SidechainChannels { get; init; }

    /// <summary>
    /// Whether the plugin declares an event output (a CLAP output note port, a VST 3 event output bus, or a reference
    /// plugin that emits events). Such a plugin's output events replace the events it was given downstream.
    /// </summary>
    public bool ProducesEvents { get; init; }
}

public sealed record DestroyInstance(PluginInstanceId InstanceId) : ProtocolMessage
{
    public override MessageType Type => MessageType.DestroyInstance;
}

public sealed record CaptureState(PluginInstanceId InstanceId) : ProtocolMessage
{
    public override MessageType Type => MessageType.CaptureState;
}

public sealed record StateResult(PluginInstanceId InstanceId, PluginStateData State) : ProtocolMessage
{
    public override MessageType Type => MessageType.StateResult;
}

public sealed record RestoreState(PluginInstanceId InstanceId, PluginStateData State) : ProtocolMessage
{
    public override MessageType Type => MessageType.RestoreState;
}

public sealed record RestoreStateResult(PluginInstanceId InstanceId, bool Succeeded, string? Message) : ProtocolMessage
{
    public override MessageType Type => MessageType.RestoreStateResult;
}

public sealed record SetParameter(PluginInstanceId InstanceId, uint ParameterId, double Value) : ProtocolMessage
{
    public override MessageType Type => MessageType.SetParameter;
}

public sealed record GetParameters(PluginInstanceId InstanceId) : ProtocolMessage
{
    public override MessageType Type => MessageType.GetParameters;
}

public sealed record ParameterValues(PluginInstanceId InstanceId, ImmutableArray<ParameterValue> Values) : ProtocolMessage
{
    public override MessageType Type => MessageType.ParameterValues;
}

/// <summary>Success reply to a request that returns nothing.</summary>
public sealed record Ack : ProtocolMessage
{
    public override MessageType Type => MessageType.Ack;
}

/// <summary>Failure reply to a request.</summary>
public sealed record ErrorReply(ErrorCode Code, string Message) : ProtocolMessage
{
    public override MessageType Type => MessageType.Error;
}

/// <summary>Asks the worker to exit cleanly.</summary>
public sealed record Shutdown : ProtocolMessage
{
    public override MessageType Type => MessageType.Shutdown;
}

public sealed record ScanModule(string ModulePath) : ProtocolMessage
{
    public override MessageType Type => MessageType.ScanModule;
}

/// <summary>Scanner reply: the plugins in a module, or <see cref="ScanFailureKind.Malformed"/> with a message.</summary>
public sealed record ScanResult(string ModulePath, ImmutableArray<PluginIdentity> Plugins, ScanFailureKind? Failure, string? Message) : ProtocolMessage
{
    public override MessageType Type => MessageType.ScanResult;
}

/// <summary>
/// Runs a MIDI effect offline over a stretch of timeline: a fresh copy of <paramref name="Plugin"/>, given
/// <paramref name="State"/> then <paramref name="Parameters"/>, processes the timeline in blocks of
/// <paramref name="BlockFrames"/> from frame 0 to <paramref name="EndFrame"/>, with <paramref name="Events"/> and
/// <paramref name="Changes"/> at their frames and the transport following <paramref name="Tempo"/>. The worker's live
/// instances are not touched. Frames are absolute positions on the timeline. <paramref name="ModulePath"/> is as in
/// <see cref="CreateInstance"/>.
/// </summary>
public sealed record RenderEvents(
    PluginIdentity Plugin,
    PluginStateData? State,
    ImmutableArray<ParameterValue> Parameters,
    double SampleRate,
    int BlockFrames,
    long EndFrame,
    ImmutableArray<TimelineTempo> Tempo,
    ImmutableArray<TimelineEvent> Events,
    ImmutableArray<TimelineParameterChange> Changes,
    string? ModulePath = null) : ProtocolMessage
{
    public override MessageType Type => MessageType.RenderEvents;
}

/// <summary>
/// Reply to <see cref="RenderEvents"/>: what the plugin put out, in order. <paramref name="Dropped"/> counts events
/// beyond a block's output capacity; <paramref name="StateRestoreError"/> is set when the state was rejected and the
/// plugin ran with its defaults.
/// </summary>
public sealed record RenderedEvents(ImmutableArray<TimelineEvent> Events, int Dropped, string? StateRestoreError) : ProtocolMessage
{
    public override MessageType Type => MessageType.RenderedEvents;
}

/// <summary>An event at an absolute frame of a rendered timeline. The event's own sample offset is not used.</summary>
public readonly record struct TimelineEvent(long Frame, PluginEvent Event);

/// <summary>A parameter change (normalized value) at an absolute frame of a rendered timeline.</summary>
public readonly record struct TimelineParameterChange(long Frame, uint ParameterId, double Value);

/// <summary>The tempo, in beats per minute, from <paramref name="Frame"/> on.</summary>
public readonly record struct TimelineTempo(long Frame, double BeatsPerMinute);

/// <summary>
/// Opens the instance's editor in a top-level window owned by the worker (titled <paramref name="Title"/>). Replies
/// <see cref="Ack"/>, or <see cref="ErrorReply"/> with <see cref="ErrorCode.NotSupported"/> when the plugin has no editor.
/// </summary>
public sealed record OpenEditor(PluginInstanceId InstanceId, string Title, long Generation) : ProtocolMessage
{
    public override MessageType Type => MessageType.OpenEditor;
}

/// <summary>
/// Closes the editor and retires its generation, including when its open request has yet to arrive.
/// Replies <see cref="Ack"/>, or <see cref="ErrorReply"/> for an older or already-closed generation.
/// </summary>
public sealed record CloseEditor(PluginInstanceId InstanceId, long Generation) : ProtocolMessage
{
    public override MessageType Type => MessageType.CloseEditor;
}

/// <summary>
/// Hides the instance's editor window (the editor, its state, and the instance stay) or shows it again without taking
/// focus. Replies <see cref="Ack"/>, or <see cref="ErrorReply"/> with <see cref="ErrorCode.NotSupported"/> when no editor
/// is open or a plugin-owned editor window (a floating CLAP editor) refused.
/// </summary>
public sealed record SetEditorVisible(PluginInstanceId InstanceId, bool Visible, long Generation) : ProtocolMessage
{
    public override MessageType Type => MessageType.SetEditorVisible;
}

/// <summary>
/// Sends the keys typed in the instance's editor window to the host (<paramref name="ToHost"/>) or to the plugin. While
/// they go to the host they arrive as <see cref="NotificationKind.EditorKey"/> notifications and never reach the plugin;
/// the mouse keeps working in the editor. Replies <see cref="Ack"/>, or <see cref="ErrorReply"/> with
/// <see cref="ErrorCode.NotSupported"/> when the platform or the editor cannot (keys then stay with the plugin).
/// </summary>
public sealed record SetEditorKeyboard(PluginInstanceId InstanceId, bool ToHost, long Generation) : ProtocolMessage
{
    public override MessageType Type => MessageType.SetEditorKeyboard;
}

/// <summary>Theme-derived RGB colors and glow strength for the editor header.</summary>
public readonly record struct EditorHeaderTheme(uint Background, uint Unlit, uint Lit, uint Disabled, ushort GlowStrengthPercent);

/// <summary>
/// Shows the host's state in the header strip Bluestone draws at the top of the instance's editor window: what each of
/// its buttons shows. Clicks come back as <see cref="NotificationKind.EditorButton"/> notifications; the window flips the
/// button at once, and the host answers with the state it settled on. Replies <see cref="Ack"/>, or
/// <see cref="ErrorReply"/> with <see cref="ErrorCode.NotSupported"/> when no editor is open or the plugin owns its window
/// (a floating CLAP editor has no header).
/// </summary>
public sealed record SetEditorHeader(PluginInstanceId InstanceId, EditorButtonState Bypass, EditorButtonState Pin, EditorButtonState Keys, EditorHeaderTheme Theme, long Generation) : ProtocolMessage
{
    public override MessageType Type => MessageType.SetEditorHeader;
}

/// <summary>What one button of an editor window's header shows.</summary>
public enum EditorButtonState : byte
{
    Hidden = 0,
    Off = 1,
    On = 2,

    /// <summary>Shown dimmed; clicks do nothing.</summary>
    Unavailable = 3,
}

/// <summary>A button of an editor window's header.</summary>
public enum EditorButton : byte
{
    /// <summary>On: the device is bypassed.</summary>
    Bypass = 1,

    /// <summary>On: the editor stays open when another track is selected.</summary>
    Pin = 2,

    /// <summary>On: the window's keys go to Bluestone.</summary>
    Keys = 3,
}

/// <summary>A click on an editor window's header, decoded from a <see cref="NotificationKind.EditorButton"/> notification.</summary>
/// <param name="Button">The button clicked.</param>
/// <param name="On">The state the user wants it in.</param>
/// <param name="Stamp">The source event's time, editor incarnation and worker-local order.</param>
public readonly record struct EditorButtonClick(EditorButton Button, bool On, EditorInputStamp Stamp = default)
{
    /// <summary>Whether a notification's fields are a click: a defined button, and 0 or 1.</summary>
    public static bool IsValid(uint button, double value) => button is >= 1 and <= 3 && value is 0 or 1;

    public static EditorButtonClick From(PluginNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return new EditorButtonClick((EditorButton)notification.ParameterId, notification.Value == 1, EditorInputStamp.From(notification));
    }
}

/// <summary>What a plugin did on its own, reported by the worker without being asked.</summary>
public enum NotificationKind : byte
{
    /// <summary>The plugin changed a parameter itself (its editor, a preset): <see cref="PluginNotification.ParameterId"/> and <see cref="PluginNotification.Value"/>.</summary>
    ParameterEdited = 1,

    /// <summary>The plugin's own latency changed; <see cref="PluginNotification.Value"/> is the new latency in frames.</summary>
    LatencyChanged = 2,

    /// <summary>The plugin's state changed in a way that is not a parameter; it should be captured before the next save.</summary>
    StateDirty = 3,

    /// <summary>The editor window was closed by the user or the plugin.</summary>
    EditorClosed = 4,

    /// <summary>The plugin's parameter list or names changed.</summary>
    ParametersChanged = 5,

    /// <summary>
    /// A key in the editor window while its keys go to the host: <see cref="PluginNotification.ParameterId"/> is the USB
    /// HID keyboard usage (1–255), <see cref="PluginNotification.Value"/> the modifiers (1 Shift, 2 Control, 4 Alt, 8
    /// Meta), plus 256 when pressed and 512 for an auto-repeat (see <see cref="EditorKey"/>).
    /// </summary>
    EditorKey = 6,

    /// <summary>
    /// A button of the editor window's header was clicked: <see cref="PluginNotification.ParameterId"/> is the
    /// <see cref="EditorButton"/>, <see cref="PluginNotification.Value"/> 1 to turn it on, 0 to turn it off (see
    /// <see cref="EditorButtonClick"/>).
    /// </summary>
    EditorButton = 7,

    /// <summary>The Caps Lock state observed in an editor, independently of key routing; value is 0 or 1.</summary>
    EditorCapsLock = 8,
}

/// <summary>A key from an editor window whose keys go to the host, decoded from a <see cref="NotificationKind.EditorKey"/> notification.</summary>
/// <param name="Usage">The USB HID keyboard usage ID.</param>
/// <param name="Modifiers">1 Shift, 2 Control, 4 Alt, 8 Meta.</param>
/// <param name="Down">Pressed (true) or released.</param>
/// <param name="Repeat">An auto-repeat of a held key.</param>
/// <param name="Stamp">The source event's time, editor incarnation and worker-local order.</param>
public readonly record struct EditorKey(int Usage, int Modifiers, bool Down, bool Repeat, EditorInputStamp Stamp = default)
{
    public const int Shift = 1;
    public const int Control = 2;
    public const int Alt = 4;
    public const int Meta = 8;

    /// <summary>Whether a notification's fields are a key: a usage of 1–255 and only the defined flag bits.</summary>
    public static bool IsValid(uint usage, double value) =>
        usage is >= 1 and <= 255 && value is >= 0 and <= 1023 && value == Math.Floor(value) && ((int)value & ~(15 | 256 | 512)) == 0;

    public static EditorKey From(PluginNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var bits = (int)notification.Value;
        return new EditorKey((int)notification.ParameterId, bits & 15, (bits & 256) != 0, (bits & 512) != 0, EditorInputStamp.From(notification));
    }
}

/// <summary>Source event time, editor incarnation and worker-local event order.</summary>
public readonly record struct EditorInputStamp(uint Time, long Generation, long Sequence)
{
    public static EditorInputStamp From(PluginNotification notification) =>
        new(notification.InputTime, notification.EditorGeneration, notification.InputSequence);
}

/// <summary>
/// Sent by the worker with request id 0, never as a reply. <paramref name="Value"/> is a normalized parameter value
/// for <see cref="NotificationKind.ParameterEdited"/>, a frame count for <see cref="NotificationKind.LatencyChanged"/>,
/// a boolean for <see cref="NotificationKind.EditorCapsLock"/>, and 0 otherwise unless the notification documents a value.
/// </summary>
public sealed record PluginNotification(
    PluginInstanceId InstanceId,
    NotificationKind Kind,
    uint ParameterId,
    double Value,
    uint InputTime = 0,
    long EditorGeneration = 0,
    long InputSequence = 0) : ProtocolMessage
{
    public override MessageType Type => MessageType.PluginNotification;
}

/// <summary>Test-only: tells the worker to misbehave. Never sent by production code paths.</summary>
public sealed record InduceTestFault(TestFault Fault) : ProtocolMessage
{
    public override MessageType Type => MessageType.InduceTestFault;
}

/// <summary>A decoded frame: the request id that correlates a reply with its request, and the message.</summary>
public readonly record struct Frame(uint RequestId, ProtocolMessage Message);
