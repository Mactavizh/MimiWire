namespace MimiWire.Core.Native;

/// <summary>Owned by one DSP worker. The caller supplies the session sequence.</summary>
public sealed class CoreEncoder : IDisposable
{
    private readonly EncoderHandle _handle;

    public CoreEncoder(MwEncoderConfig config)
    {
        _handle = CoreNative.EncoderCreate(in config);
        if (_handle.IsInvalid)
        {
            _handle.Dispose();
            throw new ArgumentException("Native encoder rejected the configuration.", nameof(config));
        }
    }

    public unsafe MwStatus Encode(ReadOnlySpan<float> stereo, ulong timestamp, uint sequence,
        Span<byte> payload, out MwFrameHeader header)
    {
        header = default;
        if ((stereo.Length & 1) != 0)
            return MwStatus.InvalidArgument;
        fixed (float* pcm = stereo)
        fixed (byte* output = payload)
            return CoreNative.EncoderEncode(_handle, pcm, (uint)(stereo.Length / 2), timestamp, sequence,
                out header, output, (uint)payload.Length);
    }

    public void Reset() => CoreNative.EncoderReset(_handle);
    public MwStatus UpdateBitrate(uint bitrate) => CoreNative.EncoderUpdateBitrate(_handle, bitrate);
    public MwStatus UpdateOpusApp(MwOpusApp app) => CoreNative.EncoderUpdateOpusApp(_handle, app);
    public void Dispose() => _handle.Dispose();
}
