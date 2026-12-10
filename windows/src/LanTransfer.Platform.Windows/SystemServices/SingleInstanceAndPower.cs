using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using LanTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>生产环境密码学安全随机数（C5.4）。</summary>
public sealed class CryptoRng : IRng
{
    public static CryptoRng Instance { get; } = new();

    private CryptoRng()
    {
    }

    public byte[] NextBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }
}

/// <summary>
/// 单实例互斥体与命名管道唤醒（设计 Architecture、C7.5）：
/// 保证当前用户会话的桌面上只运行一个 LanTransfer 实例；再次启动或通知激活时唤醒主窗口。
/// 互斥体在 Local\ 命名空间（按会话隔离），唤醒管道名称同样带会话号和用户 SID，并限定只有当前用户能创建和连接。
/// 另外创建一个 Global\ 标记互斥体，只供安装程序（AppMutex）检测其他会话中正在运行的实例，不参与单实例判断。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string MutexName = @"Local\LanTransfer.SingleInstance";

    /// <summary>跨会话的运行标记，安装程序 AppMutex 同时检测它与 <see cref="MutexName"/>。</summary>
    public const string GlobalMarkerName = @"Global\LanTransfer.SingleInstance";

    /// <summary>管道监听连续失败的次数达到该值后停止监听（之后再次启动的实例无法唤醒本实例，但不再空转重试）。</summary>
    private const int MaxListenFailures = 10;

    private const uint Synchronize = 0x00100000;

    private Mutex? _mutex;
    private SafeWaitHandle? _globalMarker;
    private CancellationTokenSource? _cts;

    /// <summary>唤醒管道名称：按会话号和用户 SID 区分，不同用户或会话的实例互不干扰。</summary>
    public static string PipeName { get; } = BuildPipeName();

    public bool TryAcquire(Action<string> onMessage)
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out var created);
        if (!created)
        {
            m.Dispose();
            return false;
        }

        _mutex = m;
        _globalMarker = CreateGlobalMarker();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => ListenLoopAsync(onMessage, ct), CancellationToken.None);
        return true;
    }

    public static void SignalExistingInstance(string payload = "SHOW")
    {
        try
        {
            // CurrentUserOnly：只连接当前用户创建的管道，不会把消息发给其他用户抢先创建的同名管道
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1_000);
            var bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
        }
    }

    /// <summary>管道监听连续失败时的等待时间：200 ms 起按倍数增加，最长 30 s。</summary>
    internal static int ListenRetryDelayMs(int consecutiveFailures) =>
        (int)Math.Min(200L << Math.Min(Math.Max(consecutiveFailures - 1, 0), 20), 30_000);

    private static async Task ListenLoopAsync(Action<string> onMessage, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var msg = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                failures = 0;
                onMessage(string.IsNullOrWhiteSpace(msg) ? "SHOW" : msg);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 持续失败（例如管道名被占用）时退避，达到上限后停止，避免无限空转
                failures++;
                if (failures >= MaxListenFailures)
                {
                    break;
                }

                try
                {
                    await Task.Delay(ListenRetryDelayMs(failures), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static string BuildPipeName()
    {
        var session = 0;
        string sid = "unknown";
        try
        {
            using var proc = Process.GetCurrentProcess();
            session = proc.SessionId;
            using var identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value ?? sid;
        }
        catch
        {
        }

        return $"LanTransfer.SingleInstance.{session}.{sid}";
    }

    /// <summary>
    /// 创建（或打开已存在的）Global\ 标记互斥体。安全描述符只允许所有用户 SYNCHRONIZE（安装程序以 OpenMutex(SYNCHRONIZE) 检测，
    /// 其他会话中的实例也能打开同一对象），SYSTEM 与管理员完全控制。失败时返回 null，不影响单实例功能。
    /// </summary>
    private static SafeWaitHandle? CreateGlobalMarker()
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x00100000;;;WD)", 1, out var sd, out _))
        {
            return null;
        }

        try
        {
            var sa = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = sd,
                InheritHandle = 0,
            };
            var handle = CreateMutexExW(ref sa, GlobalMarkerName, 0, Synchronize);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            return handle;
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = LocalFree(sd);
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _globalMarker?.Dispose();
        _globalMarker = null;
        if (_mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateMutexExW(ref SecurityAttributes mutexAttributes, string name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }
}

/// <summary>有进行中文件传输时阻止系统空闲睡眠（设计 C7.1）。</summary>
public sealed class PowerGuard : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private bool _active;

    public void SetTransferActive(bool active)
    {
        if (_active == active)
        {
            return;
        }

        _active = active;
        _ = SetThreadExecutionState(active ? EsContinuous | EsSystemRequired : EsContinuous);
    }

    public void Dispose() => SetTransferActive(false);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}
