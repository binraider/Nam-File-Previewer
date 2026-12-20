using NAudio.CoreAudioApi;
using NAudio.Nam;
using NAudio.Wave;

#pragma warning disable CS0618 // WasapiCapture/WasapiOut obsolete; fine for MVP fallback path

namespace NamFilePreviewer.Audio;

/// <summary>
/// Shared-mode WASAPI: live capture→NAM→playback, or loop→NAM→playback.
/// </summary>
public sealed class WasapiMonitorEngine : IMonitorEngine
{
    private readonly string _captureDeviceId;
    private readonly string _renderDeviceId;
    private readonly int _sampleRate;
    private readonly GuitarSample? _loop;

    private WasapiCapture? _capture;
    private WasapiOut? _playback;
    private BufferedWaveProvider? _buffer;
    private WaveFormat? _floatMono;
    private NamProcessor? _processor;
    private BackingTrackPlayer? _backing;
    private float _outputGain = 1f;
    private float[]? _scratchIn;
    private float[]? _scratchOut;
    private int _loopPosition;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private string _status = "Stopped";
    private readonly object _gate = new();
    private byte[] _byteScratch = new byte[8192 * 4];

    public WasapiMonitorEngine(
        string captureDeviceId,
        string renderDeviceId,
        int sampleRate = 48000,
        GuitarSample? loopSource = null)
    {
        _captureDeviceId = captureDeviceId;
        _renderDeviceId = renderDeviceId;
        _sampleRate = sampleRate;
        _loop = loopSource;
    }

    public bool IsRunning => _playback is not null;
    public bool IsLoopMode => _loop is not null;
    public string BackendName => _loop is null ? "WASAPI (shared)" : "WASAPI loop";
    public string StatusText => _status;
    public event EventHandler? StatusChanged;
    public event EventHandler? LoopPassCompleted;

    public void ResetLoopPosition()
    {
        lock (_gate)
            _loopPosition = 0;
    }

    public void SetProcessor(NamProcessor? processor)
    {
        Interlocked.Exchange(ref _processor, processor);
    }

    public void SetOutputGain(float linearGain)
    {
        Volatile.Write(ref _outputGain, linearGain);
    }

    public void SetBackingTrack(BackingTrackPlayer? backing)
    {
        Interlocked.Exchange(ref _backing, backing);
    }

    public void Start()
    {
        Stop();
        _loopPosition = 0;

        using var enumerator = new MMDeviceEnumerator();
        var renderDevice = enumerator.GetDevice(_renderDeviceId);

        _floatMono = WaveFormat.CreateIeeeFloatWaveFormat(_sampleRate, 1);
        _buffer = new BufferedWaveProvider(_floatMono, TimeSpan.FromMilliseconds(400))
        {
            DiscardOnBufferOverflow = true
        };

        _playback = new WasapiOut(renderDevice, AudioClientShareMode.Shared, true, 40);
        _playback.Init(_buffer);
        _playback.Play();

        if (_loop is not null)
        {
            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => LoopFeed(_loopCts.Token));
            SetStatus($"Running loop {_loop.DurationSeconds:0.0}s @ {_sampleRate} Hz (WASAPI)");
            return;
        }

        var captureDevice = enumerator.GetDevice(_captureDeviceId);
        _capture = new WasapiCapture(captureDevice) { ShareMode = AudioClientShareMode.Shared };
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();
        SetStatus($"Running live shared WASAPI @ {_sampleRate} Hz (higher latency than ASIO)");
    }

    public void Stop()
    {
        lock (_gate)
        {
            _loopCts?.Cancel();
            try { _loopTask?.Wait(500); } catch { /* ignore */ }
            _loopCts?.Dispose();
            _loopCts = null;
            _loopTask = null;

            if (_capture is not null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                try { _capture.StopRecording(); } catch { /* ignore */ }
                _capture.Dispose();
                _capture = null;
            }

            if (_playback is not null)
            {
                try { _playback.Stop(); } catch { /* ignore */ }
                _playback.Dispose();
                _playback = null;
            }

            _buffer = null;
            _floatMono = null;
            SetStatus("Stopped");
        }
    }

    private void LoopFeed(CancellationToken token)
    {
        var loop = _loop!;
        const int block = 256;
        var input = new float[block];
        var output = new float[block];
        while (!token.IsCancellationRequested)
        {
            var buffer = _buffer;
            if (buffer is null)
                break;

            // Keep a little audio queued without overflowing.
            if (buffer.BufferedDuration > TimeSpan.FromMilliseconds(150))
            {
                Thread.Sleep(5);
                continue;
            }

            int wraps;
            lock (_gate)
                wraps = loop.ReadLoop(input, ref _loopPosition);
            if (wraps > 0)
                LoopPassCompleted?.Invoke(this, EventArgs.Empty);

            var processor = Volatile.Read(ref _processor);
            if (processor is null)
                input.CopyTo(output, 0);
            else
            {
                processor.Process(input, output);
                var gain = Volatile.Read(ref _outputGain);
                if (gain != 1f)
                {
                    for (var i = 0; i < block; i++)
                        output[i] *= gain;
                }
            }

            Volatile.Read(ref _backing)?.MixAddMono(output.AsSpan(0, block), _sampleRate);
            PushFloat(buffer, output);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var capture = _capture;
        var buffer = _buffer;
        if (capture is null || buffer is null || e.BytesRecorded <= 0)
            return;

        var format = capture.WaveFormat;
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0)
            return;

        var frames = e.BytesRecorded / (bytesPerSample * format.Channels);
        if (frames <= 0)
            return;

        EnsureScratch(frames);
        ConvertToMonoFloat(e.Buffer, format, _scratchIn!.AsSpan(0, frames));

        var processor = Volatile.Read(ref _processor);
        var outSpan = _scratchOut!.AsSpan(0, frames);
        if (processor is null)
        {
            _scratchIn.AsSpan(0, frames).CopyTo(outSpan);
        }
        else
        {
            processor.Process(_scratchIn.AsSpan(0, frames), outSpan);
            var gain = Volatile.Read(ref _outputGain);
            if (gain != 1f)
            {
                for (var i = 0; i < frames; i++)
                    outSpan[i] *= gain;
            }
        }

        Volatile.Read(ref _backing)?.MixAddMono(outSpan, _sampleRate);
        PushFloat(buffer, outSpan);
    }

    private void PushFloat(BufferedWaveProvider buffer, ReadOnlySpan<float> samples)
    {
        var byteCount = samples.Length * 4;
        EnsureByteScratch(byteCount);
        for (var i = 0; i < samples.Length; i++)
        {
            var bits = BitConverter.SingleToInt32Bits(samples[i]);
            var o = i * 4;
            _byteScratch[o] = (byte)bits;
            _byteScratch[o + 1] = (byte)(bits >> 8);
            _byteScratch[o + 2] = (byte)(bits >> 16);
            _byteScratch[o + 3] = (byte)(bits >> 24);
        }
        buffer.AddSamples(_byteScratch, 0, byteCount);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        SetStatus(e.Exception is null ? "Stopped" : $"Stopped: {e.Exception.Message}");
    }

    private void EnsureScratch(int frames)
    {
        if (_scratchIn is null || _scratchIn.Length < frames)
            _scratchIn = new float[frames];
        if (_scratchOut is null || _scratchOut.Length < frames)
            _scratchOut = new float[frames];
    }

    private void EnsureByteScratch(int bytes)
    {
        if (_byteScratch.Length < bytes)
            _byteScratch = new byte[bytes];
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

    private void SetStatus(string text)
    {
        _status = text;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
