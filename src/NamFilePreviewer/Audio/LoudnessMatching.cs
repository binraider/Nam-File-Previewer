using NAudio.Nam;
using NamFilePreviewer.Localization;

namespace NamFilePreviewer.Audio;

/// <summary>
/// NAM trainer loudness → makeup gain. Official host rule of thumb:
/// <c>gain_dB = -18 - loudness</c> when metadata is present.
/// </summary>
public static class LoudnessMatching
{
    public const double TargetLoudnessDb = -18.0;

    public static float LinearGainFromMetadata(NamModelMetadata? metadata, bool enabled)
    {
        if (!enabled || metadata?.Loudness is not double loudness)
            return 1f;

        var gainDb = TargetLoudnessDb - loudness;
        return (float)Math.Pow(10.0, gainDb / 20.0);
    }

    public static string Describe(NamModelMetadata? metadata, bool enabled)
    {
        if (!enabled)
            return Loc.Get("LoudnessOff");
        if (metadata?.Loudness is not double loudness)
            return Loc.Get("LoudnessNoMeta");
        var gainDb = TargetLoudnessDb - loudness;
        return Loc.Format("LoudnessDescribe", loudness, gainDb);
    }
}
