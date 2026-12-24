
namespace BrowseDesk.Audio.Tests;

public class LevelerTests
{
    private const int Rate = 48000;

    /// <summary>Stereo 16-bit PCM: a 440 Hz sine of the given amplitude (0..1) for the given seconds.</summary>
    private static byte[] Sine(double amplitude, double seconds)
    {
        var frames = (int)(Rate * seconds);
        var pcm = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 440 * i / Rate) * amplitude * short.MaxValue);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), value);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2), value);
        }

        return pcm;
    }

    /// <summary>Levels in 4096-frame blocks, as the stream does, and measures the last second.</summary>
    private static (double Rms, double Peak) LevelAndMeasure(Leveler leveler, byte[] pcm)
    {
        for (var offset = 0; offset < pcm.Length; offset += 4096 * 4)
        {
            leveler.Process(pcm.AsSpan(offset, Math.Min(4096 * 4, pcm.Length - offset)));
        }

        var last = pcm.AsSpan(pcm.Length - Rate * 4);
        double sum = 0, peak = 0;
        for (var i = 0; i < last.Length; i += 2)
        {
            var value = BitConverter.ToInt16(last[i..]) / 32768.0;
            sum += value * value;
            peak = Math.Max(peak, Math.Abs(value));
        }

        return (Math.Sqrt(sum / (last.Length / 2)), peak);
    }

    [Fact]
    public void RaisesQuietMaterialTowardsTheTarget()
    {
        var leveler = new Leveler(Rate, 2);

        var (rms, peak) = LevelAndMeasure(leveler, Sine(0.1, 30));

        // A 0.1 sine is 0.07 RMS; the target is 0.25: about 3.5x, within the +12 dB limit.
        Assert.InRange(rms, 0.22, 0.27);
        Assert.InRange(peak, 0.3, 0.95);
        Assert.InRange(leveler.Gain, 3.0, Leveler.MaxGain);
    }

    [Fact]
    public void BoostsAtMostTwelveDecibels()
    {
        var leveler = new Leveler(Rate, 2);

        var (rms, _) = LevelAndMeasure(leveler, Sine(0.02, 30));

        Assert.InRange(leveler.Gain, 3.9, Leveler.MaxGain);
        Assert.InRange(rms, 0.05, 0.06);
    }

    [Fact]
    public void LeavesLoudMaterialAloneAndNeverClips()
    {
        var leveler = new Leveler(Rate, 2);

        var (rms, peak) = LevelAndMeasure(leveler, Sine(0.9, 10));

        Assert.Equal(1.0, leveler.Gain, 3);
        Assert.True(peak <= 0.951, $"peak {peak}");
        Assert.InRange(rms, 0.6, 0.68);
    }

    [Fact]
    public void KeepsPeaksUnderTheCeilingWhenBoostedMaterialGetsLoud()
    {
        var leveler = new Leveler(Rate, 2);
        LevelAndMeasure(leveler, Sine(0.08, 20));

        // A sudden loud part while the gain is still high: the limiter catches it.
        var (_, peak) = LevelAndMeasure(leveler, Sine(0.8, 2));

        Assert.True(peak <= 0.951, $"peak {peak}");
    }

    [Fact]
    public void DoesNotBoostSilence()
    {
        var leveler = new Leveler(Rate, 2);
        var silence = new byte[Rate * 4 * 10];

        var (rms, peak) = LevelAndMeasure(leveler, silence);

        Assert.Equal(0, rms);
        Assert.Equal(0, peak);
        Assert.Equal(1.0, leveler.Gain, 3);
    }

    [Fact]
    public void HoldsTheGainThroughAPause()
    {
        var leveler = new Leveler(Rate, 2);
        LevelAndMeasure(leveler, Sine(0.5, 10));
        var before = leveler.Gain;

        LevelAndMeasure(leveler, new byte[Rate * 4 * 10]);

        Assert.Equal(before, leveler.Gain, 2);
    }

    [Fact]
    public void IgnoresAPartialSampleAtTheEnd()
    {
        var leveler = new Leveler(Rate, 2);
        var pcm = Sine(0.1, 0.1)[..^1];

        leveler.Process(pcm);
    }
}
