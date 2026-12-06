namespace Bluestone.Signal.Live;

/// <summary>A live stage that resets source-note provenance when its route binds to a different source.</summary>
public interface ILiveSourceVersionReset
{
    /// <summary>Forgets the source generation and note counts. Processing thread only.</summary>
    void ResetSourceVersion();
}
