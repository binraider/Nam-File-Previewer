using NAudio.Nam;

namespace NamFilePreviewer.Audio;

public interface IMonitorEngine : IDisposable
{
    bool IsRunning { get; }
    bool IsLoopMode { get; }
    string BackendName { get; }
    string StatusText { get; }
    event EventHandler? StatusChanged;

    /// <summary>Raised (possibly off the UI thread) each time the guitar sample finishes one full pass.</summary>
    event EventHandler? LoopPassCompleted;

    void Start();
    void Stop();
    void SetProcessor(NamProcessor? processor);
    /// <summary>Linear output gain after NAM (1 = unity). Safe to call while running.</summary>
    void SetOutputGain(float linearGain);
    /// <summary>Seek loop playback to the start of the sample. No-op in live mode.</summary>
    void ResetLoopPosition();
    /// <summary>Optional MP3/backing mix source summed into the output bus.</summary>
    void SetBackingTrack(BackingTrackPlayer? backing);
}
