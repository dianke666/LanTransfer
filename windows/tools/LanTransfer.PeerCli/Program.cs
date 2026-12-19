using LanTransfer.Domain;
using LanTransfer.PeerCli;

// .NET 命令行对端（interop-tests/README.md）：用 Windows 端真实的 Protocol / Domain / Engine，经 stdin / stdout 的
// JSON Lines 控制接口由场景脚本驱动。启动参数：
//   --address 192.168.77.N   本端的虚拟局域网地址（实际套接字使用 127.0.77.N）
//   --work <目录>            工作目录：received\（接收目录）、texts\（收到的文字）、cache\、peer.log
//   --name <名称>            设备显示名称（默认 peer-dotnet）

Ipv4? address = null;
string? work = null;
var name = "peer-dotnet";
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length)
    {
        return Usage($"missing value for {args[i]}");
    }

    switch (args[i])
    {
        case "--address":
            address = AddressRules.ParseIpv4(args[i + 1]);
            if (address is not { } a || !AddressMap.IsVirtual(a))
            {
                return Usage("--address must be 192.168.77.1-254");
            }

            break;
        case "--work":
            work = Path.GetFullPath(args[i + 1]);
            break;
        case "--name":
            name = args[i + 1];
            break;
        default:
            return Usage($"unknown option {args[i]}");
    }
}

if (address is null || work is null)
{
    return Usage("--address and --work are required");
}

using var peer = new PeerController(address.Value, work, name);
return await peer.RunAsync().ConfigureAwait(false);

static int Usage(string message)
{
    Console.Error.WriteLine($"LanTransfer.PeerCli: {message}");
    Console.Error.WriteLine("usage: LanTransfer.PeerCli --address 192.168.77.N --work <dir> [--name <name>]");
    return 2;
}
