using System.Net.Sockets;
using MimiWire.Core.Protocol;
using MimiWire.Core.Transport;

namespace MimiWire.App;

internal sealed record ConnectionFailure(string Message, bool PairAgain = false)
{
    internal static ConnectionFailure? FromException(Exception error, TransportKind transport, bool cancelled = false)
    {
        if (cancelled) return null;
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is SasConnectionClosedException)
                return new("手机端在核码时结束了连接，请确认是否在手机上取消了配对");
            if (cause is PairingException pairing)
            {
                return pairing.Reason switch
                {
                    PairingFailure.InvalidPairing => new("配对信息已失效，请重新扫码配对", PairAgain: true),
                    PairingFailure.PhoneDeclined => new("手机端已取消本次连接"),
                    PairingFailure.PcDeclined => null,
                    PairingFailure.QrExpired => new("配对码已失效，请重新扫码配对", PairAgain: true),
                    PairingFailure.Busy => new("手机正在处理其他连接，请稍后重试"),
                    PairingFailure.Incompatible => new("手机端与电脑端版本不兼容，请更新后重试"),
                    _ => new("无法完成连接验证，请确认双端版本一致后重试")
                };
            }
            if (cause is AdbAuthorizationException)
                return new("请确认手机已允许 USB 调试授权");
            if (transport != TransportKind.BtRfcomm)
            {
                if (cause is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                    return new("无法连接手机，请确认手机端已开启监听");
                if (cause is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut })
                    return new("连接超时，请确认手机与电脑在同一局域网，或检查 Windows 防火墙");
            }
        }

        if (transport == TransportKind.BtRfcomm)
            return new("蓝牙连接失败，请确认手机已开启监听且蓝牙已配对");
        if (transport == TransportKind.UsbAdb)
            return new("USB 连接失败，请检查数据线、ADB 和手机端监听后重试");
        return new("连接失败，请确认手机仍在监听后重试");
    }
}
