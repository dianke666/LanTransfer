# 跨端互通测试

在同一台 Windows 电脑上启动两个命令行对端，用各自真实的 Protocol、Domain、Engine（SessionManager、PairingService、TextService、FileTransferEngine、Noise 握手与记录层）经真实 TCP 套接字互通：

| 对端 | 位置 | 引擎 |
| --- | --- | --- |
| JVM `peer-cli` | `android/tools/peer-cli` | Android 端 `:core:engine`（设备类型 ANDROID，文件名规则 ANDROID） |
| .NET `PeerCli` | `windows/tools/LanTransfer.PeerCli` | Windows 端 `LanTransfer.Engine`（设备类型 WINDOWS，文件名规则 WINDOWS） |

场景脚本 `run-interop.ps1` 经两端的 stdin / stdout（JSON Lines）驱动，每个场景按两个方向各运行一遍：先以 .NET 为 A、JVM 为 B，再交换。任何不一致或超时都以非零退出码结束，打印失败的场景、原因和两端日志的末尾。

## 本地运行

需要 JDK 17、.NET SDK（版本见 `windows/global.json`）与 Windows PowerShell 5.1 或 PowerShell 7。

```powershell
# 1. 构建两个对端
cd android;  .\gradlew.bat :tools:peer-cli:installDist; cd ..
cd windows;  dotnet build tools/LanTransfer.PeerCli -c Release; cd ..

# 2. 运行全部场景（两个方向，约 1–2 分钟）
powershell -NoProfile -ExecutionPolicy Bypass -File interop-tests/run-interop.ps1
```

`java` 取自 `JAVA_HOME`（否则取 PATH），`dotnet` 取自 `DOTNET_ROOT`（否则取 PATH）。常用参数：

| 参数 | 说明 |
| --- | --- |
| `-Direction DotnetFirst` / `JvmFirst` | 只运行一个方向（默认 `Both`） |
| `-Nightly` | 运行仅夜间执行的场景；不指定时取环境变量 `LT_INTEROP_NIGHTLY`（`true` 即开启） |
| `-RandomFileBytes <n>` | 多文件场景中随机文件的大小（默认 5 MiB + 123 B，夜间 256 MiB + 123 B） |
| `-HugeFileBytes <n>` | 夜间大文件的大小（默认 4.5 GiB） |
| `-WorkDir <目录>` | 工作目录（默认 `interop-tests/build/`，每次运行前清空） |

每个对端的工作目录（如 `build/dotnet-first/peer-a-dotnet/`）中有 `peer.log`（收到的命令、回复、Session 事件、配对与传输提示、任务状态变化）、`received/`（接收目录）和 `texts/`（收到的文字原样写出的 UTF‑8 文件）。CI 失败时这些日志作为制品 `interop-peer-logs` 上传。

## 场景与检查

| 场景 | 检查 |
| --- | --- |
| 发现 | 两端经（映射后的）UDP 公告看到对方：名称、设备类型、协议版本 1.0、来源地址与监听端口正确，尚未信任 |
| 验证码配对（手动地址） | B 按 A 的地址手动连接（`Target.Address`）；两端显示的 6 位验证码相同；A 接受后双方结果为 SUCCESS，信任列表中对方的设备 ID、公钥、设备类型、名称正确，Session 已建立 |
| 解除配对 | A 解除配对后不再信任 B，双方 Session 关闭；B 随后发文字时 A 以 NOT_TRUSTED 拒绝，B 端该文字为 FAILED |
| 验证码配对（设备列表） | A 从发现到的设备列表中选择 B（`Target.Device`，点选配对），角色与上一项相反；检查同上。随后 B 解除配对，双方 Session 关闭 |
| 扫码配对 | A 显示二维码（脚本把二维码文本交给 B），B 扫描后双方 SUCCESS（A 的角色为 QR_DISPLAY），B 记录了 A 的地址与端口 |
| 文字（双向） | 多种文字、组合字符、零宽字符、U+FEFF、U+10FFFF、CR / LF / CRLF 的短文本，150 000 字节的长文本，恰好 1 MiB 的文本：发送方为 DELIVERED；接收方消息 ID、顺序、UTF‑8 字节完全一致；1 MiB + 1 字节在发送方本机被拒绝（TOO_LONG） |
| 文件（双向） | 一个 Offer 中含空文件、多 MiB 随机文件和非 ASCII 文件名（中文、带变音符号的拉丁字母、emoji）的文件：Offer 中的名称与大小正确；两端 COMPLETED；保存的文件名与原名相同，大小与 SHA‑256 一致；不留下临时文件 |
| 拒绝 | 接收方拒绝 Offer，两端均为 REJECTED，不留下文件 |
| 传输中收发文字、发送方取消 | 发送方限速后，传输进行中两端互发文字并按字节核对；随后发送方取消：发送方 CANCELLED、接收方 PEER_CANCELLED，接收方没有该文件也没有临时文件 |
| 接收方取消 | 同上，由接收方取消 |
| 中断与续传 | 传输中途接收方断开全部连接，两端进入 INTERRUPTED；接收方点“继续”，按记录的地址以可信设备直连，传输完成且 SHA‑256 一致；续传后接收方读到的字节数少于“文件大小 − 已落盘字节 + 2 MiB”（确认是续传而不是重传） |
| 源文件修改后续传 | 中断后发送方改写源文件（内容与大小都变），由发送方点“继续”（按发现得到的地址连接接收方）；续传计划为 RESTART，接收方保存的文件与修改后的内容一致 |
| 中断后取消（待送达的取消） | 中断后发送方取消“已中断”的任务；接收方再次连接（发一条文字）后收到取消通知，任务变为 PEER_CANCELLED 并删除临时文件 |
| > 4 GiB 文件（仅夜间） | 4.5 GiB 的全零文件，大小与偏移超出 32 位，SHA‑256 一致 |
| 退出 | 两端收到 `shutdown` 后以退出码 0 结束 |

## 地址映射

两个引擎都按生产规则检查地址：出站目标必须是私有 IPv4、落在本机某个接口的子网内、且不是本机地址（`AddressRules.classify` / `LocalNetworkGuard`），入站连接的本地地址必须属于某个接口、来源在该接口子网内。两个对端在同一台电脑上用真实地址互连时，目标等于本机接口地址，会被判为 Self 而拒绝。

因此两端使用测试用的 `NetworkMonitor` 与 `Transport` 端口实现（引擎代码与检查不变）：

- 每个对端只报告一个虚拟以太网接口 `interop0`：A 为 `192.168.77.1/24`，B 为 `192.168.77.2/24`；
- 实际套接字使用回环地址 `127.0.77.N`：监听绑定本端的 `127.0.77.N`，出站连接先绑定本端的回环地址再连接对方的回环地址；
- 连接的本地 / 对端地址从 `127.0.77.N` 映射回 `192.168.77.N` 后交给引擎，因此引擎看到的是同一子网内两个不同的私有地址；
- 发现（UDP）：接收套接字绑定 `127.0.77.N`，发往定向广播 `192.168.77.255` 或组播组的公告改为发给 `127.0.77.1`–`127.0.77.8` 中其他各端的单播；UDP 端口统一加 1000（发现端口 42581 → 43581），本机运行着正式客户端时（它独占 `0.0.0.0:42581`）也能绑定，且不会与它互相收发公告。

传输层另外提供测试控制：`throttle`（每个连接写出限速，用于在传输中途取消或断开）、`dropConnections`（立即关闭全部 TCP 连接，模拟网络中断）和 `netStats`（读写字节计数）。

## 控制接口

每行一个 JSON 对象，只含 ASCII（非 ASCII 写成 `\uXXXX`）。对端启动成功后先输出 `{"event":"ready","deviceId":…,"publicKey":…,"deviceType":…,"address":…,"port":…,"receiveDir":…}`；之后对每个请求 `{"id":N,"cmd":"…",…}` 回复 `{"id":N,"ok":true,…}` 或 `{"id":N,"ok":false,"error":"…"}`。请求并发处理，回复可能乱序，按 `id` 对应。stdin 关闭时对端关闭网络并退出。

状态、结果与失败原因在两端都按大写下划线形式输出（如 `AWAITING_USER`、`PEER_CANCELLED`、`NOT_TRUSTED`）。等待类命令接受 `timeoutMs`（默认 30 s），超时时回复错误并附上当前状态。

| 命令 | 参数 | 回复 |
| --- | --- | --- |
| `qrShow` / `qrHide` | — | `text`（二维码文本）/ — |
| `qrScan` | `text` | `result`、`failure` |
| `pair` | `address`、`port`（手动连接）或 `device`（设备列表中的设备 ID）、`force` | `result`、`failure` |
| `devices` / `waitDevice` | — / `deviceId` | 发现状态与设备列表 / `device`：`deviceId`、`name`、`deviceType`、`version`、`address`、`port`、`trusted` |
| `waitPairing` | `state`：`REQUEST`（验证码已就绪）/ `SHOWING_CODE` / `IDLE` | `requestId`、`sas`、`peerId`、`peerName` |
| `respondPairing` | `requestId`、`accept` | — |
| `waitPairingNotice` | `role`（可选） | 下一条（该角色的）配对结束提示：`result`、`role`、`peerId`、`failure` |
| `trusted` | — | `devices`：`deviceId`、`name`、`deviceType`、`publicKey`、`autoAccept`、`lastAddress`、`lastPort` |
| `unpair` | `peer` | `store` |
| `sessions` / `waitSession` | — / `peer`、`open` | `peers` / — |
| `sendText` | `peer`、`file`（UTF‑8 文件，内容即要发送的文字） | `result`、`messageId` |
| `waitText` | `peer`、`messageId`、`status` | `status` |
| `waitReceivedTexts` | `peer`、`count` | `texts`：`messageId`、`status`、`bytes`、`sha256`、`file`（写出的 UTF‑8 文件） |
| `sendFiles` | `peer`、`files`（完整路径列表） | `result`、`transferId`、`failure` |
| `waitOffer` | — | 下一个等待确认的接收任务 `task` |
| `accept` / `reject` / `cancel` | `transferId` | — |
| `resume` | `transferId` | `result`、`failure` |
| `task` / `waitTask` / `waitProgress` | `transferId` / 加 `states` / 加 `bytes` | `task`：`state`、`interrupt`、`transferred`、`total`、`files`（`name`、`size`、`state`、`persisted`、`finalName`、`fullPath`、`sha256`） |
| `throttle` | `bytesPerSec`（0 为不限速） | — |
| `dropConnections` | — | `closed` |
| `netStats` | `reset` | `bytesRead`、`bytesWritten` |
| `shutdown` | — | 关闭网络后退出（退出码 0） |

`waitTask` 在任务进入 `states` 之外的终态时立即回复错误。

## 尚未覆盖

`tasks.md` 任务 22 规划的以下内容尚未实现：记录层故障注入代理（延迟、比特翻转、重放、重排、注入其他 Session 的 record）、协议主 / 次版本差异（`--proto`，EngineHost 目前不接受协议版本参数）、非法 UTF‑8 注入、公钥不一致（需要用同一设备 ID、不同密钥重启对端）、3 个对端并行，以及 Property 51 的差分测试。
