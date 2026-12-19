using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using LanTransfer.Engine.Ports;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>
/// Win32 剪贴板适配（设计 C5.4、需求 13.3、13.9、13.10）：
/// 在 STA 线程调用 OpenClipboard（被占用时最多重试 1 s）；写入时同时写 CF_UNICODETEXT 与带显式长度的私有格式
/// <c>LanTransfer.UnicodeText</c>（保留含 NUL 的完整文本），写入后立即读回逐码点校验。
/// </summary>
public sealed class Win32Clipboard : IClipboard
{
    public const string PrivateFormatName = "LanTransfer.UnicodeText";
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const int RetryTimeoutMs = 1_000;

    private static readonly uint PrivateFormatId = RegisterClipboardFormatW(PrivateFormatName);

    /// <summary>
    /// RC-10：传来的文字常是密码、验证码。写入时附带这两个格式（值为 DWORD 0），Windows 不把内容放进剪贴板历史（Win+V），
    /// 也不同步到云剪贴板；与 Android 标记 IS_SENSITIVE（AU-L15）对应。
    /// </summary>
    internal static readonly string[] SensitiveFormatNames = ["CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    private static readonly uint[] SensitiveFormatIds = [.. SensitiveFormatNames.Select(RegisterClipboardFormatW)];

    /// <summary>写入时附带的标记格式及其数据（DWORD 0）；注册失败（ID 为 0）的格式跳过。</summary>
    internal static IReadOnlyList<(uint Format, byte[] Data)> SensitiveMarks() =>
        [.. SensitiveFormatIds.Where(id => id != 0).Select(id => (id, new byte[4]))];

    public Task<ClipRead> ReadTextAsync(CancellationToken ct = default) =>
        RunStaAsync(() => ReadCore(), ct);

    public Task<ClipWrite> WriteTextAsync(string s, CancellationToken ct = default) =>
        RunStaAsync(() => WriteCore(s), ct);

    /// <summary>
    /// Property 50 读回选择函数：私有格式存在且其第一个 NUL 之前的内容与 CF_UNICODETEXT 相同时取私有格式，否则取 CF_UNICODETEXT。
    /// </summary>
    public static string? SelectReadbackText(string? cfUnicode, string? privateText)
    {
        if (privateText is not null && cfUnicode is not null)
        {
            var nul = privateText.IndexOf('\0');
            var prefix = nul >= 0 ? privateText[..nul] : privateText;
            if (string.Equals(prefix, cfUnicode, StringComparison.Ordinal))
            {
                return privateText;
            }
        }

        return cfUnicode;
    }

    private static ClipRead ReadCore()
    {
        if (!TryOpenClipboard())
        {
            return new ClipRead.Failed();
        }

        try
        {
            var cf = ReadUnicodeText();
            var priv = ReadPrivateText();
            var text = SelectReadbackText(cf, priv);
            return string.IsNullOrEmpty(text) ? new ClipRead.NoText() : new ClipRead.Text(text);
        }
        catch
        {
            return new ClipRead.Failed();
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static ClipWrite WriteCore(string s)
    {
        if (!TryOpenClipboard())
        {
            return new ClipWrite.Failed();
        }

        try
        {
            if (!EmptyClipboard())
            {
                return new ClipWrite.Failed();
            }

            // 1. CF_UNICODETEXT（以 NUL 结尾；若 s 含 NUL，其他程序只看到第一个 NUL 之前的部分）
            var nul = s.IndexOf('\0');
            var stdText = nul >= 0 ? s[..nul] : s;
            var stdBytes = Encoding.Unicode.GetBytes(stdText + "\0");
            if (!SetGlobalData(CfUnicodeText, stdBytes))
            {
                return new ClipWrite.Failed();
            }

            // 2. 私有格式 LanTransfer.UnicodeText：4 字节大端 UTF-16LE 字节长度 + UTF-16LE 原文
            if (PrivateFormatId != 0)
            {
                var raw = Encoding.Unicode.GetBytes(s);
                var framed = new byte[4 + raw.Length];
                BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(0, 4), raw.Length);
                raw.CopyTo(framed.AsSpan(4));
                if (!SetGlobalData(PrivateFormatId, framed))
                {
                    return new ClipWrite.Failed();
                }
            }

            // 3. 不进剪贴板历史、不上传云剪贴板（RC-10）。只是附加标记，写入失败不影响复制结果
            foreach (var (format, data) in SensitiveMarks())
            {
                _ = SetGlobalData(format, data);
            }
        }
        catch
        {
            return new ClipWrite.Failed();
        }
        finally
        {
            CloseClipboard();
        }

        // 读回校验（13.3）
        var readback = ReadCore();
        if (s.Length == 0)
        {
            return readback is ClipRead.NoText ? new ClipWrite.Ok() : new ClipWrite.Failed();
        }

        return readback is ClipRead.Text t && string.Equals(t.Body, s, StringComparison.Ordinal)
            ? new ClipWrite.Ok()
            : new ClipWrite.Failed();
    }

    private static bool TryOpenClipboard()
    {
        var deadline = Environment.TickCount64 + RetryTimeoutMs;
        while (true)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            Thread.Sleep(15);
        }
    }

    private static bool SetGlobalData(uint format, byte[] data)
    {
        var hMem = GlobalAlloc(GmemMoveable, (UIntPtr)data.Length);
        if (hMem == IntPtr.Zero)
        {
            return false;
        }

        var ptr = GlobalLock(hMem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hMem);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(hMem);
        }

        if (SetClipboardData(format, hMem) == IntPtr.Zero)
        {
            GlobalFree(hMem);
            return false;
        }

        return true;
    }

    private static string? ReadUnicodeText()
    {
        if (!IsClipboardFormatAvailable(CfUnicodeText))
        {
            return null;
        }

        var h = GetClipboardData(CfUnicodeText);
        return h == IntPtr.Zero ? null : ReadUnicodeFromGlobal(h);
    }

    /// <summary>
    /// 读取全局内存块中的 UTF-16 文本：最多读取 GlobalSize / 2 个代码单元，并在其中第一个 NUL 处截止。
    /// 其他程序写入的 CF_UNICODETEXT 不一定以 NUL 结尾，不能无界地读到 NUL 为止。
    /// </summary>
    internal static string? ReadUnicodeFromGlobal(IntPtr h)
    {
        var size = (ulong)GlobalSize(h);
        if (size == 0)
        {
            return null;
        }

        var maxChars = (int)Math.Min(size / 2, int.MaxValue);
        var ptr = GlobalLock(h);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var text = maxChars == 0 ? string.Empty : Marshal.PtrToStringUni(ptr, maxChars);
            var nul = text.IndexOf('\0');
            return nul >= 0 ? text[..nul] : text;
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    private static string? ReadPrivateText()
    {
        if (PrivateFormatId == 0 || !IsClipboardFormatAvailable(PrivateFormatId))
        {
            return null;
        }

        var h = GetClipboardData(PrivateFormatId);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        var size = (int)GlobalSize(h);
        if (size < 4)
        {
            return null;
        }

        var ptr = GlobalLock(h);
        if (ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buf = new byte[size];
            Marshal.Copy(ptr, buf, 0, size);
            var len = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(0, 4));
            if (len < 0 || len + 4 > size || (len & 1) != 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(buf, 4, len);
        }
        finally
        {
            GlobalUnlock(h);
        }
    }

    private static Task<T> RunStaAsync<T>(Func<T> action, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                tcs.TrySetResult(action());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);
}
