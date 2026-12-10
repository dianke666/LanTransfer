using System.Buffers.Binary;

namespace LanTransfer.Protocol;

/// <summary>载荷不符合 Struct 规则（规范 2.2、2.3）。只在协议层内部使用。</summary>
internal sealed class MalformedException(string detail) : Exception(detail)
{
    public string Detail { get; } = detail;
}

/// <summary>各协议枚举取值的引入版本。当前全部在 1.0 中引入；以后新增取值时在此登记。</summary>
public static class ProtocolEnums
{
    public static ProtocolVersion Since<TEnum>(TEnum value)
        where TEnum : struct, Enum => ProtocolVersion.V1_0;

    /// <summary><paramref name="code"/> 在 <paramref name="version"/> 中是否是 <typeparamref name="TEnum"/> 的已定义取值。</summary>
    public static bool TryDecode<TEnum>(byte code, ProtocolVersion version, out TEnum value)
        where TEnum : struct, Enum
    {
        value = (TEnum)Enum.ToObject(typeof(TEnum), code);
        return Enum.IsDefined(value) && Since(value).DefinedIn(version);
    }
}

/// <summary>TLV Struct 编码器：字段必须按 tag 升序写入（规范 2.2 第 6 条）。</summary>
internal sealed class TlvWriter
{
    private readonly MemoryStream _out = new();
    private int _lastTag = -1;

    private void Header(int tag, int length)
    {
        if (tag is < 0 or > 255 || tag <= _lastTag)
        {
            throw new ArgumentException($"TLV tags must be strictly increasing: {tag} after {_lastTag}");
        }

        _lastTag = tag;
        Span<byte> h = stackalloc byte[5];
        h[0] = (byte)tag;
        BinaryPrimitives.WriteUInt32BigEndian(h[1..], (uint)length);
        _out.Write(h);
    }

    public void U8(int tag, byte v)
    {
        Header(tag, 1);
        _out.WriteByte(v);
    }

    public void U16(int tag, ushort v)
    {
        Header(tag, 2);
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        _out.Write(b);
    }

    public void U32(int tag, uint v)
    {
        Header(tag, 4);
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        _out.Write(b);
    }

    public void U64(int tag, ulong v)
    {
        Header(tag, 8);
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        _out.Write(b);
    }

    public void I64(int tag, long v) => U64(tag, unchecked((ulong)v));

    public void Enum<TEnum>(int tag, TEnum v)
        where TEnum : struct, Enum => U8(tag, Convert.ToByte(v, System.Globalization.CultureInfo.InvariantCulture));

    public void Bytes(int tag, ReadOnlySpan<byte> v)
    {
        Header(tag, v.Length);
        _out.Write(v);
    }

    public void Bytes16(int tag, Bytes16 v)
    {
        Span<byte> b = stackalloc byte[Protocol.Bytes16.Size];
        v.WriteTo(b);
        Bytes(tag, b);
    }

    /// <summary>前置条件：<paramref name="v"/> 不含 Unpaired_Surrogate（StrictUtf8.Encode 会拒绝）。</summary>
    public void String(int tag, string v) => Bytes(tag, StrictUtf8.Encode(v));

    public void List<T>(int tag, IReadOnlyList<T> items, Action<TlvWriter, T> element)
    {
        var body = new MemoryStream();
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(n, (uint)items.Count);
        body.Write(n);
        foreach (var item in items)
        {
            var w = new TlvWriter();
            element(w, item);
            var bytes = w.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(n, (uint)bytes.Length);
            body.Write(n);
            body.Write(bytes);
        }

        Bytes(tag, body.ToArray());
    }

    public byte[] ToArray() => _out.ToArray();
}

/// <summary>
/// 已解析的 TLV Struct：构造时检查 tag 严格递增、每个字段不越界、字段恰好填满缓冲区（规范 2.2 第 1、5 条）。
/// 读取已知字段时检查类型长度；未知 tag 不会被读取，因而被跳过（第 4 条）。
/// 字段表的大小等于实际字段数（第一遍校验并计数，第二遍记录位置），按 tag 二分查找；不按 256 个 tag 预分配。
/// </summary>
internal sealed class TlvStruct
{
    private readonly byte[] _buf;

    // 各字段的 tag（严格递增）、值的起点与长度，下标一一对应
    private readonly int[] _tags;
    private readonly int[] _starts;
    private readonly int[] _lengths;

    public TlvStruct(byte[] buf, int offset, int length)
    {
        _buf = buf;
        var end = offset + length;
        var count = 0;
        var pos = offset;
        var lastTag = -1;
        while (pos < end)
        {
            if (end - pos < 5)
            {
                throw new MalformedException("truncated field header");
            }

            int tag = buf[pos];
            var len = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos + 1, 4));
            if (len > (uint)(end - pos - 5))
            {
                throw new MalformedException($"field {tag} exceeds buffer");
            }

            if (tag <= lastTag)
            {
                throw new MalformedException($"tag {tag} not strictly increasing");
            }

            lastTag = tag;
            count++;
            pos += 5 + (int)len;
        }

        if (count == 0)
        {
            _tags = [];
            _starts = [];
            _lengths = [];
            return;
        }

        _tags = new int[count];
        _starts = new int[count];
        _lengths = new int[count];

        // 第一遍已校验全部字段头，这里只记录位置
        pos = offset;
        for (var i = 0; i < count; i++)
        {
            _tags[i] = buf[pos];
            _lengths[i] = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos + 1, 4));
            _starts[i] = pos + 5;
            pos += 5 + _lengths[i];
        }
    }

    public bool Has(int tag) => IndexOf(tag) >= 0;

    /// <summary>字段值的长度；字段不存在时为 0。</summary>
    public int Length(int tag)
    {
        var i = IndexOf(tag);
        return i >= 0 ? _lengths[i] : 0;
    }

    /// <summary>字段在表中的下标；不存在时为负数。</summary>
    private int IndexOf(int tag) => Array.BinarySearch(_tags, tag);

    private int IndexOrThrow(int tag, string name)
    {
        var i = IndexOf(tag);
        return i >= 0 ? i : throw new MalformedException($"missing field {tag} ({name})");
    }

    private ReadOnlySpan<byte> Fixed(int tag, string name, int size)
    {
        var i = IndexOrThrow(tag, name);
        if (_lengths[i] != size)
        {
            throw new MalformedException($"field {tag} ({name}) must be {size} bytes, got {_lengths[i]}");
        }

        return _buf.AsSpan(_starts[i], size);
    }

    private ReadOnlySpan<byte> Value(int tag, string name)
    {
        var i = IndexOrThrow(tag, name);
        return _buf.AsSpan(_starts[i], _lengths[i]);
    }

    public byte U8(int tag, string name) => Fixed(tag, name, 1)[0];

    public ushort U16(int tag, string name) => BinaryPrimitives.ReadUInt16BigEndian(Fixed(tag, name, 2));

    public uint U32(int tag, string name) => BinaryPrimitives.ReadUInt32BigEndian(Fixed(tag, name, 4));

    public ulong U64(int tag, string name) => BinaryPrimitives.ReadUInt64BigEndian(Fixed(tag, name, 8));

    public long I64(int tag, string name) => BinaryPrimitives.ReadInt64BigEndian(Fixed(tag, name, 8));

    public ulong? OptU64(int tag, string name) => Has(tag) ? U64(tag, name) : null;

    public long? OptI64(int tag, string name) => Has(tag) ? I64(tag, name) : null;

    public Bytes Bytes(int tag, string name) => Protocol.Bytes.Of(Value(tag, name));

    public Bytes BytesFixed(int tag, string name, int size) => Protocol.Bytes.Of(Fixed(tag, name, size));

    public Bytes16 Bytes16(int tag, string name) => Protocol.Bytes16.Of(Fixed(tag, name, Protocol.Bytes16.Size));

    public string String(int tag, string name) =>
        StrictUtf8.Decode(Value(tag, name)) ?? throw new MalformedException($"field {tag} ({name}) is not valid UTF-8");

    public string? OptString(int tag, string name) => Has(tag) ? String(tag, name) : null;

    public TEnum Enum<TEnum>(int tag, string name, ProtocolVersion version)
        where TEnum : struct, Enum
    {
        var code = U8(tag, name);
        return ProtocolEnums.TryDecode<TEnum>(code, version, out var value)
            ? value
            : throw new MalformedException($"field {tag} ({name}) has undefined value {code}");
    }

    /// <summary>
    /// List&lt;Struct&gt;（规范 2.3）。元素数超过 <paramref name="maxCount"/> 时在解析任何元素之前报错（D2：每条消息解码的元素数有上限）；
    /// 每个元素至少占 4 字节的长度头，count 超过剩余字节能容纳的个数时同样直接报错。
    /// </summary>
    public List<TlvStruct> List(int tag, string name, int maxCount)
    {
        var idx = IndexOrThrow(tag, name);
        var p = _starts[idx];
        var size = _lengths[idx];
        var end = p + size;
        if (size < 4)
        {
            throw new MalformedException($"list {tag} ({name}) truncated");
        }

        var count = BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(p, 4));
        if (count > (uint)maxCount)
        {
            throw new MalformedException($"list {tag} ({name}) has {count} elements, limit {maxCount}");
        }

        if (count > (uint)(size - 4) / 4)
        {
            throw new MalformedException($"list {tag} ({name}) element header truncated");
        }

        var pos = p + 4;
        var items = new List<TlvStruct>((int)count);
        for (var i = 0L; i < count; i++)
        {
            if (end - pos < 4)
            {
                throw new MalformedException($"list {tag} ({name}) element header truncated");
            }

            var len = BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(pos, 4));
            if (len > (uint)(end - pos - 4))
            {
                throw new MalformedException($"list {tag} ({name}) element exceeds buffer");
            }

            items.Add(new TlvStruct(_buf, pos + 4, (int)len));
            pos += 4 + (int)len;
        }

        if (pos != end)
        {
            throw new MalformedException($"list {tag} ({name}) has trailing bytes");
        }

        return items;
    }
}
