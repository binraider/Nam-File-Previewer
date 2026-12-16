using NAudio.CoreAudioApi;
using NAudio.Wave;

#pragma warning disable CS0618

namespace NamFilePreviewer.Audio;

/// <summary>
/// Records mono float from ASIO or WASAPI until stop or max duration.
/// Monitoring must be stopped before opening the device.
/// </summary>
public sealed class SampleRecorder : IDisposable
{
    private readonly List<float> _samples = new();
    private readonly object _gate = new();
    private AsioDevice? _asio;
    private WasapiCapture? _wasapi;
    private int _sampleRate = 48000;
    private int _maxSamples;
    private bool _recording;
    private bool _hitMax;

    public bool IsRecording => _recording;
    public int SampleRate => _sampleRate;
    public double RecordedSeconds
    {
        get { lock (_gate) return _samples.Count / (double)Math.Max(1, _sampleRate); }
    }

    public event EventHandler? ProgressChanged;
    public event EventHandler? MaxReached;

    public void StartAsio(string driverName, int inputChannel, int sampleRate, double maxSeconds)
    {
        StopInternal(keepSamples: false);
        _sampleRate = sampleRate;
        _maxSamples = Math.Max(1, (int)(sampleRate * maxSeconds));
        _hitMax = false;

        var device = AsioDevice.Open(driverName);
        try
        {
            if (inputChannel < 0 || inputChannel >= device.Capabilities.NbInputChannels)
                throw new InvalidOperationException($"Input channel {inputChannel} out of range.");

            device.InitRecording(new AsioRecordingOptions
            {
                InputChannels = [inputChannel],
                SampleRate = sampleRate
            });
            device.AudioCaptured += OnAsioAudio;
            device.Start();
            _asio = device;
            _recording = true;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public void StartWasapi(string captureDeviceId, int sampleRate, double maxSeconds)
    {
        StopInternal(keepSamples: false);
        _sampleRate = sampleRate;
        _maxSamples = Math.Max(1, (int)(sampleRate * maxSeconds));
        _hitMax = false;

        using var enumerator = new MMDeviceEnumerator();
        var captureDevice = enumerator.GetDevice(captureDeviceId);
        var capture = new WasapiCapture(captureDevice) { ShareMode = AudioClientShareMode.Shared };
        try
        {
            capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }
        catch
        {
            // Keep device default format; convert in callback.
        }

        capture.DataAvailable += OnWasapiData;
        capture.StartRecording();
        _wasapi = capture;
        _recording = true;
    }

    public GuitarSample? StopAndCreateSample(bool trimSilence = true)
    {
        StopInternal(keepSamples: true);
        lock (_gate)
        {
            if (_samples.Count < _sampleRate / 20) // < 50 ms
                return null;
            return new GuitarSample(_samples.ToArray(), _sampleRate, trimSilence: trimSilence);
        }
    }

    public void Cancel() => StopInternal(keepSamples: false);

    private void OnAsioAudio(object? sender, AsioAudioCapturedEventArgs e)
    {
        Append(e.GetChannel(0));
    }

    private void OnWasapiData(object? sender, WaveInEventArgs e)
    {
        if (_wasapi is null || e.BytesRecorded <= 0)
            return;
        var format = _wasapi.WaveFormat;
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0)
            return;
        var frames = e.BytesRecorded / (bytesPerSample * format.Channels);
        if (frames <= 0)
            return;
        var mono = new float[frames];
        ConvertToMonoFloat(e.Buffer, format, mono);
        Append(mono);
    }

    private void Append(ReadOnlySpan<float> block)
    {
        var reachedMax = false;
        lock (_gate)
        {
            if (!_recording)
                return;
            var room = _maxSamples - _samples.Count;
            if (room <= 0)
            {
                _recording = false;
                reachedMax = true;
            }
            else
            {
                var take = Math.Min(room, block.Length);
                for (var i = 0; i < take; i++)
                    _samples.Add(block[i]);
                if (_samples.Count >= _maxSamples)
                {
                    _recording = false;
                    reachedMax = true;
                }
            }
        }

        ProgressChanged?.Invoke(this, EventArgs.Empty);
        if (reachedMax && !_hitMax)
        {
            _hitMax = true;
            // Detach devices off the audio thread.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                StopInternal(keepSamples: true);
                MaxReached?.Invoke(this, EventArgs.Empty);
            });
        }
    }

    private void StopInternal(bool keepSamples)
    {
        _recording = false;
        if (_asio is not null)
        {
            try { _asio.AudioCaptured -= OnAsioAudio; } catch { /* ignore */ }
            try { if (_asio.State == AsioDeviceState.Running) _asio.Stop(); } catch { /* ignore */ }
            _asio.Dispose();
            _asio = null;
        }
        if (_wasapi is not null)
        {
            _wasapi.DataAvailable -= OnWasapiData;
            try { _wasapi.StopRecording(); } catch { /* ignore */ }
            _wasapi.Dispose();
            _wasapi = null;
        }
        if (!keepSamples)
        {
            lock (_gate) _samples.Clear();
        }
    }

    private static void ConvertToMonoFloat(byte[] source, WaveFormat format, Span<float> dest)
    {
        var channels = format.Channels;
        var frames = dest.Length;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            for (var i = 0; i < frames; i++)
            {
                float sum = 0;
                for (var ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToSingle(source, (i * channels + ch) * 4);
                dest[i] = sum / channels;
            }
            return;
        }
        if (format.BitsPerSample == 16)
        {
            for (var i = 0; i < frames; i++)
            {
                float sum = 0;
                for (var ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToInt16(source, (i * channels + ch) * 2) / 32768f;
                dest[i] = sum / channels;
            }
            return;
        }
        if (format.BitsPerSample == 24)
        {
            for (var i = 0; i < frames; i++)
            {
                float sum = 0;
                for (var ch = 0; ch < channels; ch++)
                {
                    var offset = (i * channels + ch) * 3;
                    var sample = source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16);
                    if ((sample & 0x800000) != 0)
                        sample |= unchecked((int)0xFF000000);
                    sum += sample / 8388608f;
                }
                dest[i] = sum / channels;
            }
            return;
        }
        dest.Clear();
    }

    public void Dispose() => Cancel();
}
