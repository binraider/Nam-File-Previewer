using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // WasapiOut obsolete; fine for short sample preview

namespace NamFilePreviewer.Audio;

/// <summary>Where sample-editor preview should play — matches the main window device selection.</summary>
public sealed record ClipPlaybackRoute(
    bool UseAsio,
    string? AsioDriverName,
    int AsioOutputLeft,
    int AsioOutputRight,
    string? WasapiRenderId);

/// <summary>One-shot playback of a mono float clip through the selected ASIO or WASAPI output.</summary>
public sealed class FloatClipPlayer : IDisposable
{
    private readonly ClipPlaybackRoute _route;
    private readonly object _gate = new();
    private WasapiOut? _wasapi;
    private AsioDevice? _asio;

    public FloatClipPlayer(ClipPlaybackRoute route)
    {
        _route = route ?? throw new ArgumentNullException(nameof(route));
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
                return _wasapi is not null || _asio is not null;
        }
    }

    public void Play(float[] samples, int sampleRate, int startIndex, int endIndexExclusive)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        startIndex = Math.Clamp(startIndex, 0, samples.Length);
        endIndexExclusive = Math.Clamp(endIndexExclusive, startIndex, samples.Length);
        if (endIndexExclusive - startIndex < 1)
            return;

        Stop();

        var mono = new RangeSampleProvider(samples, sampleRate, startIndex, endIndexExclusive);

        if (_route.UseAsio)
            StartAsio(mono);
        else
            StartWasapi(mono);
    }

    private void StartAsio(ISampleProvider mono)
    {
        if (string.IsNullOrWhiteSpace(_route.AsioDriverName))
            throw new InvalidOperationException("Select an ASIO driver in the main window.");

        var device = AsioDevice.Open(_route.AsioDriverName);
        try
        {
            var caps = device.Capabilities;
            var left = _route.AsioOutputLeft;
            var right = _route.AsioOutputRight;
            if (left < 0 || left >= caps.NbOutputChannels)
                throw new InvalidOperationException($"ASIO output L {left} is out of range.");
            if (right < 0 || right >= caps.NbOutputChannels)
                throw new InvalidOperationException($"ASIO output R {right} is out of range.");

            int[] outputs;
            IWaveProvider wave;
            if (left == right)
            {
                outputs = [left];
                wave = new SampleToWaveProvider(mono);
            }
            else
            {
                outputs = [left, right];
                wave = new SampleToWaveProvider(new MonoToStereoSampleProvider(mono));
            }

            device.InitPlayback(new AsioPlaybackOptions
            {
                Source = wave,
                OutputChannels = outputs,
                AutoStopOnEndOfStream = true
            });
            device.Stopped += OnAsioStopped;
            device.Start();

            lock (_gate)
                _asio = device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private void StartWasapi(ISampleProvider mono)
    {
        if (string.IsNullOrWhiteSpace(_route.WasapiRenderId))
            throw new InvalidOperationException("Select a WASAPI playback device in the main window.");

        // Stereo so shared-mode devices that expect 2ch still get the DI on both sides.
        var wave = new SampleToWaveProvider(new MonoToStereoSampleProvider(mono));

        using var enumerator = new MMDeviceEnumerator();
        var render = enumerator.GetDevice(_route.WasapiRenderId);
        var output = new WasapiOut(render, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
        output.PlaybackStopped += (_, _) => ClearWasapi(output);

        lock (_gate)
        {
            _wasapi = output;
            output.Init(wave);
            output.Play();
        }
    }

    private void OnAsioStopped(object? sender, StoppedEventArgs e)
    {
        AsioDevice? device;
        lock (_gate)
        {
            device = _asio;
            _asio = null;
        }

        if (device is null)
            return;

        try { device.Stopped -= OnAsioStopped; } catch { /* ignore */ }
        try { device.Dispose(); } catch { /* ignore */ }
    }

    private void ClearWasapi(WasapiOut output)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_wasapi, output))
                return;
            _wasapi = null;
        }

        try { output.Dispose(); } catch { /* ignore */ }
    }

    public void Stop()
    {
        WasapiOut? wasapi;
        AsioDevice? asio;
        lock (_gate)
        {
            wasapi = _wasapi;
            asio = _asio;
            _wasapi = null;
            _asio = null;
        }

        if (wasapi is not null)
        {
            try { wasapi.Stop(); } catch { /* ignore */ }
            try { wasapi.Dispose(); } catch { /* ignore */ }
        }

        if (asio is not null)
        {
            try { asio.Stopped -= OnAsioStopped; } catch { /* ignore */ }
            try
            {
                if (asio.State == AsioDeviceState.Running)
                    asio.Stop();
            }
            catch { /* ignore */ }
            try { asio.Dispose(); } catch { /* ignore */ }
        }
    }

    public void Dispose() => Stop();

    private sealed class RangeSampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private readonly int _end;
        private int _pos;

        public RangeSampleProvider(float[] samples, int sampleRate, int start, int endExclusive)
        {
            _samples = samples;
            _pos = start;
            _end = endExclusive;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            var available = _end - _pos;
            if (available <= 0)
                return 0;

            var toCopy = Math.Min(buffer.Length, available);
            _samples.AsSpan(_pos, toCopy).CopyTo(buffer);
            _pos += toCopy;
            return toCopy;
        }
    }

    /// <summary>Duplicates mono frames to stereo interleaved floats for ASIO L/R outs.</summary>
    private sealed class MonoToStereoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private float[] _monoScratch = new float[1024];

        public MonoToStereoSampleProvider(ISampleProvider source)
        {
            if (source.WaveFormat.Channels != 1)
                throw new ArgumentException("Source must be mono.", nameof(source));
            _source = source;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            // buffer holds interleaved L,R floats; request half as many mono frames.
            var framesWanted = buffer.Length / 2;
            if (framesWanted <= 0)
                return 0;

            if (_monoScratch.Length < framesWanted)
                _monoScratch = new float[framesWanted];

            var read = _source.Read(_monoScratch.AsSpan(0, framesWanted));
            if (read <= 0)
                return 0;

            for (var i = 0; i < read; i++)
            {
                var s = _monoScratch[i];
                buffer[i * 2] = s;
                buffer[i * 2 + 1] = s;
            }

            return read * 2;
        }
    }
}
