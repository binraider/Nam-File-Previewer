using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // WasapiOut obsolete; fine for backing-only path

namespace NamFilePreviewer.Audio;

/// <summary>
/// Plays only the backing track through the selected ASIO/WASAPI outputs when
/// the monitor/oneshot engines are not holding the device.
/// </summary>
public sealed class BackingOnlyOutput : IDisposable
{
    private readonly ClipPlaybackRoute _route;
    private readonly BackingTrackPlayer _backing;
    private readonly object _gate = new();
    private WasapiOut? _wasapi;
    private AsioDevice? _asio;

    public BackingOnlyOutput(ClipPlaybackRoute route, BackingTrackPlayer backing)
    {
        _route = route ?? throw new ArgumentNullException(nameof(route));
        _backing = backing ?? throw new ArgumentNullException(nameof(backing));
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _wasapi is not null || _asio is not null;
        }
    }

    public void Start(int sampleRate = 48000)
    {
        if (sampleRate <= 0)
            sampleRate = 48000;

        Stop();

        var provider = new BackingSampleProvider(_backing, sampleRate);

        if (_route.UseAsio)
            StartAsio(provider);
        else
            StartWasapi(provider);
    }

    private void StartAsio(BackingSampleProvider mono)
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
                wave = new SampleToWaveProvider(new StereoFromBackingProvider(_backing, mono.WaveFormat.SampleRate));
            }

            device.InitPlayback(new AsioPlaybackOptions
            {
                Source = wave,
                OutputChannels = outputs,
                AutoStopOnEndOfStream = false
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

    private void StartWasapi(BackingSampleProvider mono)
    {
        if (string.IsNullOrWhiteSpace(_route.WasapiRenderId))
            throw new InvalidOperationException("Select a WASAPI playback device in the main window.");

        var stereo = new StereoFromBackingProvider(_backing, mono.WaveFormat.SampleRate);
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

    /// <summary>Mono silence + mono-downmix backing (for single ASIO out).</summary>
    private sealed class BackingSampleProvider : ISampleProvider
    {
        private readonly BackingTrackPlayer _backing;

        public BackingSampleProvider(BackingTrackPlayer backing, int sampleRate)
        {
            _backing = backing;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            buffer.Clear();
            _backing.MixAddMono(buffer, WaveFormat.SampleRate);
            // Keep streaming silence so ASIO does not auto-stop when the track ends.
            return buffer.Length;
        }
    }

    /// <summary>Stereo silence + stereo backing.</summary>
    private sealed class StereoFromBackingProvider : ISampleProvider
    {
        private readonly BackingTrackPlayer _backing;
        private float[] _left = new float[1024];
        private float[] _right = new float[1024];

        public StereoFromBackingProvider(BackingTrackPlayer backing, int sampleRate)
        {
            _backing = backing;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            var frames = buffer.Length / 2;
            if (frames <= 0)
                return 0;

            if (_left.Length < frames)
            {
                _left = new float[frames];
                _right = new float[frames];
            }

            var left = _left.AsSpan(0, frames);
            var right = _right.AsSpan(0, frames);
            left.Clear();
            right.Clear();
            _backing.MixAddStereo(left, right, WaveFormat.SampleRate);

            for (var i = 0; i < frames; i++)
            {
                buffer[i * 2] = left[i];
                buffer[i * 2 + 1] = right[i];
            }

            return frames * 2;
        }
    }
}
