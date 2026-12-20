using System.IO;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace NamFilePreviewer.Audio;

/// <summary>
/// Decoded MP3 (or other MF-supported) backing track mixed into the monitor/oneshot output.
/// Thread-safe for audio-callback reads; load/decode happens off the RT path.
/// </summary>
public sealed class BackingTrackPlayer : IDisposable
{
    private readonly object _gate = new();
    private float[]? _interleaved; // stereo interleaved at _sourceRate
    private int _sourceRate;
    private int _frameCount;
    private double _framePos;
    /// <summary>0 = stopped, 1 = playing, 2 = paused (position frozen).</summary>
    private int _state;
    private float _volume = 0.7f;
    private string? _filePath;
    private string? _fileName;
    private static int _mfStarted;

    private const int StateStopped = 0;
    private const int StatePlaying = 1;
    private const int StatePaused = 2;

    public string? FilePath
    {
        get { lock (_gate) return _filePath; }
    }

    public string? FileName
    {
        get { lock (_gate) return _fileName; }
    }

    public bool HasFile
    {
        get { lock (_gate) return _interleaved is not null && _frameCount > 0; }
    }

    public bool IsPlaying => Volatile.Read(ref _state) == StatePlaying;

    public bool IsPaused => Volatile.Read(ref _state) == StatePaused;

    /// <summary>Playing or paused (Stop should be available; position may be mid-track).</summary>
    public bool IsActive
    {
        get
        {
            var s = Volatile.Read(ref _state);
            return s == StatePlaying || s == StatePaused;
        }
    }

    /// <summary>Linear gain 0..1 (and a little above). Safe while playing.</summary>
    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0f, 1.5f));
    }

    /// <summary>Raised on a thread-pool thread when playback reaches the end.</summary>
    public event EventHandler? PlaybackEnded;

    public void Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("MP3 file not found.", path);

        EnsureMediaFoundation();

        float[] interleaved;
        int sampleRate;
        int frames;

        using (var reader = new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings
        {
            RequestFloatOutput = true,
            RepositionInRead = false,
            SingleReaderObject = true
        }))
        {
            var provider = reader.ToSampleProvider();
            var format = provider.WaveFormat;
            sampleRate = format.SampleRate;
            var channels = format.Channels;
            if (sampleRate <= 0 || channels < 1)
                throw new InvalidOperationException("Unsupported MP3 format.");

            // Cap decode length (~30 min stereo float ≈ 600 MB); reject absurd files.
            var estimatedFrames = reader.Length > 0
                ? reader.Length / (format.BitsPerSample / 8 * channels)
                : sampleRate * 60L * 30;
            if (estimatedFrames > sampleRate * 60L * 45)
                throw new InvalidOperationException("MP3 is too long to load into memory (max ~45 minutes).");

            var monoOrInterleaved = new List<float>(checked((int)Math.Min(estimatedFrames * channels, int.MaxValue / 4)));
            var scratch = new float[Math.Max(4096, sampleRate)];
            int read;
            while ((read = provider.Read(scratch.AsSpan())) > 0)
            {
                for (var i = 0; i < read; i++)
                    monoOrInterleaved.Add(scratch[i]);
            }

            if (monoOrInterleaved.Count < channels)
                throw new InvalidOperationException("MP3 decoded to empty audio.");

            if (channels == 1)
            {
                frames = monoOrInterleaved.Count;
                interleaved = new float[frames * 2];
                for (var i = 0; i < frames; i++)
                {
                    var s = monoOrInterleaved[i];
                    interleaved[i * 2] = s;
                    interleaved[i * 2 + 1] = s;
                }
            }
            else
            {
                // Downmix extras to stereo if needed.
                frames = monoOrInterleaved.Count / channels;
                interleaved = new float[frames * 2];
                for (var i = 0; i < frames; i++)
                {
                    float l = 0, r = 0;
                    if (channels == 2)
                    {
                        l = monoOrInterleaved[i * 2];
                        r = monoOrInterleaved[i * 2 + 1];
                    }
                    else
                    {
                        for (var ch = 0; ch < channels; ch++)
                        {
                            var s = monoOrInterleaved[i * channels + ch];
                            if (ch == 0) l = s;
                            else if (ch == 1) r = s;
                            else
                            {
                                l += s * 0.5f;
                                r += s * 0.5f;
                            }
                        }
                    }
                    interleaved[i * 2] = l;
                    interleaved[i * 2 + 1] = r;
                }
            }
        }

        lock (_gate)
        {
            _interleaved = interleaved;
            _sourceRate = sampleRate;
            _frameCount = frames;
            _framePos = 0;
            _filePath = path;
            _fileName = Path.GetFileName(path);
            Volatile.Write(ref _state, StateStopped);
        }
    }

    public void Play(bool fromStart = true)
    {
        lock (_gate)
        {
            if (_interleaved is null || _frameCount <= 0)
                throw new InvalidOperationException("Select an MP3 first.");
            if (fromStart)
                _framePos = 0;
            Volatile.Write(ref _state, StatePlaying);
        }
    }

    /// <summary>Freeze at the current position. No-op unless currently playing.</summary>
    public void Pause()
    {
        Interlocked.CompareExchange(ref _state, StatePaused, StatePlaying);
    }

    /// <summary>Continue from the frozen position. No-op unless currently paused.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_interleaved is null || _frameCount <= 0)
                throw new InvalidOperationException("Select an MP3 first.");
            if (Volatile.Read(ref _state) != StatePaused)
                return;
            Volatile.Write(ref _state, StatePlaying);
        }
    }

    public void Stop()
    {
        Volatile.Write(ref _state, StateStopped);
        lock (_gate)
            _framePos = 0;
    }

    public void Clear()
    {
        Stop();
        lock (_gate)
        {
            _interleaved = null;
            _sourceRate = 0;
            _frameCount = 0;
            _filePath = null;
            _fileName = null;
        }
    }

    /// <summary>Add volume-scaled backing into a mono bus (L+R average), soft-clipping the sum.</summary>
    public void MixAddMono(Span<float> mono, int destSampleRate)
    {
        if (Volatile.Read(ref _state) != StatePlaying || destSampleRate <= 0)
            return;

        float[]? data;
        int sourceRate;
        int frameCount;
        double pos;
        lock (_gate)
        {
            data = _interleaved;
            sourceRate = _sourceRate;
            frameCount = _frameCount;
            pos = _framePos;
        }

        if (data is null || frameCount <= 0 || sourceRate <= 0)
            return;

        var volume = Volatile.Read(ref _volume);
        var step = sourceRate / (double)destSampleRate;
        var ended = false;

        for (var i = 0; i < mono.Length; i++)
        {
            if (pos >= frameCount - 1)
            {
                ended = true;
                break;
            }

            var i0 = (int)pos;
            var frac = (float)(pos - i0);
            var i1 = Math.Min(i0 + 1, frameCount - 1);
            var l = data[i0 * 2] + (data[i1 * 2] - data[i0 * 2]) * frac;
            var r = data[i0 * 2 + 1] + (data[i1 * 2 + 1] - data[i0 * 2 + 1]) * frac;
            mono[i] = SoftClip(mono[i] + (l + r) * 0.5f * volume);
            pos += step;
        }

        CommitPosition(pos, ended);
    }

    /// <summary>Add volume-scaled stereo backing into L/R buses, soft-clipping each sum.</summary>
    public void MixAddStereo(Span<float> left, Span<float> right, int destSampleRate)
    {
        if (Volatile.Read(ref _state) != StatePlaying || destSampleRate <= 0)
            return;
        if (left.Length != right.Length)
            throw new ArgumentException("Left and right spans must match.");

        float[]? data;
        int sourceRate;
        int frameCount;
        double pos;
        lock (_gate)
        {
            data = _interleaved;
            sourceRate = _sourceRate;
            frameCount = _frameCount;
            pos = _framePos;
        }

        if (data is null || frameCount <= 0 || sourceRate <= 0)
            return;

        var volume = Volatile.Read(ref _volume);
        var step = sourceRate / (double)destSampleRate;
        var ended = false;

        for (var i = 0; i < left.Length; i++)
        {
            if (pos >= frameCount - 1)
            {
                ended = true;
                break;
            }

            var i0 = (int)pos;
            var frac = (float)(pos - i0);
            var i1 = Math.Min(i0 + 1, frameCount - 1);
            var l = data[i0 * 2] + (data[i1 * 2] - data[i0 * 2]) * frac;
            var r = data[i0 * 2 + 1] + (data[i1 * 2 + 1] - data[i0 * 2 + 1]) * frac;
            left[i] = SoftClip(left[i] + l * volume);
            right[i] = SoftClip(right[i] + r * volume);
            pos += step;
        }

        CommitPosition(pos, ended);
    }

    private void CommitPosition(double pos, bool ended)
    {
        lock (_gate)
            _framePos = ended ? 0 : pos;

        if (!ended)
            return;

        if (Interlocked.Exchange(ref _state, StateStopped) == StatePlaying)
            PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    private static float SoftClip(float x)
    {
        // Soft knee near ±1, hard clamp beyond — avoids nasties without full metering.
        const float knee = 0.85f;
        var ax = MathF.Abs(x);
        if (ax <= knee)
            return x;
        var sign = x < 0f ? -1f : 1f;
        var t = (ax - knee) / (1f - knee);
        var shaped = knee + (1f - knee) * MathF.Tanh(t);
        return sign * MathF.Min(shaped, 1f);
    }

    private static void EnsureMediaFoundation()
    {
        if (Interlocked.CompareExchange(ref _mfStarted, 1, 0) == 0)
            MediaFoundationApi.Startup();
    }

    public void Dispose()
    {
        Clear();
    }
}
