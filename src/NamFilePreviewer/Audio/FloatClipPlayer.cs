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

/// <summary>One-shot or looping playback of a mono float clip through the selected ASIO or WASAPI output.</summary>
public sealed class FloatClipPlayer : IDisposable
{
    private readonly ClipPlaybackRoute _route;
    private readonly BackingTrackPlayer? _backing;
    private readonly object _gate = new();
    private WasapiOut? _wasapi;
    private AsioDevice? _asio;
    private RangeSampleProvider? _provider;
    private bool _looping;

    public FloatClipPlayer(ClipPlaybackRoute route, BackingTrackPlayer? backing = null)
    {
        _route = route ?? throw new ArgumentNullException(nameof(route));
        _backing = backing;
    }

    public bool IsPlaying
    {
        get
        {
            lock (_gate)
                return _wasapi is not null || _asio is not null;
        }
    }

    public bool IsLooping
    {
        get
        {
            lock (_gate)
                return _looping && (_wasapi is not null || _asio is not null);
        }
    }

    /// <summary>Raised when device playback ends (natural EOS or stop). May be off the UI thread.</summary>
    public event EventHandler? PlaybackStopped;

    public void Play(float[] samples, int sampleRate, int startIndex, int endIndexExclusive, bool loop = false)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        startIndex = Math.Clamp(startIndex, 0, samples.Length);
        endIndexExclusive = Math.Clamp(endIndexExclusive, startIndex, samples.Length);
        if (endIndexExclusive - startIndex < 1)
            return;

        Stop();

        var mono = new RangeSampleProvider(samples, sampleRate, startIndex, endIndexExclusive, loop);
        lock (_gate)
        {
            _provider = mono;
            _looping = loop;
        }

        if (_route.UseAsio)
            StartAsio(mono, loop);
        else
            StartWasapi(mono);
    }

    /// <summary>
    /// While looping, retarget the selection and seek to the new start.
    /// No-op when not in loop playback.
    /// </summary>
    public void UpdateLoopRange(int startIndex, int endIndexExclusive)
    {
        lock (_gate)
        {
            if (!_looping || _provider is null)
                return;
            _provider.RestartRange(startIndex, endIndexExclusive);
        }
    }

    private void StartAsio(ISampleProvider mono, bool loop)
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
                ISampleProvider src = _backing is null
                    ? mono
                    : new MonoPlusBackingProvider(mono, _backing);
                wave = new SampleToWaveProvider(src);
            }
            else
            {
                outputs = [left, right];
                ISampleProvider stereo = _backing is null
                    ? new MonoToStereoSampleProvider(mono)
                    : new MonoPlusBackingStereoProvider(mono, _backing);
                wave = new SampleToWaveProvider(stereo);
            }

            device.InitPlayback(new AsioPlaybackOptions
            {
                Source = wave,
                OutputChannels = outputs,
                AutoStopOnEndOfStream = !loop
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
        ISampleProvider stereo = _backing is null
            ? new MonoToStereoSampleProvider(mono)
            : new MonoPlusBackingStereoProvider(mono, _backing);
        var wave = new SampleToWaveProvider(stereo);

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
            _provider = null;
            _looping = false;
        }

        if (device is null)
            return;

        try { device.Stopped -= OnAsioStopped; } catch { /* ignore */ }
        try { device.Dispose(); } catch { /* ignore */ }
        PlaybackStopped?.Invoke(this, EventArgs.Empty);
    }

    private void ClearWasapi(WasapiOut output)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_wasapi, output))
                return;
            _wasapi = null;
            _provider = null;
            _looping = false;
        }

        try { output.Dispose(); } catch { /* ignore */ }
        PlaybackStopped?.Invoke(this, EventArgs.Empty);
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
            _provider = null;
            _looping = false;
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
        private readonly bool _loop;
        private readonly object _rangeGate = new();
        private int _start;
        private int _end;
        private int _pos;

        public RangeSampleProvider(float[] samples, int sampleRate, int start, int endExclusive, bool loop)
        {
            _samples = samples;
            _loop = loop;
            _start = start;
            _pos = start;
            _end = endExclusive;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public void RestartRange(int start, int endExclusive)
        {
            start = Math.Clamp(start, 0, _samples.Length);
            endExclusive = Math.Clamp(endExclusive, start, _samples.Length);
            if (endExclusive - start < 1)
                return;

            lock (_rangeGate)
            {
                _start = start;
                _end = endExclusive;
                _pos = start;
            }
        }

        public int Read(Span<float> buffer)
        {
            lock (_rangeGate)
            {
                if (_end <= _start)
                    return 0;

                if (!_loop)
                {
                    var available = _end - _pos;
                    if (available <= 0)
                        return 0;

                    var toCopy = Math.Min(buffer.Length, available);
                    _samples.AsSpan(_pos, toCopy).CopyTo(buffer);
                    _pos += toCopy;
                    return toCopy;
                }

                var written = 0;
                while (written < buffer.Length)
                {
                    if (_pos >= _end)
                        _pos = _start;

                    var available = _end - _pos;
                    if (available <= 0)
                        break;

                    var toCopy = Math.Min(buffer.Length - written, available);
                    _samples.AsSpan(_pos, toCopy).CopyTo(buffer.Slice(written, toCopy));
                    _pos += toCopy;
                    written += toCopy;
                }

                return written;
            }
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

    /// <summary>Mono clip + mono-downmix backing.</summary>
    private sealed class MonoPlusBackingProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly BackingTrackPlayer _backing;

        public MonoPlusBackingProvider(ISampleProvider source, BackingTrackPlayer backing)
        {
            if (source.WaveFormat.Channels != 1)
                throw new ArgumentException("Source must be mono.", nameof(source));
            _source = source;
            _backing = backing;
            WaveFormat = source.WaveFormat;
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            var read = _source.Read(buffer);
            if (read <= 0)
                return 0;
            _backing.MixAddMono(buffer[..read], WaveFormat.SampleRate);
            return read;
        }
    }

    /// <summary>Mono clip duplicated to stereo, plus stereo backing.</summary>
    private sealed class MonoPlusBackingStereoProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly BackingTrackPlayer _backing;
        private float[] _monoScratch = new float[1024];
        private float[] _left = new float[1024];
        private float[] _right = new float[1024];

        public MonoPlusBackingStereoProvider(ISampleProvider source, BackingTrackPlayer backing)
        {
            if (source.WaveFormat.Channels != 1)
                throw new ArgumentException("Source must be mono.", nameof(source));
            _source = source;
            _backing = backing;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            var framesWanted = buffer.Length / 2;
            if (framesWanted <= 0)
                return 0;

            if (_monoScratch.Length < framesWanted)
            {
                _monoScratch = new float[framesWanted];
                _left = new float[framesWanted];
                _right = new float[framesWanted];
            }

            var read = _source.Read(_monoScratch.AsSpan(0, framesWanted));
            if (read <= 0)
                return 0;

            var left = _left.AsSpan(0, read);
            var right = _right.AsSpan(0, read);
            for (var i = 0; i < read; i++)
            {
                var s = _monoScratch[i];
                left[i] = s;
                right[i] = s;
            }

            _backing.MixAddStereo(left, right, WaveFormat.SampleRate);

            for (var i = 0; i < read; i++)
            {
                buffer[i * 2] = left[i];
                buffer[i * 2 + 1] = right[i];
            }

            return read * 2;
        }
    }
}
