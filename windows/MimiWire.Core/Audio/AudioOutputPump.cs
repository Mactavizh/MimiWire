using MimiWire.Core.Native;
using MimiWire.Core.Session;

namespace MimiWire.Core.Audio;

internal sealed class AudioOutputPump(CoreReceiver receiver)
{
    private int _active;
    private int _muted;
    private float _peakL, _peakR, _rmsL, _rmsR;
    private float _gain = 1;

    internal (float Left, float Right) Peaks => (Volatile.Read(ref _peakL), Volatile.Read(ref _peakR));
    internal (float Left, float Right) Rms => (Volatile.Read(ref _rmsL), Volatile.Read(ref _rmsR));
    private float _waveformRms;
    internal float WaveformRms => Volatile.Read(ref _active) == 0 ? 0 : Volatile.Read(ref _waveformRms);
    internal bool Active { set => Volatile.Write(ref _active, value ? 1 : 0); }
    internal bool Muted { set => Volatile.Write(ref _muted, value ? 1 : 0); }
    internal float Gain { get => Volatile.Read(ref _gain); set => Volatile.Write(ref _gain, value); }

    internal static float SoftClip(float sample)
    {
        if (!float.IsFinite(sample))
            return 0f;
        float magnitude = MathF.Abs(sample);
        if (magnitude <= 0.85f)
            return sample;
        float clipped = 0.85f + 0.15f * MathF.Tanh((magnitude - 0.85f) / 0.15f);
        return Math.Clamp(MathF.CopySign(clipped, sample), -1f, 1f);
    }

    internal void Fill(Span<float> pcm, ulong clock, ulong nowUs)
    {
        if (pcm.IsEmpty || Volatile.Read(ref _active) == 0 || receiver.Pull(pcm, clock, nowUs) != MwStatus.Ok)
        {
            pcm.Clear();
            ClearPeaks();
            return;
        }
        float gain = Volatile.Read(ref _muted) == 0 ? Gain : 0;
        float left = 0;
        float right = 0;
        double energyL = 0;
        double energyR = 0;
        double outputEnergy = 0;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            energyL += pcm[i] * pcm[i];
            energyR += pcm[i + 1] * pcm[i + 1];
            pcm[i] = SoftClip(pcm[i] * gain);
            pcm[i + 1] = SoftClip(pcm[i + 1] * gain);
            outputEnergy += pcm[i] * pcm[i] + pcm[i + 1] * pcm[i + 1];
            left = Math.Max(left, Math.Abs(pcm[i]));
            right = Math.Max(right, Math.Abs(pcm[i + 1]));
        }
        Volatile.Write(ref _peakL, left);
        Volatile.Write(ref _peakR, right);
        Volatile.Write(ref _rmsL, (float)Math.Sqrt(2 * energyL / pcm.Length));
        Volatile.Write(ref _rmsR, (float)Math.Sqrt(2 * energyR / pcm.Length));
        Volatile.Write(ref _waveformRms, (float)Math.Sqrt(outputEnergy / pcm.Length));
    }

    internal void ClearPeaks()
    {
        Volatile.Write(ref _peakL, 0);
        Volatile.Write(ref _peakR, 0);
        Volatile.Write(ref _rmsL, 0);
        Volatile.Write(ref _rmsR, 0);
        Volatile.Write(ref _waveformRms, 0);
    }
}
