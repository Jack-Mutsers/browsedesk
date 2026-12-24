namespace BrowseDesk.Audio;

/// <summary>
/// Automatic level for streams, so a quietly mastered video comes through about as loud as a loud one: a slow
/// automatic gain that only boosts (up to <see cref="MaxGain"/>, towards <see cref="TargetRms"/>) and a peak limiter
/// so the boost never distorts. Silence and very quiet passages are not boosted (no hiss, no pumping). Works on
/// 16-bit PCM in place, all channels linked so the stereo image stays.
/// </summary>
public sealed class Leveler(int sampleRate, int channels)
{
    /// <summary>The loudness it aims for: about -12 dBFS average, a typical level for music.</summary>
    public const double TargetRms = 0.25;

    /// <summary>At most +12 dB.</summary>
    public const double MaxGain = 4.0;

    /// <summary>Below about -46 dBFS the input counts as silence: the gain is held, not raised.</summary>
    private const double SilenceRms = 0.005;

    private const double LimiterCeiling = 0.95;

    // Loudness measured over about 3 seconds; the gain rises slowly (4 s) and falls faster (0.5 s).
    private readonly double loudnessCoefficient = Coefficient(3.0, sampleRate);
    private readonly double presenceCoefficient = Coefficient(0.05, sampleRate);
    private readonly double gainRiseCoefficient = Coefficient(4.0, sampleRate);
    private readonly double gainFallCoefficient = Coefficient(0.5, sampleRate);
    private readonly double limiterReleaseCoefficient = Coefficient(0.15, sampleRate);

    // Starts at the target, so a stream begins unchanged until its loudness is known.
    private double meanSquare = TargetRms * TargetRms;
    private double recentSquare;
    private double gain = 1.0;
    private double limiterGain = 1.0;

    /// <summary>The automatic gain now (1 = unchanged), for tests and diagnostics.</summary>
    public double Gain => gain;

    /// <summary>Levels whole sample frames of 16-bit PCM in place; a trailing partial frame is left as is.</summary>
    public void Process(Span<byte> pcm)
    {
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm[..(pcm.Length - pcm.Length % 2)]);
        var frames = samples.Length / channels;

        for (var frame = 0; frame < frames; frame++)
        {
            var start = frame * channels;
            double frameSquare = 0;
            double framePeak = 0;
            for (var channel = 0; channel < channels; channel++)
            {
                var value = samples[start + channel] / 32768.0;
                frameSquare += value * value;
                framePeak = Math.Max(framePeak, Math.Abs(value));
            }

            // Pauses and fade-outs don't count: while the last ~50 ms are near silent, the loudness estimate and the gain
            // are held, so quiet tails and hiss are not turned up.
            recentSquare += (frameSquare / channels - recentSquare) * presenceCoefficient;
            if (Math.Sqrt(recentSquare) > SilenceRms)
            {
                meanSquare += (frameSquare / channels - meanSquare) * loudnessCoefficient;
                var wanted = Math.Clamp(TargetRms / Math.Sqrt(meanSquare), 1.0, MaxGain);
                gain += (wanted - gain) * (wanted > gain ? gainRiseCoefficient : gainFallCoefficient);
            }

            // Peak limiter: pulls the gain down at once when a peak would pass the ceiling, lets it recover slowly.
            var peak = framePeak * gain * limiterGain;
            if (peak > LimiterCeiling)
            {
                limiterGain = LimiterCeiling / (framePeak * gain);
            }
            else
            {
                limiterGain += (1.0 - limiterGain) * limiterReleaseCoefficient;
            }

            var total = gain * limiterGain;
            for (var channel = 0; channel < channels; channel++)
            {
                var value = samples[start + channel] * total;
                samples[start + channel] = (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);
            }
        }
    }

    /// <summary>One-pole smoothing coefficient for a time constant of <paramref name="seconds"/>.</summary>
    private static double Coefficient(double seconds, int sampleRate) => 1.0 - Math.Exp(-1.0 / (seconds * sampleRate));
}
