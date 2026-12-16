using NAudio.Nam;

namespace NamFilePreviewer.Audio;

public interface IMonitorEngine : IDisposable
{
    bool IsRunning { get; }
    string BackendName { get; }
    string StatusText { get; }
    event EventHandler? StatusChanged;

    void Start();
    void Stop();
    void SetProcessor(NamProcessor? processor);
    /// <summary>Linear output gain after NAM (1 = unity). Safe to call while running.</summary>
    void SetOutputGain(float linearGain);
}
