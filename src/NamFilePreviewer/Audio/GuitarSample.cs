namespace NamFilePreviewer.Audio;

/// <summary>
/// Mono float guitar clip for loop auditioning. Trims quiet leading/trailing edges
/// (pre-roll / plectrum-down silence), keeps tiny pads + fades, then pre-bakes a short
/// equal-power crossfade for seamless looping.
/// </summary>
public sealed class GuitarSample
{
    public const int DefaultCrossfadeSamples = 256;
    public const double MaxDurationSeconds = 30.0;

    /// <summary>Peak below this (~−46 dBFS) counts as near-silence.</summary>
    private const float SilencePeakThreshold = 0.005f;

    /// <summary>Keep this much before the first / after the last loud sample.</summary>
    private const double EdgePadSeconds = 0.04;

    /// <summary>Short fade at trimmed start/end before loop crossfade.</summary>
    private const double EdgeFadeSeconds = 0.008;

    private const double MinKeepSeconds = 0.12;

    public GuitarSample(
        float[] samples,
        int sampleRate,
        int crossfadeSamples = DefaultCrossfadeSamples,
        bool trimSilence = true)
    {
        if (samples.Length == 0)
            throw new ArgumentException("Sample is empty.", nameof(samples));
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        SampleRate = sampleRate;
        var prepared = trimSilence ? TrimEdgeSilence(samples, sampleRate) : (float[])samples.Clone();
        Samples = BakeCrossfade(prepared, crossfadeSamples);
    }

    public float[] Samples { get; }
    public int SampleRate { get; }
    public int Length => Samples.Length;
    public double DurationSeconds => Length / (double)SampleRate;

    /// <summary>
    /// Reads <paramref name="dest.Length"/> samples, wrapping; updates <paramref name="position"/>.
    /// Returns how many times playback crossed the end of the clip (usually 0 or 1 per buffer).
    /// </summary>
    public int ReadLoop(Span<float> dest, ref int position)
    {
        var src = Samples;
        var len = src.Length;
        var pos = position;
        var wraps = 0;
        for (var i = 0; i < dest.Length; i++)
        {
            if (pos >= len)
            {
                pos = 0;
                wraps++;
            }
            dest[i] = src[pos++];
        }
        if (pos >= len)
        {
            pos = 0;
            wraps++;
        }
        position = pos;
        return wraps;
    }

    /// <summary>
    /// Drop near-silent head and tail, keep small pads, fade-in/out a few ms to avoid clicks.
    /// </summary>
    internal static float[] TrimEdgeSilence(float[] source, int sampleRate)
    {
        var n = source.Length;
        var minKeep = Math.Max(1, (int)(sampleRate * MinKeepSeconds));
        if (n <= minKeep)
            return ApplyEdgeFades((float[])source.Clone(), sampleRate);

        var window = Math.Max(32, sampleRate / 200); // ~5 ms
        var firstLoud = -1;
        for (var i = 0; i < n; i += window)
        {
            var end = Math.Min(n - 1, i + window - 1);
            if (PeakInRange(source, i, end) >= SilencePeakThreshold)
            {
                firstLoud = i;
                break;
            }
        }

        var lastLoud = -1;
        for (var i = n - 1; i >= 0; i -= window)
        {
            var start = Math.Max(0, i - window + 1);
            if (PeakInRange(source, start, i) >= SilencePeakThreshold)
            {
                lastLoud = i;
                break;
            }
        }

        if (firstLoud < 0 || lastLoud < 0 || lastLoud < firstLoud)
            return ApplyEdgeFades((float[])source.Clone(), sampleRate); // all quiet

        var pad = (int)(sampleRate * EdgePadSeconds);
        var startIdx = Math.Max(0, firstLoud - pad);
        var endIdx = Math.Min(n - 1, lastLoud + pad); // inclusive
        var keep = endIdx - startIdx + 1;
        if (keep < minKeep)
        {
            // Expand toward center of file to honor minimum length.
            var need = minKeep - keep;
            var before = Math.Min(startIdx, need / 2);
            startIdx -= before;
            endIdx = Math.Min(n - 1, endIdx + (need - before));
            startIdx = Math.Max(0, endIdx - minKeep + 1);
            keep = endIdx - startIdx + 1;
        }

        if (startIdx == 0 && endIdx == n - 1)
            return ApplyEdgeFades((float[])source.Clone(), sampleRate);

        var trimmed = new float[keep];
        Array.Copy(source, startIdx, trimmed, 0, keep);
        return ApplyEdgeFades(trimmed, sampleRate);
    }

    private static float PeakInRange(float[] source, int start, int end)
    {
        float peak = 0;
        for (var j = start; j <= end; j++)
        {
            var a = MathF.Abs(source[j]);
            if (a > peak)
                peak = a;
        }
        return peak;
    }

    private static float[] ApplyEdgeFades(float[] buffer, int sampleRate)
    {
        var fade = Math.Min(buffer.Length / 4, Math.Max(1, (int)(sampleRate * EdgeFadeSeconds)));
        for (var i = 0; i < fade; i++)
        {
            var tIn = (i + 1) / (float)fade;
            buffer[i] *= tIn;
            var tOut = 1f - (i + 1) / (float)fade;
            buffer[buffer.Length - fade + i] *= tOut;
        }
        return buffer;
    }

    private static float[] BakeCrossfade(float[] source, int crossfadeSamples)
    {
        var n = source.Length;
        if (crossfadeSamples <= 0 || n < crossfadeSamples * 2)
            return (float[])source.Clone();

        var fade = Math.Min(crossfadeSamples, n / 2);
        var result = (float[])source.Clone();
        for (var i = 0; i < fade; i++)
        {
            var t = (i + 1) / (float)(fade + 1);
            // Equal-power-ish crossfade at the loop boundary (end ← start).
            var endIdx = n - fade + i;
            var a = MathF.Cos(t * MathF.PI * 0.5f); // fade out end
            var b = MathF.Sin(t * MathF.PI * 0.5f); // fade in start
            result[endIdx] = source[endIdx] * a + source[i] * b;
        }
        return result;
    }
}
