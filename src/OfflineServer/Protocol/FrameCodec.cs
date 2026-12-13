using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace OfflineServer.Protocol;

/// <summary>
/// 严格对应客户端 Core.Net.Frame 的 35 字节大端序 TCP 帧。
/// 布局：
///   [0..3]   int32  LENGTH    (Body 字节长度)
///   [4..11]  int64  SESSIONID
///   [12..13] int16  CMDID
///   [14..16] byte*3 VER1, VER2, VER3
///   [17..24] int64  UPSN      (对应客户端请求序号；主动广播时为 0)
///   [25..32] int64  DOWNSN    (服务端递增下行序号)
///   [33..34] int16  ERR       (错误码，0 为成功)
///   [35..]   byte[] BODY      (Protobuf 原始字节流)
/// </summary>
public sealed class NetFrame
{
    public const int HeadLength = 35;

    public int Length => Body.Length;
    public long SessionId { get; set; }
    public short CmdId { get; set; }
    public byte Ver1 { get; set; }
    public byte Ver2 { get; set; }
    public byte Ver3 { get; set; }
    public long UpSn { get; set; }
    public long DownSn { get; set; }
    public short Err { get; set; }
    public byte[] Body { get; set; } = Array.Empty<byte>();

    public byte[] Encode()
    {
        byte[] buf = new byte[HeadLength + Body.Length];
        Span<byte> span = buf.AsSpan();
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(0, 4), Body.Length);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(4, 8), SessionId);
        BinaryPrimitives.WriteInt16BigEndian(span.Slice(12, 2), CmdId);
        span[14] = Ver1;
        span[15] = Ver2;
        span[16] = Ver3;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(17, 8), UpSn);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(25, 8), DownSn);
        BinaryPrimitives.WriteInt16BigEndian(span.Slice(33, 2), Err);
        if (Body.Length > 0)
        {
            Body.CopyTo(buf, HeadLength);
        }
        return buf;
    }

    public static async Task<NetFrame> ReadFromStreamAsync(NetworkStream stream, CancellationToken ct, int maxLength = 16 * 1024 * 1024)
    {
        byte[] head = new byte[HeadLength];
        if (!await ReadExactAsync(stream, head, HeadLength, ct))
        {
            return null;
        }

        int bodyLen = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(0, 4));
        if (bodyLen < 0 || bodyLen > maxLength)
        {
            throw new InvalidDataException($"非法帧长度: {bodyLen}");
        }

        byte[] body = bodyLen > 0 ? new byte[bodyLen] : Array.Empty<byte>();
        if (bodyLen > 0 && !await ReadExactAsync(stream, body, bodyLen, ct))
        {
            return null;
        }

        return new NetFrame
        {
            SessionId = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(4, 8)),
            CmdId = BinaryPrimitives.ReadInt16BigEndian(head.AsSpan(12, 2)),
            Ver1 = head[14],
            Ver2 = head[15],
            Ver3 = head[16],
            UpSn = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(17, 8)),
            DownSn = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(25, 8)),
            Err = BinaryPrimitives.ReadInt16BigEndian(head.AsSpan(33, 2)),
            Body = body
        };
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    public T Parse<T>(MessageParser<T> parser) where T : IMessage<T>
    {
        return parser.ParseFrom(Body);
    }
}
