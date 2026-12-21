using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using MimiWire.Core.Native;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.Core.Config;

public sealed record AudioPreset(string Label, string Codec, string? OpusApp, int? FrameMsLan, int? FrameMsUsb,
    int? FrameMsBt, int? BitrateKbps, int RedDepthUdp, string BufferMode, int TargetBufMs, int MaxBufMs,
    bool? Dtx, IReadOnlyList<string>? AllowedTransports = null);

public sealed record CustomAudioProfile(string Codec = "opus", string OpusApp = "audio", int FrameMs = 10,
    int BitrateKbps = 160, int RedDepthUdp = 1, string BufferMode = "adaptive", int TargetBufMs = 40,
    int MaxBufMs = 120, float GainDb = 0, bool LimiterEnabled = true)
{
    internal bool HasSameEncoding(CustomAudioProfile other) =>
        Codec == other.Codec && OpusApp == other.OpusApp && FrameMs == other.FrameMs &&
        BitrateKbps == other.BitrateKbps && RedDepthUdp == other.RedDepthUdp;
}

[JsonConverter(typeof(JsonStringEnumConverter<ThemeMode>))]
public enum ThemeMode { System, Light, Dark }
[JsonConverter(typeof(JsonStringEnumConverter<AccentMode>))]
public enum AccentMode { System, Iris, Bay, Teal, Coral }
[JsonConverter(typeof(JsonStringEnumConverter<DarkContrastMode>))]
public enum DarkContrastMode { Default, Enhanced, Soft }
[JsonConverter(typeof(JsonStringEnumConverter<WindowBackdropMode>))]
public enum WindowBackdropMode { Mica, Acrylic, FrostedGlass, Solid }
[JsonConverter(typeof(JsonStringEnumConverter<MotionStyle>))]
public enum MotionStyle { Playful, Standard, Off }
[JsonConverter(typeof(JsonStringEnumConverter<CardCornerRadiusMode>))]
public enum CardCornerRadiusMode { Sharp, Default, Rounded }
[JsonConverter(typeof(JsonStringEnumConverter<CloseBehavior>))]
public enum CloseBehavior { MinimizeToTray, Exit }
[JsonConverter(typeof(JsonStringEnumConverter<ExplicitOutputDisconnectBehavior>))]
public enum ExplicitOutputDisconnectBehavior { Stop, FallbackToSystemDefault }

public sealed record AudioSettings
{
    [JsonPropertyName("v")]
    public int Version { get; init; } = 1;
    public string ActivePreset { get; init; } = "balanced";
    public IReadOnlyDictionary<string, AudioPreset> Presets => AudioPresets.All;
    public CustomAudioProfile Custom { get; init; } = new();
    public float PhoneMediaVolume { get; init; } = 1.0f;
    public float PhoneMicVolume { get; init; } = 1.0f;
    public bool MutePcSpeakersWhenStreaming { get; init; } = false;
    public ThemeMode ThemeMode { get; init; } = ThemeMode.System;
    public AccentMode AccentMode { get; init; } = AccentMode.Iris;
    public DarkContrastMode DarkContrastMode { get; init; } = DarkContrastMode.Soft;
    public WindowBackdropMode WindowBackdropMode { get; init; } = WindowBackdropMode.Acrylic;
    public MotionStyle MotionStyle { get; init; } = MotionStyle.Playful;
    public CardCornerRadiusMode CardCornerRadiusMode { get; init; } = CardCornerRadiusMode.Rounded;
    public bool ShowBrandDecoration { get; init; } = true;
    public CloseBehavior CloseBehavior { get; init; }
    public bool OnboardingCompleted { get; init; }
    public ExplicitOutputDisconnectBehavior ExplicitOutputDisconnectBehavior { get; init; }
}

public sealed record AudioStreamConfig(string Codec, int FrameMs, int BitrateKbps, int RedDepth, string Mode,
    byte ConfigEpoch = 0)
{
    internal FrameType FrameType => Codec == "opus" ? FrameType.AudioOpus : FrameType.AudioPcm16;

    internal bool Supports(TransportKind link)
    {
        bool udp = link is TransportKind.LanUdp or TransportKind.UsbRndis;
        return (Mode is "audio" or "lowdelay") && (FrameMs is 5 or 10 or 20) &&
            (Codec == "opus" && BitrateKbps is >= 32 and <= 510 &&
                RedDepth >= 0 && RedDepth <= (udp ? 2 : 0) ||
             Codec == "pcm16" && RedDepth == 0 && BitrateKbps > 0 && link != TransportKind.BtRfcomm &&
                (!udp || FrameMs == 5));
    }

    internal MwEncoderConfig ToEncoder() => new(Codec == "opus" ? MwCodec.Opus : MwCodec.Pcm16,
        Mode == "audio" ? MwOpusApp.Audio : MwOpusApp.LowDelay, (ushort)FrameMs,
        Codec == "opus" ? (uint)BitrateKbps * 1000 : 160_000, (byte)RedDepth, 2, ConfigEpoch);

    internal object Control(string op, int id) => op switch
    {
        "stream_start" => new { v = 1, op, stream_id = id, cfg_epoch = ConfigEpoch, codec = Codec,
            sample_rate = 48000, channels = 2, frame_ms = FrameMs, bitrate_kbps = BitrateKbps, red_depth = RedDepth,
            mode = Mode },
        "config_ack" => new { v = 1, op, stream_id = id, cfg_epoch = ConfigEpoch, codec = Codec,
            frame_ms = FrameMs, bitrate_kbps = BitrateKbps, red_depth = RedDepth, mode = Mode },
        _ => new { v = 1, op, stream_id = id, codec = Codec, frame_ms = FrameMs,
            bitrate_kbps = BitrateKbps, red_depth = RedDepth, mode = Mode }
    };
}

public static class AudioPresets
{
    public static IReadOnlyDictionary<string, AudioPreset> All { get; } =
        new ReadOnlyDictionary<string, AudioPreset>(new Dictionary<string, AudioPreset>
        {
            ["ultra_low_latency"] = new("超低延迟（游戏/语音）", "opus", "restricted_lowdelay",
                10, 5, 20, 112, 1, "adaptive", 20, 60, false),
            ["balanced"] = new("均衡推荐（视频/日常）", "opus", "audio",
                10, 10, 20, 160, 1, "adaptive", 40, 120, false),
            ["hi_fi"] = new("高保真音乐", "opus", "audio",
                20, 20, 20, 320, 1, "adaptive", 60, 160, false),
            ["uncompressed_pcm"] = new("未压缩 PCM（有线/强 Wi-Fi）", "pcm16", null,
                5, 5, null, null, 0, "adaptive", 30, 80, null,
                Array.AsReadOnly(new[] { "usb_adb", "usb_rndis", "lan_udp" })),
            ["bt_stable"] = new("蓝牙抗卡顿", "opus", "audio",
                null, null, 20, 112, 0, "adaptive", 140, 240, false)
        });

    public static AudioStreamConfig Resolve(AudioSettings settings, TransportKind transport)
    {
        Validate(settings);
        return ResolveValidated(settings, transport);
    }

    private static AudioStreamConfig ResolveValidated(AudioSettings settings, TransportKind transport)
    {
        var profile = settings.Custom;
        if (settings.ActivePreset != "custom")
        {
            var preset = All[settings.ActivePreset];
            int? frame = transport switch
            {
                TransportKind.LanUdp => preset.FrameMsLan,
                TransportKind.BtRfcomm => preset.FrameMsBt,
                _ => preset.FrameMsUsb
            };
            profile = new(preset.Codec, preset.OpusApp ?? "audio", frame ?? preset.FrameMsBt ?? 5,
                preset.BitrateKbps ?? 160, preset.RedDepthUdp);
        }

        bool pcm = profile.Codec == "pcm16";
        bool udp = transport is TransportKind.LanUdp or TransportKind.UsbRndis;
        var config = new AudioStreamConfig(profile.Codec, pcm && udp ? 5 : profile.FrameMs,
            pcm ? 1536 : profile.BitrateKbps, udp && !pcm ? profile.RedDepthUdp : 0,
            profile.OpusApp == "restricted_lowdelay" ? "lowdelay" : "audio");
        if (!config.Supports(transport))
            throw new ArgumentException("The selected audio profile is unsupported on this transport.", nameof(settings));
        return config;
    }

    public static AudioStreamConfig ResolveForTransport(AudioSettings settings, TransportKind transport)
    {
        Validate(settings);
        return ResolveValidated(transport == TransportKind.BtRfcomm && IsPcmProfile(settings)
            ? settings with { ActivePreset = "bt_stable" }
            : settings, transport);
    }

    private static bool IsPcmProfile(AudioSettings settings) => settings.ActivePreset == "uncompressed_pcm" ||
        settings.ActivePreset == "custom" && settings.Custom.Codec == "pcm16";

    public static void Validate(AudioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Version != 1 || settings.ActivePreset is null ||
            settings.ActivePreset != "custom" && !All.ContainsKey(settings.ActivePreset))
            throw new ArgumentException("Unknown settings version or preset.", nameof(settings));
        if (!Enum.IsDefined(settings.ThemeMode) || !Enum.IsDefined(settings.AccentMode) ||
            !Enum.IsDefined(settings.DarkContrastMode) || !Enum.IsDefined(settings.WindowBackdropMode) ||
            !Enum.IsDefined(settings.MotionStyle) || !Enum.IsDefined(settings.CardCornerRadiusMode) ||
            !Enum.IsDefined(settings.CloseBehavior) || !Enum.IsDefined(settings.ExplicitOutputDisconnectBehavior))
            throw new ArgumentException("Unknown UI or output preference.", nameof(settings));
        if (!float.IsFinite(settings.PhoneMediaVolume) || settings.PhoneMediaVolume is < 0f or > 2f ||
            !float.IsFinite(settings.PhoneMicVolume) || settings.PhoneMicVolume is < 0f or > 2f)
            throw new ArgumentException("Receiver volumes must be between 0 and 2.", nameof(settings));
        if (settings.Custom is not { } custom || custom.Codec is not ("opus" or "pcm16") ||
            custom.OpusApp is not ("audio" or "restricted_lowdelay") || custom.FrameMs is not (5 or 10 or 20) ||
            custom.BitrateKbps is < 32 or > 510 || custom.RedDepthUdp is < 0 or > 2 ||
            custom.BufferMode is not ("adaptive" or "fixed") || custom.TargetBufMs < 1 ||
            custom.MaxBufMs < custom.TargetBufMs || custom.MaxBufMs > 4000 ||
            !float.IsFinite(custom.GainDb) || !float.IsFinite(MathF.Pow(10, custom.GainDb / 20)))
            throw new ArgumentException("Invalid custom audio profile.", nameof(settings));
    }

    internal static MwReceiverConfig Receiver(AudioSettings settings, TransportKind? transport = null)
    {
        var custom = settings.Custom;
        AudioPreset? preset = All.GetValueOrDefault(settings.ActivePreset);
        bool isCustom = preset is null;
        bool bluetooth = transport == TransportKind.BtRfcomm;
        if (bluetooth && IsPcmProfile(settings))
            preset = All["bt_stable"];

        int target = preset?.TargetBufMs ?? custom.TargetBufMs;
        int max = preset?.MaxBufMs ?? custom.MaxBufMs;
        bool adaptive = (preset?.BufferMode ?? custom.BufferMode) == "adaptive";
        if (bluetooth)
        {
            if (target < 100)
            {
                target = All["bt_stable"].TargetBufMs;
                adaptive = true;
            }
            target = Math.Max(target, 120);
            max = Math.Max(Math.Max(max, 240), target);
        }
        int min = adaptive ? (bluetooth ? Math.Min(target, 120) : Math.Min(target, 20)) : target;
        return new((ushort)target, (ushort)min, (ushort)max, (byte)(adaptive ? 1 : 0),
            isCustom ? custom.GainDb : 0, (byte)(isCustom && !custom.LimiterEnabled ? 0 : 1));
    }
}
