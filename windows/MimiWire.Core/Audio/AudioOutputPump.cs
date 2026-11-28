using MimiWire.Core.Native;

namespace MimiWire.Core.Audio;

internal sealed class AudioOutputPump(CoreReceiver receiver)
{
    private int _active;
    private int _muted;
    private float _peakL, _peakR, _rmsL, _rmsR;
    private float _gain = 1;

    internal (float Left, float Right) Peaks => (Volatile.Read(ref _peakL), Volatile.Read(ref _peakR));
    internal (float Left, float Right) Rms => (Volatile.Read(ref _rmsL), Volatile.Read(ref _rmsR));
    internal bool Active { set => Volatile.Write(ref _active, value ? 1 : 0); }
    internal bool Muted { set => Volatile.Write(ref _muted, value ? 1 : 0); }
    internal float Gain { set => Volatile.Write(ref _gain, value); }

    internal void Fill(Span<float> pcm, ulong clock, ulong nowUs)
    {
        if (Volatile.Read(ref _active) == 0 || receiver.Pull(pcm, clock, nowUs) != MwStatus.Ok)
        {
            pcm.Clear();
            ClearPeaks();
            return;
        }
        float gain = Volatile.Read(ref _muted) == 0 ? Volatile.Read(ref _gain) : 0;
        float left = 0;
        float right = 0;
        double energyL = 0;
        double energyR = 0;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            energyL += pcm[i] * pcm[i];
            energyR += pcm[i + 1] * pcm[i + 1];
            pcm[i] = Math.Clamp(pcm[i] * gain, -1, 1);
            pcm[i + 1] = Math.Clamp(pcm[i + 1] * gain, -1, 1);
            left = Math.Max(left, Math.Abs(pcm[i]));
            right = Math.Max(right, Math.Abs(pcm[i + 1]));
        }
        Volatile.Write(ref _peakL, left);
        Volatile.Write(ref _peakR, right);
        Volatile.Write(ref _rmsL, (float)Math.Sqrt(2 * energyL / pcm.Length));
        Volatile.Write(ref _rmsR, (float)Math.Sqrt(2 * energyR / pcm.Length));
    }

    internal void ClearPeaks()
    {
        Volatile.Write(ref _peakL, 0);
        Volatile.Write(ref _peakR, 0);
        Volatile.Write(ref _rmsL, 0);
        Volatile.Write(ref _rmsR, 0);
    }
}
