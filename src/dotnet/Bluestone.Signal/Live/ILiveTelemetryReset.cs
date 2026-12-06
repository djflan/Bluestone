namespace Bluestone.Signal.Live;

/// <summary>A live stage that requests a one-time reset of observations after it when it fails.</summary>
public interface ILiveTelemetryReset
{
    /// <summary>Consumes a pending output-telemetry reset request. Processing thread only.</summary>
    bool TakeTelemetryReset();
}
