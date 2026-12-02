using System.Globalization;
using Bluestone.Midi.Endpoints;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bluestone.Presentation;

/// <summary>Whether a Caps Lock state was sampled or reported by a physical input event.</summary>
public enum CapsLockObservationKind
{
    Snapshot,
    Event,
}

/// <summary>The result of inserting an input into the bounded keyboard timeline.</summary>
public enum KeyboardTimelineResult
{
    Applied,
    AmbiguousTimestamp,
    StaleTimestamp,
    UnsequencedChange,
    RequiresReset,
}

/// <summary>
/// Plays notes from the computer keyboard, like Bitwig Studio and Reason. The view maps physical keys to
/// semitone offsets from the current octave's C and calls <see cref="Press"/> and <see cref="Release"/>;
/// this class sends the notes through <see cref="ComputerKeyboardProvider"/>, so they are recorded,
/// echoed, and monitored like any other input.
/// </summary>
public sealed partial class ComputerKeyboardViewModel : ObservableObject
{
    public const int MinOctave = -2;
    public const int MaxOctave = 8;
    public const int DefaultOctave = 3;
    public const int DefaultVelocity = 100;
    public const int VelocityStep = 10;
    public const int TimestampedHistoryCapacity = 256;

    private const long TimestampHalfRange = 1L << 31;
    private static readonly string[] NoteNames = ["C", "C♯", "D", "D♯", "E", "F", "F♯", "G", "G♯", "A", "A♯", "B"];

    private readonly ComputerKeyboardProvider _provider;
    private bool? _observedCapsLock;
    private readonly List<TimestampedInput> _timestampedInputs = [];
    private bool _timestampedHistoryStarted;
    private bool _hasTimestampCheckpoint;
    private bool _applyingTimestampedHistory;
    private uint _timestampAnchor;
    private bool? _checkpointCapsLock;
    private bool _checkpointEnabled;

    /// <summary>The note and channel each held key started, so a key released after an octave or track change stops the right note.</summary>
    private readonly Dictionary<int, (byte Note, byte Channel)> _held = [];

    public ComputerKeyboardViewModel(ComputerKeyboardProvider provider) =>
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <summary>Returns the channel index (0-15) to play on, normally the record target track's. Null plays on channel 1.</summary>
    public Func<int>? ChannelSource { get; set; }

    /// <summary>OS-clock timestamp of the current UI action, or the current OS-clock time outside an input event.</summary>
    public Func<uint>? InputTimestampSource { get; set; }

    /// <summary>The most recently accepted Caps Lock state, independent of the current MIDI override.</summary>
    public bool? ObservedCapsLock => _observedCapsLock;

    /// <summary>The channel index (0-15) notes are sent on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChannelText))]
    public partial int Channel { get; private set; }

    public string ChannelText => (Channel + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Re-reads <see cref="ChannelSource"/>, e.g. when the selected or armed track changes.</summary>
    public void RefreshChannel() => Channel = Math.Clamp(ChannelSource?.Invoke() ?? 0, 0, 15);

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>The latched timeline failure, or <see cref="KeyboardTimelineResult.Applied"/> while input can be accepted.</summary>
    [ObservableProperty]
    public partial KeyboardTimelineResult TimelineStatus { get; private set; }

    internal event EventHandler? CapsLockTransitionObserved;

    /// <summary>Applies the first Caps Lock snapshot and subsequent physical state changes.</summary>
    public void ObserveCapsLock(bool state)
    {
        InvalidateTimestampedHistory();
        if (_observedCapsLock != state)
        {
            _observedCapsLock = state;
            CapsLockTransitionObserved?.Invoke(this, EventArgs.Empty);
            IsEnabled = state;
        }
    }

    /// <summary>
    /// Inserts an OS-clock observation, retaining repeated snapshots and events for later out-of-order replay.
    /// The oldest input is checkpointed when the bounded history fills; older late inputs are rejected.
    /// Timestamps are modulo milliseconds and all retained inputs must fit within a half-range. On first use, the current
    /// state is treated as preceding every retained input; establish an explicit checkpoint if that is not known.
    /// </summary>
    public KeyboardTimelineResult ObserveCapsLock(bool state, uint timestamp, CapsLockObservationKind kind)
    {
        if (kind is not (CapsLockObservationKind.Snapshot or CapsLockObservationKind.Event))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return InsertTimestampedInput(new TimestampedInput(timestamp, kind, state));
    }

    /// <summary>Inserts a button toggle intent at its OS event time.</summary>
    public KeyboardTimelineResult ToggleAt(uint timestamp) =>
        InsertTimestampedInput(new TimestampedInput(timestamp, null, false));

    /// <summary>Toggles from a local UI action, using its input time when a desktop clock is attached.</summary>
    public KeyboardTimelineResult ToggleFromInput()
    {
        if (InputTimestampSource is { } timestamp)
        {
            return ToggleAt(timestamp());
        }

        IsEnabled = !IsEnabled;
        return KeyboardTimelineResult.Applied;
    }

    /// <summary>
    /// Discards retained inputs and establishes an explicit authoritative checkpoint. Later inputs at or before this
    /// timestamp cannot be replayed and are reported. This is also the recovery path after a timeline failure.
    /// </summary>
    public void ResetTimestampedHistory(uint timestamp, bool? capsLockState, bool enabled)
    {
        _timestampedInputs.Clear();
        _timestampAnchor = timestamp;
        _checkpointCapsLock = capsLockState;
        _checkpointEnabled = enabled;
        _timestampedHistoryStarted = true;
        _hasTimestampCheckpoint = true;
        TimelineStatus = KeyboardTimelineResult.Applied;
        ApplyTimestampedState(capsLockState, enabled, releaseHeld: false);
    }

    private KeyboardTimelineResult InsertTimestampedInput(TimestampedInput input)
    {
        if (TimelineStatus != KeyboardTimelineResult.Applied)
        {
            return KeyboardTimelineResult.RequiresReset;
        }

        if (!_timestampedHistoryStarted)
        {
            _timestampAnchor = input.Timestamp;
            _checkpointCapsLock = _observedCapsLock;
            _checkpointEnabled = IsEnabled;
            _timestampedHistoryStarted = true;
        }

        var offset = TimestampOffset(input.Timestamp);
        if (offset == int.MinValue)
        {
            return FailTimeline(KeyboardTimelineResult.AmbiguousTimestamp);
        }

        if (_hasTimestampCheckpoint && offset <= 0)
        {
            return FailTimeline(offset == 0 ? KeyboardTimelineResult.AmbiguousTimestamp : KeyboardTimelineResult.StaleTimestamp);
        }

        var minimum = offset;
        var maximum = offset;
        var insertAt = 0;
        foreach (var existing in _timestampedInputs)
        {
            var existingOffset = TimestampOffset(existing.Timestamp);
            if (existingOffset == offset)
            {
                return FailTimeline(KeyboardTimelineResult.AmbiguousTimestamp);
            }

            minimum = Math.Min(minimum, existingOffset);
            maximum = Math.Max(maximum, existingOffset);
            if (existingOffset < offset)
            {
                insertAt++;
            }
        }

        if ((long)maximum - minimum >= TimestampHalfRange)
        {
            return FailTimeline(KeyboardTimelineResult.AmbiguousTimestamp);
        }

        _timestampedInputs.Insert(insertAt, input);
        var previousCaps = _checkpointCapsLock;
        var previousEnabled = _checkpointEnabled;
        var replayCaps = _checkpointCapsLock;
        var replayEnabled = _checkpointEnabled;
        var releaseHeld = false;
        for (var i = 0; i < _timestampedInputs.Count; i++)
        {
            var item = _timestampedInputs[i];
            ApplyInput(item, ref replayCaps, ref replayEnabled);
            if (i != insertAt)
            {
                ApplyInput(item, ref previousCaps, ref previousEnabled);
            }

            releaseHeld |= previousEnabled && !replayEnabled;
        }

        if (_timestampedInputs.Count > TimestampedHistoryCapacity)
        {
            var oldest = _timestampedInputs[0];
            ApplyInput(oldest, ref _checkpointCapsLock, ref _checkpointEnabled);
            _timestampAnchor = oldest.Timestamp;
            _hasTimestampCheckpoint = true;
            _timestampedInputs.RemoveAt(0);
        }

        ApplyTimestampedState(replayCaps, replayEnabled, releaseHeld);
        return KeyboardTimelineResult.Applied;
    }

    private int TimestampOffset(uint timestamp) => unchecked((int)(timestamp - _timestampAnchor));

    private static void ApplyInput(TimestampedInput input, ref bool? capsLock, ref bool enabled)
    {
        if (input.Kind is null)
        {
            enabled = !enabled;
        }
        else if (capsLock != input.CapsLock)
        {
            capsLock = input.CapsLock;
            enabled = input.CapsLock;
        }
    }

    private void ApplyTimestampedState(bool? capsLock, bool enabled, bool releaseHeld)
    {
        _applyingTimestampedHistory = true;
        try
        {
            if (releaseHeld)
            {
                ReleaseAll();
            }

            if (_observedCapsLock != capsLock)
            {
                _observedCapsLock = capsLock;
                CapsLockTransitionObserved?.Invoke(this, EventArgs.Empty);
            }

            IsEnabled = enabled;
        }
        finally
        {
            _applyingTimestampedHistory = false;
        }
    }

    private KeyboardTimelineResult FailTimeline(KeyboardTimelineResult result)
    {
        TimelineStatus = result;
        return result;
    }

    private void InvalidateTimestampedHistory()
    {
        if (_timestampedHistoryStarted && !_applyingTimestampedHistory && TimelineStatus == KeyboardTimelineResult.Applied)
        {
            TimelineStatus = KeyboardTimelineResult.UnsequencedChange;
        }
    }

    private readonly record struct TimestampedInput(uint Timestamp, CapsLockObservationKind? Kind, bool CapsLock);

    /// <summary>The octave of the A key, where C3 is middle C (note 60).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OctaveText))]
    public partial int Octave { get; set; } = DefaultOctave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VelocityText), nameof(VelocityFraction))]
    public partial int Velocity { get; set; } = DefaultVelocity;

    /// <summary>The name of the note on the A key, e.g. "C3".</summary>
    public string OctaveText => string.Create(CultureInfo.InvariantCulture, $"C{Octave}");

    public string VelocityText => Velocity.ToString(CultureInfo.InvariantCulture);

    /// <summary>Velocity as 0-1, for the meter.</summary>
    public double VelocityFraction => Velocity / 127.0;

    /// <summary>True while at least one key is sounding.</summary>
    public bool IsSounding => _held.Count > 0;

    /// <summary>The name of the most recently pressed note, or <see cref="NoNote"/>.</summary>
    [ObservableProperty]
    public partial string LastNoteText { get; set; } = NoNote;

    /// <summary>Shown as the last note before any key has been played.</summary>
    public const string NoNote = "–";

    /// <summary>Starts the note <paramref name="semitone"/> above the current octave's C. Repeats of a held key are ignored.</summary>
    public void Press(int semitone)
    {
        if (!IsEnabled || _held.ContainsKey(semitone))
        {
            return;
        }

        var note = ((Octave + 2) * 12) + semitone;
        if (note is < 0 or > 127)
        {
            return;
        }

        RefreshChannel();
        var status = (byte)Channel;
        _held[semitone] = ((byte)note, status);
        _provider.Send([(byte)(0x90 | status), (byte)note, (byte)Velocity]);
        LastNoteText = NoteName(note);
        OnPropertyChanged(nameof(IsSounding));
    }

    public void Release(int semitone)
    {
        if (!_held.Remove(semitone, out var held))
        {
            return;
        }

        _provider.Send([(byte)(0x80 | held.Channel), held.Note, 0]);
        OnPropertyChanged(nameof(IsSounding));
    }

    /// <summary>Stops every held note, e.g. when the window loses focus and key-ups would be lost.</summary>
    public void ReleaseAll()
    {
        if (_held.Count == 0)
        {
            return;
        }

        foreach (var held in _held.Values)
        {
            _provider.Send([(byte)(0x80 | held.Channel), held.Note, 0]);
        }

        _held.Clear();
        OnPropertyChanged(nameof(IsSounding));
    }

    public static string NoteName(int note) =>
        string.Create(CultureInfo.InvariantCulture, $"{NoteNames[note % 12]}{(note / 12) - 2}");

    [RelayCommand]
    private void Toggle() => _ = ToggleFromInput();

    [RelayCommand]
    private void OctaveDown() => Octave = Math.Max(MinOctave, Octave - 1);

    [RelayCommand]
    private void OctaveUp() => Octave = Math.Min(MaxOctave, Octave + 1);

    [RelayCommand]
    private void VelocityDown() => Velocity = Math.Max(1, Velocity - VelocityStep);

    [RelayCommand]
    private void VelocityUp() => Velocity = Math.Min(127, Velocity + VelocityStep);

    partial void OnIsEnabledChanged(bool value)
    {
        InvalidateTimestampedHistory();
        if (!value)
        {
            ReleaseAll();
            LastNoteText = NoNote;
        }
    }

    partial void OnVelocityChanged(int value)
    {
        if (value is < 1 or > 127)
        {
            Velocity = Math.Clamp(value, 1, 127);
        }
    }

    partial void OnOctaveChanged(int value)
    {
        if (value is < MinOctave or > MaxOctave)
        {
            Octave = Math.Clamp(value, MinOctave, MaxOctave);
        }
    }
}
