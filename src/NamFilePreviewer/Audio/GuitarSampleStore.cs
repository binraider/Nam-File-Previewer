using System.IO;
using NAudio.Wave;

namespace NamFilePreviewer.Audio;

/// <summary>
/// Persists the last guitar loop as a mono IEEE-float WAV.
/// Prefers <c>samples/</c> next to the exe when writable; otherwise
/// <c>%LocalAppData%\NamFilePreviewer\samples</c>.
/// </summary>
public static class GuitarSampleStore
{
    public const string LastFileName = "last-guitar-sample.wav";

    private static readonly Lazy<string> DirectoryLazy = new(ResolveDirectory);

    public static string SamplesDirectory => DirectoryLazy.Value;

    public static string LastSamplePath => Path.Combine(SamplesDirectory, LastFileName);

    public static void Save(GuitarSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        Directory.CreateDirectory(SamplesDirectory);

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sample.SampleRate, 1);
        var temp = LastSamplePath + ".tmp";
        try
        {
            using (var writer = new WaveFileWriter(temp, format))
                writer.WriteSamples(sample.Samples, 0, sample.Samples.Length);

            File.Copy(temp, LastSamplePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
        }
    }

    public static GuitarSample? TryLoadLast()
    {
        if (!File.Exists(LastSamplePath))
            return null;

        try
        {
            using var reader = new WaveFileReader(LastSamplePath);
            if (reader.WaveFormat.Channels != 1 || reader.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
                return null;

            var rate = reader.WaveFormat.SampleRate;
            var bytesPerSample = reader.WaveFormat.BitsPerSample / 8;
            if (bytesPerSample != 4)
                return null;

            var totalSamples = (int)(reader.Length / bytesPerSample);
            if (totalSamples < rate / 20)
                return null;

            var samples = new float[totalSamples];
            var byteBuf = new byte[Math.Min(totalSamples, rate) * 4];
            var written = 0;
            while (written < totalSamples)
            {
                var toRead = Math.Min(byteBuf.Length, (totalSamples - written) * 4);
                var got = reader.Read(byteBuf, 0, toRead);
                if (got <= 0)
                    break;
                Buffer.BlockCopy(byteBuf, 0, samples, written * 4, got);
                written += got / 4;
            }

            if (written < rate / 20)
                return null;

            if (written < samples.Length)
                Array.Resize(ref samples, written);

            // Already trimmed/crossfaded when saved — don't re-trim.
            return new GuitarSample(samples, rate, trimSilence: false);
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveDirectory()
    {
        var nextToExe = Path.Combine(AppContext.BaseDirectory, "samples");
        if (TryEnsureWritable(nextToExe))
            return nextToExe;

        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NamFilePreviewer",
            "samples");
        Directory.CreateDirectory(appData);
        return appData;
    }

    private static bool TryEnsureWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
