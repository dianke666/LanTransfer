# 审计问题跟踪

这份文档记录历次审计发现的问题、修复状态和修复记录，便于逐项跟进。

- 本仓库是公开的。待修复的问题只列编号、级别、平台和一句话摘要，不写触发步骤和代码位置；修复之后再在“修复记录”里写明改动和验证结果。
- 状态取值：
  - 已修复（提交号）：已修复，括号里是提交号。
  - 已修复（未提交）：已在工作区修复，尚未提交。
  - 待修复：还没处理。
  - 暂停（iOS）：iOS 相关问题按用户要求暂停。
  - 已接受：经用户确认保持现状。
- 级别：
  - 高：未认证即可执行代码、读写任意文件、绕过配对，或读取传输内容。
  - 中：数据丢失或损坏、持久拒绝服务、崩溃循环、隐私泄露。
  - 低：加固缺口、有界的拒绝服务。
  - 缺陷：没有安全影响的功能错误。

最后更新：2026-12-19。

## 1. 当前统计（2026-12-17 审计，基于 dd98539）

| 级别 | 合计 | 待修复 | 暂停（iOS） | 已接受 | 已修复 |
|---|---|---|---|---|---|
| 高 | 0 | 0 | 0 | 0 | 0 |
| 中 | 9 | 0 | 1 | 1 | 7 |
| 低 | 25 | 0 | 4 | 0 | 21 |
| 缺陷 | 23 | 0 | 6 | 0 | 17 |
| 合计 | 57 | 0 | 11 | 1 | 45 |

同时影响 iOS 和 Android / Windows 的问题，按 Android / Windows 的状态计数，iOS 部分随 iOS 暂停。

## 2. 待修复与暂停（2026-12-17 审计）

已修复项随 2942473 提交，installer 版本核对的后续修正见 92aa7cf。

### 中

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| AU-M1 | iOS | 已配对对端可用越界数值让应用崩溃 | 暂停（iOS） |
| AU-M2 | Android | 握手超时在真机上不生效，入站名额可被长期占用 | 已修复 |
| AU-M3 | 三端 | 超长文件名使文件引擎长时间卡住 | 已修复（iOS 暂停） |
| AU-M4 | Android、Windows（iOS 部分） | 文件邀请没有数量和频率限制 | 已修复（iOS 暂停） |
| AU-M5 | 三端 | 出站队列没有上限，可被对端耗尽内存 | 已修复（iOS 暂停） |
| AU-M6 | Android（Windows 部分） | 内存中的文字条目没有上限，可导致崩溃 | 已修复 |
| AU-M7 | Android 8/9 | 同时完成的同名接收文件可能互相覆盖 | 已修复 |
| AU-M8 | Windows 安装程序 | 安装到非默认目录时存在提权风险 | 已修复（安装脚本已在 CI 编译通过） |
| AU-M9 | 三端 | 发起方不核对验证码，配对可被冒充 | 已接受（见第 4 节） |

### 低

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| AU-L1 | Windows、iOS | 发现列表中未配对设备没有数量上限 | 已修复（iOS 暂停） |
| AU-L2 | Windows、Android | 文件名含孤立代理项时发送连接失效 | 已修复 |
| AU-L3 | Windows | 临时文件被外部截短时续传校验可能失效 | 已修复 |
| AU-L4 | Windows | 打开前需确认的高风险类型列表不全 | 已修复 |
| AU-L5 | 三端 | 文件名中的双向控制字符可伪装扩展名 | Android、Windows 已修复；iOS 暂停 |
| AU-L6 | Windows | 部分设置写入失败时界面与实际状态不一致 | 已修复 |
| AU-L7 | Windows | 临时目录未检查重解析点 | 已修复 |
| AU-L8 | Windows | 全局互斥体可被其他用户抢占，影响安装和卸载 | 已修复（安装脚本已在 CI 编译通过） |
| AU-L9 | Windows | 已删除的文字仍残留在数据库文件中 | 已修复 |
| AU-L10 | CI | 发布构建所用工具未固定版本 | installer 已修复（CI 已运行通过）；iOS 部分暂停 |
| AU-L11 | Android | 复制分享文件时长时间持锁且没有超时（dd98539 引入） | 已修复 |
| AU-L12 | Android | 打开收到的文件时由对端提供的类型决定打开方式 | 已修复 |
| AU-L13 | Android | Keystore 不可用时身份私钥未加密保存 | 已修复 |
| AU-L14 | Android、iOS | 入站来源接口检查在部分情况下退化 | Android 已修复（Windows 同样代码一并修复）；iOS 暂停 |
| AU-L15 | Android | 写入剪贴板时未标记敏感内容 | 已修复 |
| AU-L16 | 三端 | 入站配对请求未检查与已信任设备的公钥是否一致 | Android、Windows 已修复；iOS 暂停 |
| AU-L17 | 三端 | 发现公告的地址优先于已验证的地址 | Android、Windows 已修复；iOS 暂停 |
| AU-L18 | 三端 | 离开二维码界面后配对令牌仍然有效 | Android、Windows 已修复；iOS 暂停 |
| AU-L19 | 三端 | 重复的传输 ID 会覆盖已有记录 | Android、Windows 已修复；iOS 暂停 |
| AU-L20 | 三端 | 续传时文件大小可被改大且不重新检查空间 | Android、Windows 已修复；iOS 暂停 |
| AU-L21 | 三端 | 写入失败后对端可直接让任务恢复写入 | Android、Windows 已修复；iOS 暂停 |
| AU-L22 | iOS | 文件消息未校验任务所属的对端 | 暂停（iOS） |
| AU-L23 | iOS | 安全警告没有去抖 | 暂停（iOS） |
| AU-L24 | iOS | 发起方遇到公钥不一致时不显示安全警告 | 暂停（iOS） |
| AU-L25 | iOS | 数据库未排除出备份，未指定数据保护等级 | 暂停（iOS） |

### 缺陷

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| AU-D1 | Android、Windows | 接收方激活连接与回复“已接受”的顺序存在竞态 | 已修复 |
| AU-D2 | 规范 | 显示名称的控制字符规则与实现不一致 | 已修复 |
| AU-D3 | 规范 | Pending 阶段的限制未写入协议规范 | 已修复 |
| AU-D4 | iOS | 前导顺序、扫码校验、超长文字处理与另外两端不一致 | 暂停（iOS） |
| AU-D5 | Windows | 删除文件记录时弹出的确认框类型错误 | 已修复 |
| AU-D6 | Windows | 完整路径超过 260 个字符时无法保存 | 已修复 |
| AU-D7 | Windows | 删除记录后通知按钮可能打开另一个文件 | 已修复 |
| AU-D8 | Windows | 含控制字符的内容不弹出通知 | 已修复 |
| AU-D9 | Windows | 程序退出后点击通知按钮，按钮动作丢失 | 已修复（未手动验证） |
| AU-D10 | Android | 发送期间改动待发送列表会出错（dd98539 引入） | 已修复 |
| AU-D11 | Android | SAF 接收目录的可用空间计算错误 | 已修复（未在真机验证） |
| AU-D12 | Android | 超过 60 分钟的后台传输失去唤醒锁 | 已修复（未在真机验证） |
| AU-D13 | Android | 后台自动复制被误报为失败 | 已修复 |
| AU-D14 | Android 8/9 | “打开所在位置”总是失败 | 已修复（未在真机验证） |
| AU-D15 | Android | 通知缺少按钮，跳转位置和正文不正确 | 已修复（未在真机验证）；Windows 的同类问题一并修复 |
| AU-D16 | Android、Windows（iOS 疑似） | 停止网络后仍可能注册新的 Session | Android、Windows 已修复；iOS 暂停 |
| AU-D17 | 三端 | 提交与写库之间进程被结束，会重复接收文件 | Android、Windows 已修复（MediaStore / SAF 未在真机验证）；iOS 暂停 |
| AU-D18 | iOS | actor 重入导致已取消的任务恢复为“传输中” | 暂停（iOS） |
| AU-D19 | iOS | Session 关闭时取消任务，取消消息丢失 | 暂停（iOS） |
| AU-D20 | iOS | 拒绝文件邀请时接收方没有记录和提示 | 暂停（iOS） |
| AU-D21 | iOS | 发送失败时清空了待发送列表 | 暂停（iOS） |
| AU-D22 | iOS（Android 部分） | 传输中的记录可被删除 | Android 已修复；iOS 暂停 |
| AU-D23 | iOS | 并发提交同名文件时误判为写入失败 | 暂停（iOS） |

## 2a. 2942473 修复代码复查（2026-12-18，Android、Windows）

复查范围是 dd98539..2942473 中 Android 与 Windows 的改动，iOS 不在范围内。编号前缀 RV。另有 1 条是已接受的 R1 余留风险（反复重连可占满未配对入站名额），不新增。

统计：合计 20 = 中 4、低 3、缺陷 13（RV-M4 是修复 RV-M3 时发现的），全部已修复，未提交。标注“需真机确认”“需手动确认”的项，代码路径有测试，平台行为还要在真机或 Windows 电脑上确认。

### 中

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| RV-M1 | Windows | 构造的超长文件名仍可让文件引擎长时间卡住（AU-M3 修复不完整） | 已修复 |
| RV-M2 | Android、Windows | 文件邀请的数量上限可绕过，记录和内存仍可被持续撑大（AU-M4 修复不完整） | 已修复 |
| RV-M3 | Android（Windows 同样代码） | 启动恢复时仍一次读入全部文字正文，可导致内存溢出（AU-M6 修复不完整） | 已修复 |
| RV-M4 | Android、Windows | 传输记录页仍一次读入全部文字正文，可导致内存溢出（修复 RV-M3 时发现） | 已修复 |

### 低

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| RV-L1 | Android | 对端可在续传时让接收方删除已收到的文件（改动前已有） | 已修复 |
| RV-L2 | Windows | 打开前需确认的高风险类型仍不全（AU-L4 修复不完整） | 已修复 |
| RV-L3 | Android | 复制分享文件时打开与读取信息没有超时（AU-L11 修复不完整） | 已修复 |

### 缺陷

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| RV-D1 | Android | Android 10+ 默认目录下找回已提交文件可能失效（AU-D17 修复不完整，需真机确认） | 已修复（MediaStore 部分需真机确认） |
| RV-D2 | Android、Windows | 提交失败后续传可能认领无关的同名文件 | 已修复 |
| RV-D3 | Android、Windows | 校验期间取消，文件仍会提交并保留 | 已修复 |
| RV-D4 | Android、Windows | 重名重试跳过最小序号，且可能空转 | 已修复 |
| RV-D5 | Android、Windows | 续传时未完成的文件可能被记为已完成（改动前已有） | 已修复 |
| RV-D6 | Android、Windows | 最近地址失效为本机或其他服务时不回退公告地址（AU-L17 回归） | 已修复 |
| RV-D7 | Android、Windows | 第一个地址认证后连接预算只剩一半（AU-L17） | 已修复 |
| RV-D8 | Android | 唤醒锁续期被推迟，长时间传输中会短暂失去唤醒锁（AU-D12 回归） | 已修复 |
| RV-D9 | Android | 复制分享文件期间，本批读授权可能被释放（AU-L11 副作用） | 已修复 |
| RV-D10 | Android | 部分提交失败被当成成功（改动前已有） | 已修复 |
| RV-D11 | Windows | 云同步目录中的占位符被当成链接，接收失败（AU-L7 回归，需实测确认） | 已修复（需在 OneDrive 目录实测确认） |
| RV-D12 | Windows | 完整路径超过 260 个字符的文件无法打开或定位（AU-D6 后续，需实测确认） | 已修复（打开与选中需手动确认） |
| RV-D13 | Android | 身份文件写入在改名失败时退回非原子覆写（改动前已有） | 已修复 |

## 2b. 发布前检查（2026-12-19，Android、Windows，基于 9ddf7cb）

检查范围是 Android 与 Windows 的发布构建、安装程序、跨端协议一致性、安全面和 9ddf7cb 的改动，iOS 不在范围内。编号前缀 RC。

统计：合计 20 = 低 3、缺陷 17，全部已修复（RC-7 部分场景未实现），未提交；修复记录见第 5 节末尾。

### 低

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| RC-8 | Windows | VPN 与虚拟网卡被当作局域网接口 | 已修复 |
| RC-10 | Windows | 写入剪贴板的文字进入剪贴板历史与云剪贴板 | 已修复（需实测 Win+V） |
| RC-11 | Android、Windows | 局域网内任意主机可让二维码配对令牌失效 | 已修复 |

### 缺陷

| 编号 | 平台 | 摘要 | 状态 |
|---|---|---|---|
| RC-1 | Windows | 未安装 Windows App Runtime 的电脑上系统通知可能全部不显示（依赖库缺陷） | 已修复（需在干净系统上确认） |
| RC-2 | Android | release 构建没有配置签名 | 已修复（正式 keystore 由维护者生成） |
| RC-3 | Windows | 完整路径超过 260 个字符的文件仍无法打开（RV-D12 修复无效） | 已修复（需手动确认打开） |
| RC-4 | Android | 前台服务快速启停时应用可能被系统终止 | 已修复（需真机确认） |
| RC-5 | Android | 分享页顶栏被状态栏遮挡 | 已修复（需真机确认） |
| RC-6 | Android | 状态栏图标颜色不随应用内主题变化 | 已修复（需真机确认） |
| RC-7 | Android、Windows | 没有跨端互通测试 | 已修复（主要场景已覆盖，版本差异、故障注入等未实现） |
| RC-9 | Windows | 安装与卸载总提示程序在其他会话中运行，静默安装无法完成 | 已修复（需手动运行 installer.yml 并实测） |
| RC-12 | Android、Windows | 启动恢复中途读取失败时，未送达的文字无法重试（RV-M3 引入） | 已修复 |
| RC-13 | Android | 复制分享文件在超时边界上可能不关闭文件 | 已修复 |
| RC-14 | Windows | 版本号没有传递到程序和安装包 | 已修复 |
| RC-15 | Windows | 没有应用图标；安装体积包含大量未使用的组件 | 已修复 |
| RC-16 | Android | 对话输入框与键盘间多出空隙；release 包未在 CI 中运行；混淆映射未存档；安装包带无用文件 | 已修复 |
| RC-17 | 文档 | 构建命令与测试数量过时 | 已修复 |
| RC-18 | Android、Windows | 规范与实现不一致，个别校验两端行为不同，测试向量清单检查不完整 | 已修复 |
| RC-19 | Windows | 防火墙状态检查不考虑域网络和组策略 | 已修复 |
| RC-20 | CI | 打标签构建安装包前不运行测试 | 已修复 |


## 3. 已修复

### 3.1 第一轮审计（7779520）

| 编号 | 平台 | 问题 |
|---|---|---|
| W1 | Windows | TCP accept 出现异常后，监听永久停止 |
| W2 | Windows | 记录列表取的是最早的而不是最新的 1 万条 |
| W3 | Windows | 防火墙状态检查误报需要修复 |
| W4 | Windows | 身份文件遇到暂时性错误时被重置 |
| W5 | Windows | 缺少全局异常处理 |
| W6 | Windows | 记录页不实时刷新 |
| W7 | Windows | 会话气泡每次更新都全部重建 |
| W8 | Windows | 单实例管道名跨用户冲突，失败后无限重试 |
| W9 | Windows | 默认程序为应用商店应用时被判为“没有可打开的应用” |
| W10 | Windows | UDP 端口允许其他进程复用 |
| W11 | Windows | 读取剪贴板没有长度边界 |
| W12 | Windows | 删除文字缓存时可能删到缓存根目录 |
| W13 | Windows | 安装脚本忽略防火墙修复的退出码 |
| W14 | Windows | 删除、清空记录时忽略存储失败 |
| A1 | Android | MediaStore 待定项查不到，续传写出零填充的前缀 |
| A2 | Android 8/9 | 没有申请存储权限，接收失败 |
| A3 | Android | 重建 Activity 时重复处理分享内容 |
| A4 | Android | 导出的 MainActivity 可被伪造分享；file:// 引用可读取私有文件 |
| A5 | Android | 在主线程访问 Room，失败时没有提示 |
| A6 | Android | 前台服务频繁重启 |
| A7 | Android | 记录页按进度刷新频率反复加载 |
| A8 | Android | 选择器和分享传入的文件读权限丢失（dd98539 补全分享部分） |
| A9 | Android | 身份读取遇到暂时性错误时被重置 |
| A10 | Android | 后台传输结束后网络不关闭 |
| A11 | Android 12+ | 前台服务启动失败时没有提示 |
| A12 | Android | MulticastLock 泄漏 |
| A13 | Android | 通知中的“查看记录”不跳转 |
| A14 | Android | 进程重建后会话页空白 |
| A15 | Android | 记录列表取的是最早的 1 万条 |
| A16 | Android | 主线程上执行 IO |
| A17 | Android | 会话中已结束的文件卡片消失 |
| T1 | Kotlin、C# | 续传计时包含接收方重新计算哈希的时间，大文件续传超时 |
| T2 | Kotlin、C# | 接收写盘循环的异常导致崩溃或停止 |
| T3 | Kotlin | 接收队列等待超时时可能丢失数据块 |
| T4 | C# | 取消令牌源没有释放 |
| T5 | Kotlin、C# | 提交与断开、续传、取消并发时状态错乱 |
| T6 | Kotlin、C# | 已结束的任务在内存中无限累积 |
| T7 | Kotlin | 续传可能永久挂起 |
| T8 | Kotlin、C# | actor 命令出现异常后，调用方永远等不到结果 |
| T9 | Kotlin、C# | 为 T1–T8 补充测试 |
| S1 | Kotlin、C# | TLV 解码按固定 256 项分配内存，列表数量没有上限 |
| S2 | Kotlin、C# | 意外的 PAIR_COMPLETE 提前激活连接，Pending 收件箱没有上限 |
| S3 | Kotlin、C# | Session 关闭通知可能早于它的最后几条消息 |
| S4 | Kotlin、C# | 手动地址连接失败后残留连接尝试，之后的连接一直等待 |
| S5 | Kotlin、C# | 文字服务 actor 没有按命令捕获异常 |
| S6 | Kotlin、C# | 文字状态占用的内存无界增长 |
| S7 | Kotlin、C# | 补全 Windows 保留设备名 |
| S8 | Kotlin、C# | 测试用内存存储的排序与正式存储一致 |
| S9 | Kotlin、C# | 为 S1–S6 补充测试 |
| IC1 | iOS | TLV 解码内存与列表上限 |
| IC2 | iOS | 意外的 PAIR_COMPLETE；激活时检查角色，违规时回复 NOT_TRUSTED |
| IC3 | iOS | 握手与连接没有截止时间 |
| IC4 | iOS | 强制配对时跳过了公钥不一致检查 |
| IC5 | iOS | 重新配对后保留旧的“自动接收”设置 |
| IC6 | iOS | 入站来源检查没有按接收接口进行（2026-12-17 审计发现不完整，见 AU-L14） |
| IC7 | iOS | 握手失败被映射为协议错误 |
| IC8 | iOS | 记录层完整性错误丢弃了它之前的有效数据块 |
| IC9 | iOS | 接收方把发起方的临时源端口记为最近端口 |
| IC10 | iOS | iOS 之间同时互连时不去重 |
| IC11 | iOS | 发送方没有 4 MiB 未确认窗口 |
| IC12 | iOS | 每个数据块都写库并发布快照 |
| IC13 | iOS | 接收方不检查数据块偏移是否连续 |
| IC14 | iOS | 会话显示已结束任务；删除会话的引擎部分 |
| IC15 | iOS | 补全 Windows 保留设备名 |
| IC16 | iOS | 文字服务与 Kotlin / C# 一致 |
| IA1 | iOS | 文件选择器返回的 URL 丢失安全作用域 |
| IA2 | iOS | 分享扩展交接可能丢失 |
| IA3 | iOS | 网络失败后不再恢复 |
| IA4 | iOS | Keychain 遇到暂时性错误时重置身份 |
| IA5 | iOS | 后台任务到期处理 |
| IA6 | iOS | 存储的是绝对路径，重装后失效 |
| IA7 | iOS | 侧载安装时 App Group 可能不存在 |
| IA8 | iOS | 发现服务实际不可用时仍显示运行中 |
| IA9 | iOS | SQLite 事务错误未处理 |
| IA10 | iOS | 所有 iPhone 默认同名 |
| IA11 | iOS | 临时文件与暂存副本清理 |
| IA12 | iOS | 记录列表取的是最早的 1 万条 |
| IA13 | iOS | 移植“显示已结束任务”和“删除会话”界面 |
| IA14 | iOS | 添加隐私清单 |

### 3.2 第二轮审计（7779520）

| 编号 | 平台 | 问题 |
|---|---|---|
| R1 | 三端 | 未配对入站连接数加上限；Pending 阶段按帧头拒绝 |
| R2 | 三端 | 删除会话与注册 Session 并发时，连接仍可注册成功 |
| R3 | 三端 | 解除配对忽略删除信任的结果 |
| R4 | 三端 | 任何 intent 的连接收到 ACCEPTED 都会被激活 |
| R5 | 文档 | 列表超过 1000 项的处理未写入规范 |
| R6 | 三端 | 已移出内存的已完成任务收到续传请求时回复“未知任务” |
| R7 | 三端 | 删除会话时没有撤销已移出内存任务的通知 |
| R8 | C#（Kotlin 同步） | 端口抛出取消异常后 actor 循环永久退出 |
| SC1 | iOS | 写库失败时仍回复 TEXT_ACK |
| SC2 | iOS | 会话关闭通知早于已收到的消息 |
| SC3 | iOS | 移出已结束任务时未保护仍在校验的任务 |
| SC4 | iOS | 启动时监听失败不重试 |
| SC5 | iOS | 被丢弃的 PendingConnection 没有关闭 |
| IA-R1 | iOS | 后台任务句柄被覆盖 |
| IA-R2 | iOS | 停止网络前未确认仍在后台 |
| IA-R3 | iOS | 删除会话失败时也提示成功 |
| IA-R4 | iOS | 同一文件重复加入待发送列表 |
| IA-R5 | iOS | 启动可能等待最多 60 s |
| IA-R6 | iOS | 分享扩展缺少隐私清单 |

### 3.3 其他修复

| 提交 | 平台 | 问题 |
|---|---|---|
| a1d106d | Kotlin、C# | 连接关闭后、注销前仍会拿到已关闭的 Session |
| a1d106d | Windows | 删除会话后残留已保存文件的缓存 |
| a1d106d | Kotlin | 超出文件大小的数据块、越界的续传计划按协议错误处理（与 C# 一致） |
| a1d106d | Android | 身份读取先短暂重试，仍失败时提示并允许重试 |
| 4bacf42 | iOS | 已关闭 Session 窗口；“以 .txt 发送”加 UTF‑8 BOM |
| 87c8792 | iOS | “以 .txt 发送”的文件名与规范一致 |
| dd98539 | Kotlin、C# | 注册前在锁外读取信任，避免存储写入阻塞 Session 查询 |
| dd98539 | Windows | 打开可执行类文件前确认（需求 19.12） |
| dd98539 | Android | 无法持久授权的分享文件复制为私有副本（需求 14.11） |

## 4. 已接受的风险

| 编号 | 说明 | 决定日期 |
|---|---|---|
| AU-M9 | 配对时发起方只确认一次、不核对验证码（需求 7.5）。冒用设备 ID 的攻击者可能冒充目标设备完成配对。 | 2026-12-17 |
| R1 余留 | 未配对入站名额（全局 16、每 IP 4）可被 4 个 IP 占满，期间可信设备的入站 Session 也会被拒绝 | 2026-12-11 |
| — | Windows 防火墙“系统提示创建的规则”按名称识别，可能误匹配用户自建的同名规则 | 2026-12-11 |
| — | Android Keystore 永久不可用时一直停在“重试”（D4） | 2026-12-11 |
| — | 超过 512 MiB 或空间不足时，分享文件不复制，离开应用后可能无法续传（会提示用户） | 2026-12-17 |
| — | 删除会话时保留已接收的文件 | 2026-12-11 |
| — | iOS 写库失败的文字在前台不显示 | 2026-12-11 |
| — | 配对保存阶段断开时，删除信任但不关闭 Session（此时一般还没有 Session） | 2026-12-17 |

## 5. 修复记录

按完成顺序追加，每项写明：编号、改动、测试、验证结果、提交号（全部修完后统一提交）。

### AU-M2 握手超时在 Android 真机上不生效（2026-12-17）
- 原因：握手的截止时间靠协程取消实现，Android 套接字的读写是阻塞调用，取消打断不了；到期时也没有关闭套接字。连上后不发数据的连接会一直占着未配对入站名额，出站握手遇到不回应的端口也会一直挂起。测试用的内存网络可以取消读取，所以没有暴露。
- 改动（Kotlin，`Handshake.kt`）：新增 `guardHandshake` 看门狗，发起方和接收方的握手都包在里面。到截止时刻后再过 500 ms 仍未结束就关闭连接，阻塞的读写随之返回，失败原因仍是握手本身给出的 NoVersionResponse / Timeout。看门狗和握手完成之间用一个原子状态互斥，成功的握手不会被误关。
- Windows、iOS 不受影响：Windows 用取消令牌中断 `ReceiveAsync`，iOS 到期时关闭套接字。
- 测试：`SessionManagerTest`“AU-M2：读取不响应取消（Android 阻塞套接字）……”。用读取不响应取消的传输模拟 Android 套接字：4 条静默连接占满名额，到期后名额归还、连接被关闭，可信设备随后能正常建立 Session。去掉看门狗的关闭动作后，这个测试失败。
- 验证：`:core:engine:test --tests SessionManagerTest` 32/32 通过。全量验证在全部修复完成后统一执行。

### AU-M3 超长文件名使文件引擎长时间卡住（2026-12-17）
- 原因：FILE_OFFER 中的文件名没有长度限制，最长约 2 MiB。文件名处理的 L 循环每轮只删 1 个码点，每轮的代价又与名称长度成正比，整体是 O(n²)。处理在引擎 actor 上同步执行，上百万字符的名称会让整个文件引擎卡住数小时，解除配对、删除会话也跟着等待。
- 改动（Kotlin、C# `FileNames`）：超过 510 个码点（上限 255 的 2 倍）的名称，进入 L 循环前先成批截短：
  - Windows 先做一次 L1；
  - 主干只保留前 510 个码点；
  - 扩展名超过 510 个码点时，保留前 510 个码点，再补一个字母，避免截短后以空格结尾而被 L1 提前去掉。
  - 截短后最多再循环几百轮。结果与原算法逐个删除完全相同，代码注释中写了论证。没有改变需求 16.4–16.10 的行为，测试向量不需要改。
- 测试（两端各 2 个）：
  - 用原算法作对照，对 400 组随机构造的超长名称（含空格串、“.”串、保留名前缀、代理对、CJK，以及超长扩展名）在两种规则下逐个比对；
  - 主干和扩展名各 100 万字符的名称在 2 秒内处理完，结果不超过上限。
  - 去掉扩展名截短后补的字母，对照测试失败。
- 验证：Kotlin `:core:domain:test` 105/105，C# Domain.Tests 113/113，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-M5 出站队列没有上限，可被对端耗尽内存（2026-12-17）
- 原因：连接的发送队列（P0 控制、P1 文字）没有上限，写出也没有超时，而“对方无响应”只看收到的帧。对端持续发消息、自己却不读取时，本机写出一直阻塞，对每条消息的回复都堆在队列里，例如对已完成任务的续传请求会回复一条含全部文件状态的 RESUME_STATE，最后耗尽内存。
- 改动（Kotlin、C# `Connection`）：
  - 入队时估算消息大小并累计，出队时扣除。文字按正文长度，FILE_OFFER 按文件名长度，RESUME_STATE / RESUME_PLAN 按项数，其余按固定开销。文件块走块源，不计入。
  - 积压超过 32 MiB 时，以“对方无响应”关闭连接，入队返回 false。
  - 正常情况下队列很快清空，文字最多积压 10 s（11.6），不会触到上限。
- 测试（两端各 2 个）：
  - 对端从不读取时，入队约 31 条 1 MiB 文字后连接以 PeerUnresponsive 关闭，之后入队返回 false；
  - 队列正常清空时，累计发送 48 MiB 也不关闭。
- 验证：Kotlin `ConnectionTest` 20/20，C# `ConnectionTests` 20/20，`dotnet build` 0 警告。
- 未改：对未知任务的每条消息仍回复一条，在 actor 上的处理代价有界，留作加固。iOS 未改（iOS 暂停）。

### AU-M4 文件邀请没有数量和频率限制（2026-12-17）
- 原因：已配对的对端可以不停地发 FILE_OFFER。每个 Offer 都会建任务并写库，空间不足、目录不可用这类预检拒绝也不例外。等待确认的任务 60 s 内一直留在内存里，每个 Offer 都要重新发布全部任务视图。对端持续发送时，数据库的增长速度接近网速，内存也会不断上涨。
- 改动（Kotlin、C# `FileTransferEngine.onOffer`）：
  - 同一对端处于等待确认、传输中或续传中的接收任务最多 16 个。超出后，新的 Offer 直接回复 REJECT，不建任务、不写库、不通知。
  - 预检拒绝（NO_SPACE、CANNOT_SAVE）按“对端 + 原因”节流，60 s 内只记录 1 个任务供界面显示，其余只回复。删除会话时清除该对端的节流记录。
- 测试（两端各 2 个）：
  - 等待确认的任务达到 16 个后，第 17 个被拒绝，接收方没有任务、也没有存储记录；处理掉一个后又能接收新的 Offer；
  - 同一原因的第 2 个预检拒绝不记录；Kotlin 另外验证 60 s 后会再次记录。
- 验证：Kotlin `FileTransferEngineTest` 23/23，C# `FileTransferEngineTests` 20/20，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-M6 内存中的文字条目没有上限，可导致崩溃（2026-12-17）
- 原因：会话条目带完整正文，数量没有上限；启动恢复时又一次性解码最多 1 万条正文。已配对的对端连发 1 MiB 的文字，可以让 Android 内存溢出。OOM 是 Error，会逃出 actor，每次启动都崩溃。
- 改动（Kotlin、C# `TextService`）：
  - 每个对端在内存中最多保留最新的 500 条会话条目，正文合计最多 4 Mi 个 UTF-16 码元（约 8 MiB），最新的一条总是保留。新消息追加和启动恢复都按这条规则裁剪。
  - 启动恢复改为先筛出能解码的记录（解码结果随即丢弃），再按对端从最新往前取，取满就停，内存中不再同时保留上万条正文。
  - 通知里的“复制”找不到内存中的条目时，照旧从历史读取原文。
- 用户可见的变化：会话页只显示每个对端最近的 500 条文字（正文很长时更少），更早的仍可在“传输记录”页查看和复制（20.2 不受影响）。
- 测试（两端各 2 个）：
  - 600 条历史恢复后只保留最新的 500 条，更早的原文仍可取出；Kotlin 另外验证新消息到达后仍为 500 条、最后一条是新消息；
  - 5 条约 1 MiB 的正文只保留最新的 4 条。
- 验证：Kotlin `TextServiceTest` 29/29，C# `TextServiceTests` 29/29，`dotnet build` 0 警告。

### AU-M7 同时完成的同名接收文件可能互相覆盖（2026-12-17）
- 原因：Android 的提交先查重名、再改名，中间不加锁。几个接收任务的写盘协程并行提交同名文件时，都会判定为不重名。`File.renameTo` 在 Linux 上会替换已有文件，先收到的文件因此丢失，两条记录指向同一个路径。受影响的是 Android 8/9 的默认目录，以及直接路径的接收目录。
- 改动（`AndroidReceiveStorage.commit`）：
  - 整个提交过程（查重名加改名）在一把锁内执行，MediaStore 和 SAF 分支同样串行。
  - 直接路径的改名改用 `Files.move`，不带 REPLACE_EXISTING，目标已存在时抛异常，然后换下一个序号重试，最多 256 次，与 Windows 的 MoveFileEx 不覆盖做法一致。其他应用碰巧建了同名文件时，也不会被覆盖。
- 测试：`AndroidAppFixesTest.commit_concurrentSameName_keepsEveryFile_andNeverOverwritesExisting`。目录里已有 same.txt，8 个线程同时提交同名文件：8 个结果名称各不相同，内容全部保留，已有文件不变。换回会覆盖的改名方式并去掉锁后，测试失败。
- 验证：`AndroidAppFixesTest` 17 项（1 项原有跳过）通过。
- 未确认：MediaStore 和 SAF 提供方遇到重名时的行为（改名还是覆盖），需要真机验证；加锁后，本应用内部的并发已经串行。

### AU-M8 安装到非默认目录时存在提权风险（2026-12-17）
- 原因：安装程序显示目录页，管理员可以把程序装到普通用户可写的位置（例如在 C:\ 下新建的文件夹）。卸载时的 `--remove-firewall` 和程序中的“修复防火墙规则”都会以管理员身份运行安装目录里的程序，低权限用户替换其中的 exe 或 DLL 就能借此提权。默认装在 Program Files 时不受影响。
- 改动（`windows/installer/LanTransfer.iss`）：
  - 设置 `DisableDirPage=yes`、`UsePreviousAppDir=no`，固定安装到 `{autopf}\LanTransfer`；
  - 新增 `PrepareToInstall`：安装目录不在 Program Files 下时（例如用 `/DIR` 指定），显示“只能安装到 Program Files 目录下”并停止安装；
  - design.md C7.4 补充“安装目录”一条。
- 验证：本机没有 Inno Setup 编译器，脚本没有编译过。`installer.yml` 工作流只在推送 `v*` 标签或手动触发时运行，需要在 GitHub 上手动触发一次来确认编译通过。
- 升级影响：以前装在非默认目录的旧版本，升级时会改装到 Program Files，旧目录中的文件不会自动删除。

### 阶段验证：中危修复完成后（2026-12-17）
- Windows：`dotnet build` 0 警告 0 错误；`dotnet test` 408/408（原 400，新增 8）。
- Android：protocol 64、domain 105、engine 191、app 21（1 项原有跳过）全部通过；assembleDebug 通过；lint 0 错误，警告 29 UseKtx、ObsoleteSdkInt、AppBundleLocaleChanges 各 1 个，与基线相同。
- 未验证：Inno Setup 脚本（AU-M8）没有编译。

### AU-L11 复制分享文件时长时间持锁且没有超时；AU-D10 发送期间改动待发送列表会出错（2026-12-17，dd98539 引入）
- AU-L11 原因：分享文件的复制在 `sourceGrantLock` 内进行，读取没有超时。分享方的数据一直不结束时，锁被一直占着，之后添加文件、清理副本全都等待，每次清理还会占住一个 IO 线程。
- AU-D10 原因：发送时先取待发送列表的快照，成功后把列表整个清空。建立连接最多要等 10 s，这期间：
  - 用户移除或清空文件，会触发清理，删掉仍在这次 Offer 里的副本；
  - 新加入的文件也会被一并清掉；
  - 再点一次“发送”，会生成两个相同的任务。
- 改动（`LanTransferApp`、`AndroidSharedFileCopies`、`MainViewModel.sendPendingFiles`）：
  - 复制移到锁外。复制前在锁内登记副本子目录名，清理时跳过登记中的目录，复制完再在锁内追加到列表并撤销登记。
  - 复制加看门狗：连续 30 s 读不到新数据就关闭输入流，这次复制放弃，改为引用原 URI，并按“临时授权”提示用户。
  - 新增 `beginSend` / `finishSend`：同一对端已有一次发送在进行时，忽略再次点击；进行中的那次发送所发出的文件计入清理时的引用集合；发送成功后只从列表移除这次发出的文件。引擎在 send 返回前已发布新任务，移除之后的清理仍能看到这些引用。
- 测试（`AndroidAppFixesTest` 新增 4 个）：
  - 永不结束的输入流在约 0.3 s 后放弃，不留下目录；
  - 清理跳过正在复制的目录；
  - 发送期间清空列表后，副本仍保留；发送成功后只移除发出的文件，副本不再被引用后删除；进行中再次 beginSend 返回 false；
  - 未发出时列表不变。
- 验证：`AndroidAppFixesTest` 21 项（1 项原有跳过）通过。

### AU-D5 删除文件记录时弹出的确认框类型错误（2026-12-17）
- 原因：`HistoryViewModel` 把“本地文件是否存在”当成“任务是否已中断”传给确认框。删除已完成、文件仍在的接收记录时，弹出的是“将取消整个任务”的两选项框，用户永远选不到“同时删除本地文件”（20.4）。删除已中断任务里没有本地文件的记录时，弹出的是三选一框，没有说明会取消整个任务（20.10）。这个问题从初始提交起就存在。
- 改动：
  - `HistoryViewModel` 改为传 `IsInterruptedTask`；
  - `MainWindow.ConfirmDeleteFileAsync` 自行判断本地文件是否存在，按 20.4 / 20.10 分三种情况显示：
    - 已中断且本地文件还在：说明将取消整个任务，三个选项；
    - 已中断、没有本地文件：两个选项；
    - 未中断：三个选项。
  - 没有新增文案。
- 验证：`dotnet build` 0 警告 0 错误。App 层没有自动化测试，对话框没有手动点过。

### AU-L3 临时文件被外部截短时续传校验可能失效（2026-12-17）
- 原因：Windows 的 `OpenAppend` 在临时文件比续传位置短时，不报错，而是把位置改成 0、清空文件重写。引擎仍按原位置计数，并沿用之前算好的前缀哈希，于是缺了开头的文件也能通过 SHA-256 校验，被当作完整文件提交。只有在续传期间临时文件被外部截短或删除才会触发，例如杀毒软件或同步软件动了它。
- 改动（`FileSystemReceiveStorage.OpenAppend`）：位置超过文件长度时返回 `Failed`，不清空文件，与 Android 第一轮 A1 的做法一致。引擎按写入失败处理，任务进入“已中断”。
- 测试：`AU_L3_open_append_fails_when_the_temp_file_is_shorter_than_the_offset`。位置在文件内时截断后追加；位置超过长度时返回失败，文件内容不变。
- 验证：Platform.Windows.Tests 33/33，Engine.Tests 194/194，`dotnet build` 0 警告。

### AU-L2 文件名含孤立代理项时发送连接失效（2026-12-17）
- 原因：NTFS 允许文件名里出现孤立代理项，Android 上其他应用提供的 DISPLAY_NAME 也可能带有这类字符。这样的名称原样放进 FILE_OFFER 后，写循环编码时会抛出异常：
  - C# 写循环静默退出，连接看起来仍然可用，但之后什么都发不出去，15 s 后被对端按“无响应”断开；
  - Kotlin 的异常会逃出协程，可能导致进程崩溃。
- 改动：
  - 发送方建任务时，文件名中的孤立代理项替换为 U+FFFD（Kotlin、C# `startSend`）；
  - 写循环在编码失败时以协议错误关闭连接（Kotlin、C# `Connection`），不再静默退出或抛出异常。
- 测试（两端各 2 个）：
  - 名称为 "a\uD800b.txt" 的文件，接收方看到的是 "a\uFFFDb.txt"，Offer 照常到达；
  - 直接把含孤立代理项的 FILE_OFFER 放进发送队列，连接以 ProtocolError 关闭。
- 验证：Kotlin `:core:engine:test` 193/193，C# Engine.Tests 196/196，`dotnet build` 0 警告。

### AU-L1 发现列表中未配对设备没有数量上限（2026-12-17，Windows）
- 原因：Android 在 20f7946 中给未配对设备的条目加了 256 的上限，C# 没有跟着改。局域网里的主机用随机设备 ID 高速发公告时，Windows 列表会不断增长，每个数据报都要复制整个列表并刷新界面，CPU 和界面都会被拖慢。
- 改动（C# `DeviceListReducer`）：新增 `MaxUntrusted = 256`，达到上限后不再加入新的未配对设备。已在列表中的条目照常更新，可信设备总是加入，与 Kotlin 一致。
- 测试：`AU_L1_untrusted_entries_stop_growing_at_the_cap_existing_ones_update_and_trusted_ones_always_join`（移植自 Kotlin 同名示例）。
- 验证：Domain.Tests 114/114，DiscoveryServiceTests 4/4，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-D1 接收方激活连接与回复“已接受”的顺序存在竞态（2026-12-17）
- 原因：接收方先把 ACCEPTED 放进发送队列，再把连接转为 Active。写循环可能立刻发出 ACCEPTED，对方随即发来文字或 FILE_OFFER。读循环处理这条消息时连接若仍是 Pending，会按“Pending 阶段收到应用消息”的规则关闭这个合法的 Session。窗口很窄，机器繁忙时才可能触发。
- 改动（Kotlin、C# `SessionManager.acceptSession`）：先调用 `activate()`，再入队 ACCEPTED。
- 测试：没有新增。触发需要对端在本机执行下一行代码之前完成一次往返，内存网络中无法稳定构造。
- 验证：Kotlin `:core:engine:test` 193/193，C# 全量 414/414。
- iOS 未改（iOS 暂停）。

### AU-D7 删除记录后通知按钮可能打开另一个文件（2026-12-17，Windows）
- 原因：通知按钮带的是文件的 file_index，`App.xaml.cs` 却按列表下标取文件（`ElementAtOrDefault(idx)`）。删除过同一任务中前面某个文件的记录后，列表下标与 file_index 错开，按钮会打开或定位另一个文件，最后一个文件则找不到。
- 改动：改为 `Files.FirstOrDefault(f => f.Index == idx)`。Android 按 file_index 查询，不受影响。
- 测试：App 层没有自动化测试。
- 验证：`dotnet build` 0 警告 0 错误。

### AU-D8 含控制字符的内容不弹出通知（2026-12-17，Windows）
- 原因：通知内容是 XML，`Esc` 只做了转义。文字、文件名或设备名中含 XML 1.0 不允许的字符（例如 U+0001、孤立代理项、U+FFFF）时，XML 解析失败，通知被静默丢弃。
- 改动（`AppNotificationNotifier`）：新增 `XmlSafe`，转义前去掉这些字符，保留制表、换行、回车和成对的代理项。
- 测试：`AU_D8_notification_text_drops_characters_xml_does_not_allow`，覆盖控制字符、U+FFFE / U+FFFF、孤立代理项、emoji 和中文。
- 验证：Platform.Windows.Tests 全部通过（全量 414/414）。

### AU-L4 打开前需确认的高风险类型列表不全（2026-12-17，Windows）
- 原因：`HighRiskExtensions` 缺少一些打开即安装、应用设置、连接远程主机或执行代码的类型，例如 .theme、.appinstaller、.msix、.msu、.ppkg、.rdp、.searchConnector-ms、.wsb、.xll、.py。打开这些文件时不会先询问。
- 改动（`ShellFileLocator`）：补充 .theme、.themepack、.deskthemepack、.appinstaller、.msix、.msixbundle、.appx、.appxbundle、.msu、.ppkg、.rdp、.searchconnector-ms、.website、.wsb、.xll、.xlam、.ppam、.xla、.py、.pyw、.pyz、.pyc、.pl、.rb、.diagpkg、.cer、.crt。比较不区分大小写。
- 测试：`AU_L4_types_that_install_apply_settings_or_run_code_need_confirmation`。
- 验证：Platform.Windows.Tests 全部通过（全量 414/414），`dotnet build` 0 警告。

### AU-L9 已删除的文字仍残留在数据库文件中（2026-12-17，Windows）
- 原因：SQLite 删除记录时只把页面标为空闲，原文仍留在数据库文件的空闲空间里；WAL 文件中较早的帧也带着原文，直到被覆盖。删除文字记录、清空记录或删除会话后，用十六进制工具仍能读出原文。
- 改动（`SqliteStorage`）：
  - 打开数据库时设置 `PRAGMA secure_delete=ON`，删除的内容用 0 覆盖；
  - 删除文字、删除文件记录、清空记录、删除会话之后执行 `PRAGMA wal_checkpoint(TRUNCATE)`，把 WAL 写回数据库并截断为 0。数据库只有一个连接，检查点不会被读者挡住；检查点失败时不影响删除结果。
- 测试：`AU_L9_deleted_text_does_not_remain_in_the_database_or_wal_file`。写入 3 条带随机标记的文字，确认标记在磁盘上可见；删除 1 条后，数据库文件和 WAL 中都找不到它，其他记录还在；删除会话后全部找不到。
- 验证：Platform.Windows.Tests 36/36，`dotnet build` 0 警告。
- 限制：只对修复后删除的内容生效，以前删除的记录仍可能残留在空闲页中，直到被覆盖。SSD 的物理残留不在处理范围内。Android 系统自带的 SQLite 编译时默认开启 secure_delete，WAL 中的残留没有处理，也没有在真机上验证。

### AU-L15 写入剪贴板时未标记敏感内容（2026-12-17，Android）
- 原因：传来的文字常是密码、验证码。Android 13 起复制后系统会显示剪贴板预览，输入法也会把剪贴板内容作为建议显示；内容没有标记为敏感时，原文会直接显示出来。
- 改动（`AndroidClipboard.writeText`）：在 `ClipDescription.extras` 中设置 `android.content.extra.IS_SENSITIVE = true`（API 33 的 `ClipDescription.EXTRA_IS_SENSITIVE`，更早的系统上部分输入法也识别这个键）。
- 测试：`clipboard_inBackground_writesWithoutReadBack_andMarksSensitive` 检查写入后的 extras。
- 验证：`AndroidAppFixesTest` 23 项（1 项原有跳过）通过。

### AU-D13 后台自动复制被误报为失败（2026-12-17，Android）
- 原因：`AndroidClipboard.writeText` 写入后总是读回比对。Android 10 起后台应用读不到剪贴板，读回得到 null，后台自动复制（13.8）每次都返回 Failed，界面显示“自动复制失败”，实际已经写入。design.md C5.4 已规定后台只写入、不读回，实现没有照做。
- 改动：`AndroidClipboard` 新增可注入的 `isForeground`（默认按 `ProcessLifecycleOwner` 是否处于 STARTED）和 `readBack`。后台时写入后直接返回 Ok，前台照旧读回逐码点比对。
- 测试（`AndroidAppFixesTest` 新增 2 个）：
  - 后台且读回得到 null 时返回 Ok，剪贴板中的内容与原文一致；
  - 前台读回为 null 或不一致时返回 Failed，正常读回时返回 Ok。
  - 去掉后台分支后，第一个测试失败。
- 验证：`AndroidAppFixesTest` 23 项（1 项原有跳过）通过。

### AU-L6 部分设置写入失败时界面与实际状态不一致（2026-12-17，Windows）
- 原因：`SettingsViewModel` 忽略了设置写入的结果。关闭“自动接收”、关闭“自动复制”、修改设备名称、更换接收目录、切换主题时，写入失败后界面照常显示新状态，修改名称还会提示“已保存”。关闭“自动接收”失败时，用户以为已经关掉，实际仍会自动接收文件。
- 改动（`SettingsViewModel`）：
  - 自动接收、自动复制：写入失败时开关恢复为实际保存的状态，并提示“设置保存失败，请重试。”；
  - 设备名称：写入失败时保留输入框内容，只提示保存失败，不提示“已保存”；
  - 接收目录：写入失败时提示，显示的仍是原目录；
  - 主题：写入失败时提示，本次运行仍按所选主题显示。
- 文案：`toast_settings_save_failed` 原来只用于 Android，改为三端共用（`zh-CN.tsv` 平台列改为 both，重新生成资源；iOS 生成文件因此多了一条，没有使用）。
- 测试：App 层没有自动化测试。
- 验证：`dotnet build` 0 警告 0 错误。

### AU-L7 临时目录未检查重解析点（2026-12-17，Windows）
- 原因：没有检查 `.lantransfer-tmp` 是否为重解析点。接收目录对其他本地用户可写时，对方可以把临时目录换成指向别处的目录联接：临时文件会写到接收目录外，清理程序会删除别处的 *.part，提交时还会把别处的文件移进接收目录。
- 改动（`FileSystemReceiveStorage`）：临时目录或临时文件是重解析点时：
  - `OpenAppend`、`OpenRead`、`Commit` 返回失败，任务按写入失败处理；
  - `Delete` 不删除；
  - `ListTemps` 跳过这个目录，也跳过本身是链接的 *.part。
  - 读不到属性时同样按重解析点处理。接收目录本身是联接属于用户自己的选择，不检查。
- 测试：`AU_L7_temp_folder_that_is_a_junction_is_neither_written_listed_nor_cleaned`。用 `mklink /J` 把临时目录换成指向接收目录外的联接（不需要管理员权限），以上 5 个操作都不触及目录外的文件。去掉检查后测试失败。
- 验证：Platform.Windows.Tests 37/37，`dotnet build` 0 警告。
- 限制：检查和打开之间仍有很短的时间窗口；.NET 没有提供“不跟随重解析点打开”的选项，彻底消除需要改用 Win32 句柄校验。

### AU-L13 Keystore 不可用时身份私钥未加密保存（2026-12-17，Android）
- 原因：首次保存身份时 Keystore 不可用，私钥以明文格式写入 `identity.bin`（在应用私有目录中）。之后即使 Keystore 恢复可用，也一直按明文读取，不会再加密。
- 改动（`KeystoreIdentityStore`）：
  - 读到明文格式且 Keystore 可用时，改为加密保存。先确认新数据能解密回原文再替换文件，任何一步失败都保持明文，下次启动再试，不影响本次使用。
  - 密钥来源抽成 `IdentityKeySource` 接口，默认实现仍是 AndroidKeyStore，测试可换成软件密钥。
  - 明文回退本身保留（设计 Q14：身份总能保存，应用照常联网）。
- 测试：`identity_plainFileIsEncryptedOnceTheKeystoreIsAvailable`。Keystore 仍不可用时文件保持明文；可用后读取一次，文件变为加密格式、不再含私钥明文，再次读取得到同一身份。去掉加密步骤后测试失败。
- 验证：`AndroidAppFixesTest` 24 项（1 项原有跳过）通过。

### 用户决定（2026-12-17）
- AU-L5：文件名净化时去掉双向控制字符，同步需求 16.5 和测试向量。iOS 暂停期间，iOS 保存的名称会与另两端不同。
- AU-L8：安装和卸载改用进程检测；程序不再创建 Global\ 标记互斥体。
- AU-L16：入站配对请求的设备 ID 已在信任列表中、但公钥不同时，直接拒绝并显示安全警告。
- AU-L5 与 iOS（第三批决定）：推送前不修改 iOS。iOS 的向量一致性测试会在新增的 2 条文件名向量上失败，`ios.yml` 因此失败，直到 iOS 恢复开发。
- AU-D17：完整修复（改名前先记下最终文件名，重启后按记录认领已改名的文件）。

### AU-L5 文件名中的双向控制字符可伪装扩展名（2026-12-17，Android、Windows）
- 原因：文件名处理保留了改变文字显示方向的控制字符。“invoice\u202Efdp.exe” 在接收确认框、传输记录、通知和文件管理器中都显示成 “invoiceexe.pdf”。Windows 打开文件时已经拦截这种名称（19.12），但显示和保存不受影响。
- 改动：
  - Kotlin、C# `FileNameSanitizer` 的 S2 把 U+061C、U+200E、U+200F、U+202A–U+202E、U+2066–U+2069 替换为 "_"。新增 `isBidiControl` / `IsBidiControl` 和 `displayName` / `DisplayName`。
  - 显示对端提供的原始名称时用 `displayName` 做同样的替换：
    - Android：接收确认框、会话中的文件行、传输记录标题、完成和异常通知、前台服务进度；
    - Windows：接收确认框、会话中的文件行、传输记录标题、完成和异常通知。
  - Windows `ShellFileLocator.IsBidiControl` 改为调用领域层的同一个判断。旧版本收到的文件名中仍可能含有这些字符，打开时照旧拦截。
  - 需求 16.5、设计 C3.1 S2、`protocol/spec/CHANGELOG.md` 已同步。`filename-sanitizer.json` 由向量生成工具重新生成，只新增 2 条向量（伪装扩展名、全部 12 个字符），其他向量文件没有变化。
- 测试：两端各新增 1 个示例测试，覆盖 12 个字符的替换、处理两次结果不变、`displayName` 与保存结果一致，以及相邻码点不受影响（U+200D 等）。向量一致性测试覆盖新增的 2 条。C# 去掉 S2 中的判断后，这两个测试都失败。
- 验证：Kotlin `:core:domain:test` 106/106，`:app:compileDebugKotlin` 通过；C# Domain.Tests 115/115，Platform.Windows.Tests 37/37，App 构建 0 警告。
- 影响：
  - iOS 的文件名处理没有跟进（iOS 暂停）。`ios.yml` 在 `protocol/**` 变更时运行，推送后 iOS 的向量一致性测试会在新增的 2 条向量上失败，需要在推送前决定是否同时修改 iOS 的 S2（只改一个判断条件，本机无法编译，只能靠 CI 验证）。
  - iOS 保存的文件名会与另两端不同，直到 iOS 跟进。

### AU-L8 全局互斥体可被其他用户抢占，影响安装和卸载（2026-12-17，Windows）
- 原因：安装程序用 `AppMutex` 检测 `Global\LanTransfer.SingleInstance`，以发现其他用户会话中正在运行的实例。任何本地用户都能抢先创建这个名字的对象，之后安装和卸载程序会一直提示“程序正在运行”，无法继续。
- 改动（按用户选择：改用进程检测）：
  - `LanTransfer.iss`：`AppMutex` 只保留 `Local\LanTransfer.SingleInstance`。新增 `InitializeSetup` / `InitializeUninstall`，通过 WMI 查找 `Win32_Process` 中 `ExecutablePath` 等于安装路径下 `LanTransfer.exe` 的进程，包括其他用户会话中的。找到时提示退出并重试，取消或静默模式下退出安装或卸载。普通用户无法在 Program Files 下放置程序，按完整路径匹配不会被冒充；WMI 查询失败时不阻止安装，当前会话中的实例仍由 `AppMutex` 和 `CloseApplications` 处理。
  - `SingleInstance`：不再创建 `Global\` 标记互斥体，删除相应的 P/Invoke。
  - design.md C7.4“升级”一条已同步。
- 测试：没有自动化测试。
- 验证：Platform.Windows.Tests 37/37，App 构建 0 警告。本机没有 Inno Setup 编译器，脚本没有编译过，需要在 GitHub 上手动触发 `installer.yml` 确认能编译，并在装有两个用户会话的机器上手动验证检测效果。
- 旧版本：旧版本程序仍会创建 `Global\` 标记，新安装程序不再理会它，不影响升级。

### AU-L10 发布构建所用工具未固定版本（2026-12-17，CI）
- 原因：`installer.yml` 使用运行器镜像自带的 Inno Setup，版本随镜像更新而变化，发布构建不可重现；镜像不再预装时，工作流才会失败。`ios.yml` 用 `brew install xcodegen` 安装最新版。
- 改动（`installer.yml`）：
  - 新增一步，用 Chocolatey 安装固定版本的 Inno Setup 6.7.1（2026-02-17 发布，`--allow-downgrade` 覆盖镜像自带的版本）；
  - 编译前核对 ISCC.exe 的产品版本与固定版本一致，不一致时失败；ISCC 退出码非 0 时失败。
- 未改：`ios.yml` 中的 xcodegen（iOS 暂停）。
- 验证：YAML 语法检查通过。工作流只在 `v*` 标签或手动触发时运行，没有运行过，需要和 AU-M8、AU-L8 一起手动触发一次。

### AU-L12 打开收到的文件时由对端提供的类型决定打开方式（2026-12-17，Android）
- 原因：`AndroidFileLocator.openFile` 把 FILE_OFFER 中对端提供的 MIME 直接放进 ACTION_VIEW。对端可以把任意文件标成另一种类型，例如把 “报告.pdf” 标成安装包或网页，系统就会交给与扩展名不符的应用处理。
- 改动：打开时按本机保存的文件名推断类型（content:// 取提供方的 DISPLAY_NAME，直接路径取文件名），用系统的扩展名表 `MimeTypeMap` 查询；查不到时用 "*/*"，由用户选择应用。对端提供的类型不再参与。
- 测试：`openFile_choosesTheAppByTheSavedExtension_notByThePeerSuppliedType`。对端把 PDF 标成安装包类型，启动的 Intent 类型是 application/pdf；扩展名未知、对端标为 text/html 时，类型是 "*/*"。改回使用对端类型后测试失败。
- 验证：`AndroidAppFixesTest` 25 项（1 项原有跳过）通过。
- Windows 按扩展名交给 Shell 打开，不受影响。

### AU-D2 显示名称的控制字符规则与实现不一致；AU-D3 Pending 阶段的限制未写入协议规范（2026-12-17，文档）
- AU-D2：协议规范第 6 节写 HandshakeIdentity 的 display_name “不含控制字符”，三端实现一直只检查码点数 1–32，与 Discovery_Announcement（需求 23.2、23.3）一致。改规范，实现不动：接收方只检查码点数，控制字符原样保留。用户在设置中输入名称时仍按需求 4.4 拒绝控制字符，所以正常的客户端不会发出含控制字符的名称。
- AU-D3：Pending 阶段的单帧 64 KiB 上限、最多 32 条消息、R 只在等待时接受 PAIR_COMPLETE，原来只写在设计文档和代码中。写入规范第 12 节“待定阶段”。
- `protocol/spec/CHANGELOG.md` 的“1.0 规范澄清”中登记了这两项，线上格式不变。
- 顺带修正：AU-M5 在 Kotlin `Connection` 中新增常量时，把 `PENDING_INBOX_LIMIT` 的注释挤到了 `MAX_QUEUED_BYTES` 上方，已改回。

### AU-L16 入站配对请求未检查与已信任设备的公钥是否一致（2026-12-17，Android、Windows）
- 原因：接收方处理 intent 为 PAIR / QR_PAIR 的入站连接时，不看对方的设备 ID 是否已在信任列表中。冒用某个已配对设备 ID、却持有另一把密钥的主机发起配对，接收方照常显示配对确认框；用户接受后，保存的公钥被替换，之后该设备 ID 的连接都用新公钥认证。
- 改动（按用户选择：直接拒绝；Kotlin、C# `SessionManager.handleInbound`）：设备 ID 已是 Trusted_Device、公钥却不同时，关闭连接，按公钥不一致发出安全警告（与 intent 为 SESSION 时的 KEY_MISMATCH 提示相同），不交给配对服务。要与该设备重新配对，需先在本机解除旧配对。设计 C1.11、Property 41、协议规范第 12 节和 CHANGELOG 已同步。
- 测试：
  - 两端 `SessionManagerTest(s)` 各新增 1 个：配对连接被关闭，提示 KeyMismatch，配对服务收不到连接，保存的公钥不变。两端分别去掉判断后，测试失败。
  - 两端的 Property 41（信任判定表）新增一行的预期：A 不信任 B、B 保存的 A 公钥不同时，B 拒绝配对并提示公钥不一致。改动前这一行要求出现配对界面，C# 全量测试因此超时，测试已按新行为更新。
- 验证：Kotlin `:core:engine:test` 194/194，C# Engine.Tests 197/197，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-D11 SAF 接收目录的可用空间计算错误（2026-12-17，Android）
- 原因：`AndroidReceiveStorage.freeSpace` 对 SAF 目录（DirRef.Tree）总是返回内部存储的可用空间。接收目录在 SD 卡或 U 盘上时，空间检查（14.3）用的是错误的数值：可能放行装不下的文件，也可能拒绝装得下的文件。
- 改动：在 SAF 目录中建一个探测文件，对它的文件描述符做 `Os.fstatvfs`，按所在文件系统计算可用空间，用完即删。提供方给出的不是真实文件（例如云盘提供方返回管道）时，统计信息中的总块数为 0，返回 null，按“无法获知可用空间”处理，不做空间检查，不会误报“空间不足”。
- 测试：`freeBytesOf_treatsAFilesystemWithoutBlocksAsUnknown` 覆盖换算规则。SAF 提供方和 fstatvfs 在 Robolectric 中无法模拟，需要真机验证（SD 卡、U 盘、云盘各一种）。
- 验证：`AndroidAppFixesTest` 26 项（1 项原有跳过）通过。

### 测试修正：Property 47、Property 52 偶发超时与断言失败（2026-12-17，Windows）
- 现象：Windows 全量测试中 `Property47_FaultIsolation` 偶发超时（HANDOFF 中也记录过 seed 9604592），`Property52_ClearAllAbandonsUnfinishedTasks` 偶发断言失败。用同一 seed 重放都能通过，只在机器繁忙时出现。
- 原因（都是测试本身的竞态，产品代码没有问题）：
  - Property 47 注入“断开 A–B”时，只等 B 上“任意任务已有数据”就断开。这个任务可能来自 C，A 的 Offer 此时还没送到 B，B 永远不会有 A 的任务，之后的等待只能超时。两次失败的 seed（2304311、9604629）都是这种注入方式。
  - Property 52 看到任务状态后立即比较 `UnfinishedCount`。引擎发布时先更新任务列表、再更新计数，两者之间有一步的间隔。
- 改动（`TransferPropertyTests`）：Property 47 断开前等 B 收到 A 的两个 Offer；Property 52 等待计数达到预期值，超时时在消息中给出实际值。
- 验证：`TransferPropertyTests` 以 10 倍迭代次数连续运行 30 轮，全部通过（修改前 29 轮内各失败 1 次）。

### 测试修正：分享文件副本测试与应用后台清理相互干扰（2026-12-17，Android）
- 现象：`sharedCopy_keepsNameAndBytes_isAllowedAsSource_andIsDeletedWithItsDirectory` 在整个测试类一起运行时偶发失败（副本刚复制完就不见了），单独运行通过。
- 原因：测试直接在 `filesDir/shared-copies` 中生成副本；应用在测试中启动网络后，会在后台删除没有被待发送列表引用的副本（dd98539 的清理逻辑），两者并发。
- 改动：直接测试 `AndroidSharedFileCopies` 的 5 个测试改用独立的目录（与身份测试的做法相同）。
- 验证：`AndroidAppFixesTest` 连续两次 26 项（1 项原有跳过）通过。

### AU-D12 超过 60 分钟的后台传输失去唤醒锁（2026-12-17，Android）
- 原因：`TransferForegroundService` 获取唤醒锁时带 60 min 超时，到期后系统自动释放。之后只有传输状态变化、服务重新收到启动命令时才会再获取，单个传输超过 1 小时时，灭屏后设备可能挂起，传输变慢或中断。
- 改动：获取唤醒锁后，每 50 min 在主线程续期一次：仍有进行中的传输时再次 `acquire(60 min)`（非引用计数的锁会重新开始计时），否则停止续期。释放锁时取消续期。60 min 超时保留，传输结束后锁最迟 60 min 自动释放。
- 测试：没有自动化测试（前台服务的活跃传输状态在 Robolectric 中难以构造）。需要在真机上验证超过 1 小时的灭屏传输。
- 验证：`:app:compileDebugKotlin` 通过。

### AU-D14 Android 8/9 上“打开所在位置”总是失败（2026-12-17，Android）
- 原因：Android 8/9 的默认接收目录是直接路径（Download/LanTransfer）。“打开所在位置”和“打开接收目录”把目录的 file:// URI 放进 Intent，Android 7 起这会抛出 FileUriExposedException，结果总是“没有可用的文件管理器”。
- 改动（`AndroidFileLocator`）：直接路径的目录在主外部存储之内时，转为外部存储提供方的文档 URI（`content://com.android.externalstorage.documents/document/primary%3A…`，与 Android 10 起默认目录使用的 URI 形式相同）；不在主外部存储中时仍走原来的回退（系统下载应用）。
- 测试：`externalStorageDocumentUri_mapsDirectPathsToTheDocumentsProvider`，覆盖子目录、根目录和外部存储以外的目录。
- 验证：`AndroidAppFixesTest` 27 项（1 项原有跳过）通过。文件管理器能否打开这个 URI 取决于设备，需要在 Android 8/9 真机上验证。

### AU-D6 完整路径超过 260 个字符时无法保存（2026-12-17，Windows）
- 原因：提交时直接调用 Win32 `MoveFileExW`，路径不带 `\\?\` 前缀。完整路径超过 260 个字符时调用失败，任务按写入失败处理；续传后再次失败，长文件名的文件永远收不下来。应用清单虽然声明了 `longPathAware`，但只有系统开启 LongPathsEnabled（默认关闭）后才生效。.NET 自身的文件 API 会自动处理长路径，不受影响。
- 改动（`FileSystemReceiveStorage`）：新增 `ExtendedPath`，把完整路径转为扩展长度形式（本地路径加 `\\?\`，UNC 路径改为 `\\?\UNC\`），`MoveFileExW` 的两个参数都用这个形式。
- 测试：`AU_D6_commit_works_when_the_full_path_exceeds_260_characters`。名称 250 个字符、完整路径超过 260 的文件能提交，重名时能追加序号；另外验证前缀转换的三种情况。去掉前缀后测试失败（测试进程没有 longPathAware 清单，与系统设置无关）。
- 验证：Platform.Windows.Tests 38/38，`dotnet build` 0 警告。

### AU-D9 程序退出后点击通知按钮，按钮动作丢失（2026-12-17，Windows）
- 原因：程序未运行时点击通知（例如“复制”“打开文件”），系统启动新进程，并把通知参数放在启动激活参数中，不触发 `NotificationInvoked`。程序没有读取启动激活参数，只打开了主窗口，按钮的动作丢失。
- 改动：
  - `AppNotificationNotifier`：`Register` 之后按 Windows App SDK 的做法读取 `AppInstance.GetCurrent().GetActivatedEventArgs()`，类型为通知激活时记下其中的操作，由新增的 `TakeLaunchAction` 取出一次。参数解析抽成 `ActionOf`，启动激活和运行中激活共用。
  - `App.StartupCoreAsync`：引擎启动完成后取出这次操作，按运行中点击通知的同一流程处理（“复制”需要引擎中的原文，所以放在引擎启动之后）。
- 测试：`AU_D9_notification_arguments_parse_to_the_same_action_for_launch_and_running_activation` 覆盖参数解析。启动激活本身只能手动验证：退出程序后点击文字通知的“复制”和文件通知的“打开文件”。
- 验证：Platform.Windows.Tests 39/39，App 构建 0 警告。

### AU-D15 通知缺少按钮，跳转位置和正文不正确（2026-12-17，Android；Windows 同类问题一并修复）
- 原因：
  - Android 文件完成通知没有“打开文件”“打开所在位置”按钮（21.7）；
  - 两端的异常通知（读取失败、校验失败、写入失败、已中断）点开后进入传输记录页，需求 21.10 要求打开与对方的会话；
  - 两端异常通知的正文显示引擎的内部代码，例如 “CHECKSUM_FAILED”“INTERRUPTED:PEER_UNRESPONSIVE”。Windows 的这两点不在原审计条目中，修复时发现，一并处理。
- 改动：
  - 通知端口 `problem` / `Problem` 增加对端设备 ID 参数（Kotlin、C# 引擎与测试替身同步修改）。
  - Android `AndroidNotifier`：
    - 文件完成通知加“打开文件”“打开所在位置”两个按钮。Intent 只带任务 ID 和文件序号，由 `MainViewModel.openNotifiedFile` 从本机记录中取出文件再打开；记录已删除时转到传输记录页。文件引用不放进 Intent：MainActivity 是导出的，其他应用也能发来这个动作，带引用就可能借本应用的权限打开任意文件。
    - 异常通知改为打开与对方的会话，正文用 `problemStatusText` 转为中文说明，未知代码显示为“已中断”。
  - Windows `AppNotificationNotifier`：异常通知的启动参数改为 `action=open_peer`，正文通过 App 层传入的 `UiTextMapper.NotificationStatus` 转为中文说明（平台层不能引用 App 层的文案）。Windows 的文件完成通知原本就有两个按钮。
- 测试：`problemNotification_showsTextForEveryStatusTheEngineCanReport`：三种失败状态和全部中断原因都有中文说明，不含代码字符。以后新增中断原因而没有加说明时，这个测试会失败。通知按钮和点击跳转需要在真机和 Windows 上手动验证。
- 验证：Kotlin `:core:engine:test` 194/194，`AndroidAppFixesTest` 28 项（1 项原有跳过）；C# 解决方案构建 0 警告，Engine.Tests 197/197，Platform.Windows.Tests 39/39。

### AU-D22 传输中的记录可被删除（2026-12-17，Android 部分）
- 原因：Android 传输记录页对所有文件记录都显示删除按钮。所属任务正在传输时删除，会取消整个任务，违反需求 20.9（等待接收方响应、传输中、正在续传时不显示删除）。Windows 早已按 20.9 处理。
- 改动（`MainViewModel`、`HistoryScreen`）：文件记录新增 `canDelete`，由 `canDeleteFileRecord` 按任务的实时状态计算；不能删除时不显示删除按钮，`requestDeleteHistoryItem` 也直接返回。传输记录在任务状态变化时重新加载，任务离开这三种状态后按钮在 1 s 内出现。
- 测试：`fileRecord_cannotBeDeletedWhileItsTaskIsWaitingRunningOrResuming` 覆盖全部任务状态。
- 验证：`AndroidAppFixesTest` 29 项（1 项原有跳过）通过。
- iOS 部分未改（iOS 暂停）。

### AU-L18 离开二维码界面后配对令牌仍然有效（2026-12-17，Android、Windows）
- 原因：二维码配对不需要显示方确认（8.4）。用户离开二维码界面后令牌仍然有效，最长 5 min；这期间拿到二维码内容（例如拍下的照片）的人仍能直接完成配对。
- 改动：
  - Kotlin、C# `PairingTokenRegistry` 新增 `revoke` / `Revoke`：当前令牌立即作废，之后的校验一律失败；已校验通过、正在进行的扫码配对不受影响。
  - Kotlin `PairingService.qrScreen`、C# `QrScreenAsync`：收集或枚举结束（离开二维码界面）时作废令牌。再次进入时生成新令牌。
- 测试：两端 `PairingServiceTest(s)` 各新增 1 个：离开二维码界面后，用原二维码配对得到 TOKEN_INVALID，没有写入信任；再次进入后二维码变化，新二维码可以配对。两端分别去掉作废调用后测试失败。
- 验证：Kotlin `PairingServiceTest` 17/17，`:core:domain:test` 通过；C# `PairingServiceTests` 17/17，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-L20 续传时文件大小可被改大且不重新检查空间；AU-L21 写入失败后对端可直接让任务恢复写入（2026-12-17，Android、Windows）
- AU-L20 原因：续传计划中的 RESTART 可以改变文件大小（17.5），最大到 1 TiB。接收方接受 Offer 时检查过空间（14.3），续传时不再检查，对方可以借此写满接收方的存储。按 17.4、17.5，续传不需要用户再次确认，所以只补空间检查。
- AU-L21 原因：为了处理“本机等待超时之后计划才到达”，接收方在任务已中断、Session 仍在时也接受 RESUME_PLAN。写入失败（17.6）后 Session 仍在，对方不经 RESUME_REQUEST / RESUME_STATE 直接发计划，就能让任务恢复写入，再次失败，如此循环。
- 改动（Kotlin、C# `FileTransferEngine.onResumePlan`）：
  - AU-L21：记下本机发出 RESUME_STATE 的 Session（`resumeStateSentOn` / `ResumeStateSentOn`），只接受在这个 Session 上、对这次 RESUME_STATE 的计划，收到后清空。迟到的计划仍可接受，因为本机确实发出过 RESUME_STATE。
  - AU-L20：接受计划前计算还要写入的字节数（CONTINUE 为剩余部分，RESTART 为新的大小；RESTART 会删除的原临时文件长度计入可用空间），超过接收目录的可用空间时，按写入失败中断，说明为“存储空间不足”。对方随即收到 FILE_RESULT(WRITE_FAILED) 并停止发送，释放空间后可以再次“继续”。无法获知可用空间时不检查，与 14.3 的预检相同。
- 测试：两端 `FileTransferEngineTest(s)` 各新增 1 个：RESTART 改为 1 TiB、可用空间 1 MiB 时，任务以写入失败中断，对方收到 FILE_RESULT(WRITE_FAILED)；之后 Session 仍在，直接发来的计划被忽略；重新请求续传后空间足够的计划照常续传。两端分别去掉两处检查后，测试都失败。
- 验证：Kotlin `:core:engine:test` 195/195，C# Engine.Tests 198/198，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### 测试修正：Property 16（线路机密性）取到二维码后立即离开二维码界面（2026-12-17，Android、Windows）
- AU-L18 之后，离开二维码界面会作废令牌。两端的 Property 16 在扫码分支中取到第一张二维码就停止收集，令牌随即作废，配对得到 TOKEN_INVALID。改为配对期间保持二维码界面打开（与用户的实际操作一致），配对完成后再离开。

### AU-L14 入站来源接口检查在部分情况下退化（2026-12-17，Android；Windows 同样的代码一并修复）
- 原因：入站连接按“接收接口的子网包含来源”检查（2.9）。监听套接字绑定通配地址，连接的本地地址不属于任何局域网接口时（例如经 VPN 的虚拟接口进来），检查退回“任一接口的子网包含来源即可”，来源地址恰好与局域网同段的 VPN 连接会被接受。审计条目只列了 Android 和 iOS，Windows 的 `LocalNetworkGuard` 是同样的代码，一并修改。
- 改动（Kotlin、C# `LocalNetworkGuard.acceptInbound`）：本地地址已知、却不属于任何局域网接口时直接拒绝；只有拿不到本地地址（0.0.0.0）时才退回按来源判断。Android 已接受连接的 `localAddress` 是具体的接收地址，Windows 监听绑定 IPv4 通配地址，两者都能拿到。
- 测试：两端新增 `LocalNetworkGuardTest(s)`：从局域网接口进来时接受并记下接口；从 10.8.0.2 进来、来源为 192.168.1.50 时拒绝；本地地址为 0.0.0.0 时按来源判断。C# 去掉检查后测试失败。
- 验证：Kotlin `:core:engine:test` 197/197，C# Engine.Tests 200/200，`dotnet build` 0 警告。
- 限制：接口列表刚变化、监测还没更新时，新接口上的入站连接会被拒绝，直到下一次接口轮询。
- iOS 未改（iOS 暂停）。

### AU-D16 停止网络后仍可能注册新的 Session（2026-12-17，Android、Windows）
- 原因：`SessionManager.shutdown` 只关闭监听和已建立的连接。正在握手的连接（还没有成为 Connection）不在关闭范围内，会在停止之后完成握手并注册新的 Session；停止之后发起的连接也照常建立。Android 进入后台停止网络（21.4）、Windows 退出时，因此可能留下一个不受管理的 Session。
- 改动（Kotlin、C# `SessionManager`）：
  - 新增“网络已停止”标志：`shutdown` 在锁内置位，`startListening` 清除。
  - 正在握手的套接字登记在 `handshaking` 中，`shutdown` 时一并关闭，握手立即失败，不必等 10 s 到期。
  - 停止之后：不再开始新的握手（入站直接关闭，出站返回 Unreachable）；`newConnection` 不再接收新连接；三处注册（接受 SESSION、出站收到 ACCEPTED、配对 promote）在锁内检查标志，已停止时关闭连接、不注册。
- 测试：两端 `SessionManagerTest(s)` 各新增 1 个：3 条正在握手的入站连接在停止时立即被关闭，名额归还；停止之后连接失败，没有 Session；重新监听后照常建立。两端去掉关闭握手套接字的步骤后，测试失败。
- 验证：Kotlin `:core:engine:test` 198/198，C# Engine.Tests 201/201，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停）。

### AU-L17 发现公告的地址优先于已验证的地址（2026-12-17，Android、Windows）
- 原因：按设备 ID 连接可信设备时，只用发现公告中的地址，没有公告时才用最近一次成功连接的地址。公告未经认证，地址错误或被伪造（例如另一台主机以该设备 ID 发公告）时连接失败，也不回退到已知可用的地址。
- 改动（Kotlin、C# `SessionManager.openDevice`）：可信设备（intent 为 SESSION）先用最近一次成功连接的地址，再用公告地址（两者相同时只试一次）。除最后一个地址外，每个地址最多用剩余预算的一半；只有连接层失败（不可达、拒绝、超时、不是本协议、不在本地网络）且尚未认证对方时才换下一个地址。公钥不一致等认证结果直接返回，照常提示安全警告。配对（intent 为 PAIR）照旧用公告地址。
- 测试：
  - 两端 `SessionManagerTest(s)` 各新增 1 个：公告地址无人应答、最近地址正确时连接成功；最近地址失效、公告地址正确时回退成功。C# 去掉回退后测试失败。
  - 两端“发起方在 msg2 之后删除信任”的 R2 测试：openDevice 现在先读一次信任以取最近地址，测试改为在第 2 次读取（decide 中）时删除。
- 验证：Kotlin `:core:engine:test` 199/199，C# Engine.Tests 202/202，`dotnet build` 0 警告。
- 影响：设备换了 IP、最近地址失效时，第一次连接要先等最近地址失败（最多约 5 s）再回退；连接成功后最近地址随之更新。
- iOS 未改（iOS 暂停）。

### AU-L19 重复的传输 ID 会覆盖已有记录（2026-12-17，Android、Windows）
- 原因：接收 FILE_OFFER 时只和内存中的任务比对 transfer_id。已结束的任务按 T6 会移出内存，对方重用旧任务的 transfer_id 时，新任务写库会覆盖旧记录，包括已接收文件的名称、路径和状态。
- 改动（Kotlin、C# `FileTransferEngine.onOffer`）：内存中没有时再查 TaskStore，数据库中已有这个 transfer_id 时忽略这个 Offer，与内存中的重复 Offer 处理相同。正常的发送方每次随机生成 128 位的 transfer_id，不会重用。
- 测试：两端 `FileTransferRecoveryTest(s)` 各新增 1 个：settledKept = 1 时最早的任务移出内存，用它的 transfer_id 发来新的 Offer，接收方没有新任务，数据库中的记录不变。C# 去掉检查后测试失败。
- 验证：Kotlin `:core:engine:test` 200/200，C# Engine.Tests 203/203，`dotnet build` 0 警告。
- iOS 未改（iOS 暂停；iOS 连进行中的任务都不查重，问题更严重）。

### AU-D17 提交与写库之间进程被结束，会重复接收文件（2026-12-17，Android、Windows）
- 原因：接收的文件校验通过后先改名为最终文件名，再把“已完成”写进数据库。两步之间进程被结束（Android 上被系统结束最常见）时，数据库里的文件仍未完成，临时文件已经不在。续传时接收方报告 NONE，发送方从头重传，文件另存为 “name (1)”。
- 改动（按用户选择：完整修复）：
  - 存储端口（Kotlin、C#）新增 `commitAs`：按给定的名称不覆盖地改名，名称已被占用时返回新增的 `CommitResult.NameTaken`；新增 `findCommitted`：在接收目录中按名称找已提交的文件及其长度。原来的 `commit` 保留。
  - 平台实现：Windows（MoveFileExW 不覆盖）；Android 直接路径（Files.move 不覆盖）、MediaStore（改 DISPLAY_NAME 并清除 IS_PENDING，以 MediaProvider 实际给出的名称为准）、SAF（renameDocument）。三种 Android 方式都先检查名称是否已被占用。
  - 引擎（Kotlin、C# 写盘协程）：校验通过后先选定最终名称，经 actor 写进任务记录（文件的 finalName）并立即保存，再调用 `commitAs`；名称被占用时换下一个序号，最多 256 次。任务已不在或文件已结束时不再提交。
  - 续传（接收方准备 RESUME_STATE 时）：文件未完成、记录中有最终名称、接收目录里有这个名称且长度与文件大小相同的已提交文件，且临时文件已不在（MediaStore 的临时文件就是最终文件，引用相同也算）时，直接记为已完成，向对方报告 COMPLETED，对方跳过这个文件。
  - 归约器（Kotlin、C#）：续传计划为 RESTART 时清除记录的最终名称。
- 测试：
  - 两端 `FileTransferRecoveryTest(s)` 各新增 1 个：改名成功后抛出异常（数据库状态与改名之后进程被结束时相同），确认改名前任务记录中已有最终名称；续传后任务完成，接收目录中只有原名文件，没有 “report (1).pdf”。两端分别去掉找回步骤后，测试失败（出现 “report (1).pdf”）。
  - 平台层：Windows `AU_D17_commit_as_uses_the_exact_name_never_overwrites_and_find_committed_locates_it`、Android `commitAs_usesTheExactName_neverOverwrites_andFindCommittedLocatesIt`（直接路径）：已有同名文件时返回 NameTaken 且不覆盖，按名称改名后能找到并得到正确长度。
- 验证：Kotlin engine 201、domain 106、`AndroidAppFixesTest` 30 项（1 项原有跳过）；C# 解决方案构建 0 警告，Engine.Tests 204/204，Platform.Windows.Tests 40/40，Domain.Tests 115/115。
- 未验证：MediaStore 和 SAF 分支在 Robolectric 中无法模拟，需要在真机上验证（尤其是 MediaProvider / SAF 提供方遇到重名时是否自行改名）。
- 代价：每个文件提交前多一次任务记录写库。
- iOS 未改（iOS 暂停）。

### 全量验证（2026-12-17，全部非 iOS 项修复之后）
- Windows：`dotnet build LanTransfer.sln` 0 错误 0 警告；`dotnet test --solution LanTransfer.sln` 428/428 通过（Protocol、Domain、Engine、Platform.Windows）。第一次全量运行时 `ReceiverNoResponse_StillWaitingAt59999ms_BothNoResponseAt60000ms` 失败 1 次（耗时 22 s），单独连跑 3 次、再跑全量均通过。这个用例只走“对方无响应”超时，不经过本轮改动的提交与续传路径，与以前记录的高负载偶发超时相同。
- Android：`:core:protocol:test` 64、`:core:domain:test` 106、`:core:engine:test` 201、`:app:testDebugUnitTest` 34（1 项原有跳过）全部通过；`:app:assembleDebug` 成功；`:app:lintDebug` 无错误。
- lint 警告：UseKtx 从基线 29 条变为 34 条，ObsoleteSdkInt、AppBundleLocaleChanges 各 1 条不变。新增的 5 条都是 `AndroidFiles.kt` 中新增的 `Uri.parse` 调用（AU-D11、AU-D17），与该文件原有的 21 处写法一致，未改。
- iOS 未构建（iOS 暂停）。已知 iOS 向量一致性测试会在 AU-L5 新增的 2 条文件名向量上失败。
- 需要真机或手动验证：Inno 安装脚本与 installer 工作流（AU-M8、L8、L10，本机无 ISCC）；MediaStore 与 SAF 分支（AU-M7、D11、D17）；唤醒锁续期（AU-D12）；SAF 目录打开（AU-D14）；通知按钮（AU-D15）；通知冷启动激活（AU-D9）；Windows 对话框与设置保存失败提示（AU-L6、D7）。

### 测试修正：Windows 传输测试的等待上限从 20 s 调到 60 s（2026-12-17，Windows 测试）
- 原因：`TransferTestKit.AwaitAsync`（`AwaitStateAsync` 等都经过它）按真实时间最多等 20 s。CI 的 4 核虚拟机上全量测试并行运行时，`MoreThan1000Files_Refused_Exactly1000Accepted`（1000 个文件）和 `ReceiverNoResponse_StillWaitingAt59999ms_BothNoResponseAt60000ms` 偶发在 20 s 时超时；单独运行各约 3 s。2942473 的 windows CI 第一次失败，重跑后通过。
- 改动：默认上限改为 60 s。上限只决定失败时多久报错，不影响测试判断。`Kit.Within`、`Kit.WaitUntilAsync` 的 10 s 上限未改。
- 验证：`dotnet build -c Release` 0 警告；限制 4 核运行 `dotnet test --solution LanTransfer.sln -c Release` 5 轮，均为 428/428。改动之前同样条件下 5 轮中有 1 轮超时。

### 修正：installer 工作流的 Inno Setup 版本核对（2026-12-17，AU-L10 后续）
- 原因：在 9b5628d 上手动运行 installer 工作流，“安装固定版本的 Inno Setup”成功，但“编译 Inno Setup 安装程序”失败：`ISCC.exe` 的文件版本信息（ProductVersion）是 0.0.0.0，与 6.7.1 比对不上。
- 改动（`.github/workflows/installer.yml`）：改为读取 Inno Setup 安装时写入的卸载信息（注册表 `Uninstall\Inno Setup 6*_is1` 的 `DisplayVersion`），并用同一条记录的 `InstallLocation` 定位 ISCC.exe，核对的版本就是实际运行的编译器。找不到 6.7.1 时列出找到的版本和 `choco list` 结果后失败。
- 验证：YAML 能解析；把这一步的脚本取出，换成临时注册表键模拟三种情况：有 6.7.1 的记录时定位到 ISCC.exe；只有 6.4.0 时报错并列出 6.4.0；没有记录时报错；不存在的注册表根路径被跳过。临时注册表键已删除。
- CI 验证：92aa7cf 上手动运行 installer 工作流（run 50096558613）全部步骤通过，版本核对与 `LanTransfer.iss` 编译成功，生成安装包 `LanTransfer-Setup-win-x64`。AU-M8、L8、L10 的安装脚本至此编译通过；安装、卸载与运行中检测的实际行为仍需在 Windows 电脑上手动验证。

### RV-M1 构造的超长文件名仍可让文件引擎长时间卡住（2026-12-18，Windows；Kotlin 同样代码一并修）
- 原因：AU-M3 只在 L 循环开始前成批截短一次。L1 把截短后的名称整个去掉时，L2 换成“回退名 + ext₀”，ext₀ 是未经截短的原扩展名，名称又变得很长，之后每轮只删 1 个码点。Windows 规则才有 L1，Android 规则不受影响。
- 改动（Kotlin、C# `FileNameSanitizer`）：成批截短从循环之前移到每轮开始时。名称不超过 510 个码点时直接返回，正常名称的处理不变。
- 测试：两端 `FileNamesTest(s)` 各新增 1 个：20 万个字符的构造名称 2 s 内处理完，结果与逐个删除码点的原算法相同；另对 30 种空格数和长度的组合逐个比对两种规则下的结果。C# 修复前该测试耗时 24.7 s 并失败。
- 顺带修正：两端 Property 18 的“已满足输出约束”判断没有跟进 AU-L5（未排除双向控制字符），这次随机种子 -8898678157798919040 生成了含 U+202A 的名称，测试误判失败。判断已补上，设计文档 Property 17 的约束同步加上双向控制字符。
- 验证：C# Domain.Tests 116/116、Protocol.Tests 69/69；Kotlin `:core:domain:test` 107/107（含上述种子）；`:tools:vector-gen:run` 重新生成后测试向量没有变化。

### RV-M2 文件邀请的数量上限可绕过（2026-12-18，Android、Windows）
- 原因：AU-M4 只限制同一对端同时处于等待确认、传输中、续传中的接收任务数。对方发完 Offer 立即取消或断开，名额马上释放，每个 Offer 仍会建任务、写库；开启自动接收时，接受后断开，任务停在“已中断”，不计入上限，内存中的任务数无上限。
- 改动（按用户决定，Kotlin、C# `FileTransferEngine.onOffer`）：
  - 上限改为统计未结束的接收任务（等待确认、传输中、已中断、续传中），仍为每个对端 16 个。常量改名为 `MAX_UNFINISHED_RECEIVES_PER_PEER` / `MaxUnfinishedReceivesPerPeer`。
  - 新增频率限制：每个对端每 60 s 最多新建 30 个接收任务（按单调时钟的滑动窗口计数，只计实际建立的任务，包括记录的预检拒绝任务）。超出时回复 REJECT，不建任务、不写库。删除会话时清除该对端的计数。
- 测试：两端 `FileTransferEngineTest(s)` 各新增 2 个：
  - 1 个已中断任务加 15 个等待确认的任务之后，第 17 个 Offer 被拒绝，接收方没有任务、也没有存储记录；
  - 连续 30 次“发 Offer 后立即取消”之后，第 31 个被拒绝；60 s 之后又可以接收。
  - 两端分别去掉“计入已中断”和“频率限制”后，对应的测试失败。
- 验证：C# Engine.Tests 206/206，`dotnet build` 0 警告；Kotlin `:core:engine:test` 203/203。
- 影响：同一对端有 16 个未结束的接收任务（含已中断）时，新的文件邀请被直接拒绝，发送方显示“对方已拒绝”，接收方没有提示；需要在接收方继续或取消已中断的任务。
- 余留：频率限制只是放慢记录增长（每个对端每分钟最多 30 个任务，每个任务最多 1000 个文件行），记录没有自动清理。已配对的对端长期持续发送时，数据库仍会增长。

### RV-M3 启动恢复时仍一次读入全部文字正文（2026-12-18，Android、Windows）
- 原因：AU-M6 只限制了解码后在内存中保留的会话条目，启动恢复仍调用 `history.list()`，一次读入最新 1 万条记录的全部正文。已配对的对端连发几百条 1 MiB 的文字后，每次启动都要分配几百 MiB；Android 上读库失败或内存溢出，会话恢复失败，“发送中”也不会改为“发送失败”。
- 改动：
  - 存储端口（Kotlin `HistoryStore`、C# `IHistoryStore`）新增 `listTextHeaders`：最新的 1 万条文字记录的摘要（seq、对端、方向、状态、正文字节数），不读正文；新增 `loadTexts`：按 seq 读取文字记录。Room（新增 2 个 DAO 查询，库结构不变）、SQLite 和两端的内存测试存储都已实现；按 seq 读取时每条语句最多 500 个参数。
  - 启动恢复（Kotlin、C# `TextService.restore`）：先读摘要；发出且未送达（发送中、发送失败）的记录读出正文交给归约器，重试要用；已送达的随即会被移出内存（S6），不再读正文。每个对端从最新往前分批读正文（每批最多 200 条、2 MiB，单条超过时也读这 1 条），保留规则与原来相同，取满 500 条或 4 Mi 个码元后停止。
  - 顺带变化：以前恢复只看文字与文件合并后最新的 1 万条，现在看最新的 1 万条文字，文件记录多时能恢复更多会话。
- 测试：
  - 两端 `TextServiceTest(s)` 各新增 1 个：同一对端 40 条 512 KiB 的文字（共 20 MiB），恢复后只保留最新的 8 条，读取的正文不超过 8 MiB。两端换回原来的恢复代码后测试失败（C# 读取了 20 971 520 字节）。
  - 存储层：Windows `RV_M3_text_headers_carry_byte_lengths_and_load_texts_reads_bodies_by_seq`、Android `roomHistoryStore_textHeadersCarryByteLengths_andLoadTextsReadsBodiesBySeq`：摘要按时间升序、字节数正确、limit 取最新的若干条；600 多个 seq 分批读取，不存在的跳过。
- 验证：C# 解决方案构建 0 警告，Engine.Tests 207/207，Platform.Windows.Tests 41/41；Kotlin `:core:engine:test` 204/204，`:app:testDebugUnitTest` 35 项（1 项原有跳过）。
- 余留：传输记录页同样一次读入全部正文，另记为 RV-M4。

### RV-M4 传输记录页仍一次读入全部文字正文（2026-12-18，Android、Windows；修复 RV-M3 时发现，用户决定一起修）
- 原因：传输记录页调用 `history.list()`，读入最新 1 万条记录的全部正文并逐条解码，Android 另为搜索保存一份小写副本。与 RV-M3 相同，已配对的对端连发大量 1 MiB 文字后，打开这个页面会内存溢出，Android 上可能崩溃。
- 改动：
  - 存储端口 `list` 新增参数 `textPrefixBytes`（默认不截断，其他调用方行为不变）：文字正文最多返回这么多字节，更长时只返回前缀，并在新增的 `HistoryRecord.Text.truncatedFrom` 给出完整字节数。Room（新增 1 个 DAO 查询，`substr` 按字节截取 BLOB）、SQLite（原 UNION 查询改为 `substr` 并另取 `length`）和两端的内存测试存储都已实现。
  - 领域层（Kotlin、C# `TextRules`）新增 `utf8CompletePrefix`：前缀截断在多字节字符中间时，去掉末尾不完整的字符再解码。
  - 传输记录页（Android `MainViewModel`、Windows `HistoryViewModel`）每条文字只读前 1024 个字节，标题（前 100 个码点）不变。
    - 复制：正文被截断时先按 seq 读出完整原文再复制（13.1）。读取失败时显示复制失败，并标记存储异常。
    - 搜索：前缀里没有搜索词的长文字，再分批读完整正文查找（每批最多 200 条、2 MiB，逐条查完即丢弃），搜索结果与原来相同。有新的搜索时提前结束。
- 测试：
  - 领域层：两端各新增 1 个：一段含 1 至 4 字节字符的文字，逐个字节长度截取后，去掉不完整字符的前缀都能严格解码，且只去掉不超过 3 个字节。
  - 存储层：Windows `RV_M4_history_list_with_a_text_prefix_returns_only_the_prefix_and_the_full_length`、Android `roomHistoryStore_listWithTextPrefix_returnsOnlyThePrefixAndTheFullLength`：约 300 KB 的正文只返回前 1024 个字节并给出完整长度，短正文不截断，默认仍返回完整正文。
  - 两端分别把查询改回读取完整正文、把截取规则改错后，对应测试失败。
- 验证：C# 解决方案构建 0 警告，Domain.Tests 117、Engine.Tests 207、Platform.Windows.Tests 42 全部通过；Kotlin `:core:domain:test` 108、`:core:engine:test` 204、`:app:testDebugUnitTest` 36 项（1 项原有跳过）全部通过，`assembleDebug` 成功，lint 与 2942473 相同。
- 未自动测试：两端记录页的“复制完整原文”和“搜索长文字的完整正文”在 ViewModel 中，没有界面层测试，需要手动确认：发一段超过 1 KB 的文字，在记录页复制和搜索它后半部分的内容。

### RV-L1 对端可在续传时让接收方删除已收到的文件（2026-12-18，Android；Windows 同样代码一并修）
- 原因：归约器处理 RESUME_PLAN 时，不论文件是否已结束，只要计划是 RESTART 就产生“删除临时文件”。已完成文件的记录仍保留临时引用，在 MediaStore（以及 renameDocument 返回原 URI 的 SAF）上它就是最终文件。恶意发送方在续传时对已完成的文件发 RESTART，接收方就会删除已收到的文件，记录仍显示“已完成”。改动前已有。
- 改动（Kotlin、C# `TransferReducer.onResumePlanned`）：已结束的文件收到 RESTART 时既不重传也不删除，保持原样。正常的发送方对接收方已完成的文件只发 SKIP，行为不变。
- 测试：两端 `TransitionTable(Test|Tests)` 各新增 1 个：两个文件的任务，第 1 个已提交后中断；续传计划对它给出 RESTART，文件记录不变，没有删除临时文件的效果。两端换回原来的归约器后测试失败。
- 验证：C# Domain.Tests 118/118、Engine.Tests 207/207，`dotnet build` 0 警告；Kotlin `:core:domain:test` 109/109。

### RV-L2 打开前需确认的高风险类型仍不全（2026-12-18，Windows）
- 原因：AU-L4 补充的列表仍缺少双击即挂载的磁盘镜像（.iso、.img、.vhd、.vhdx，镜像中的文件历史上不带 MOTW）、导入证书的类型（.der、.p7b、.pfx、.p12、.sst）以及加载代码或安装组件的类型（.jnlp、Access 数据库与宏、.psc1、.appcontent-ms、.xbap、.vsto、.vsix 等）。已配对的对端发来这些文件，用户点“打开文件”时不先确认。
- 改动（`ShellFileLocator.HighRiskExtensions`）：参照 Outlook 一级阻止附件列表补齐。该列表中只会用编辑器或浏览器打开的类型（.tmp、.pst、.cab、.asp、.aspx）不列入，避免对普通文件也弹确认。
- 测试：`PlatformWindowsTests.RV_L2_disk_images_certificates_and_code_loading_types_need_confirmation`：34 种类型都需要确认，扩展名不区分大小写，.pdf、.txt 不需要。修复前测试失败。
- 验证：`dotnet build` 0 警告，Platform.Windows.Tests 43/43。
- 以后维护：新增类型时按 Outlook 一级阻止附件列表核对。

### RV-L3 复制分享文件时打开与读取信息没有超时（2026-12-18，Android）
- 原因：AU-L11 的看门狗只在读取阶段生效。打开分享的文件（`openInputStream`）和读取它的名称、大小（`describe` 中的 getType、query）都直接调用分享方的内容提供方，没有时限；分享方每隔不到 30 s 给 1 个字节时，看门狗也不会触发。这批文件一直不出现在待发送列表，线程被占住，副本目录的登记也不撤销。
- 改动：
  - 新增 `providerCall`：在独立的守护线程中调用分享方的提供方，限时等待结果，超时返回 null。超时后提供方才返回的输入流随即关闭，不泄漏。
  - `AndroidSharedFileCopies.copy`：打开限时 30 s；整次复制另设总时限，为 60 s 加上按每秒 256 KiB 计算的时间（512 MiB 约 35 分钟），到期后与“没有进度”一样关闭输入流、放弃复制、删除已写入的部分。
  - `LanTransferApp.addPendingSources`：读取名称和大小限时 30 s。
  - 放弃之后照旧改为直接引用原 URI，计入“临时授权”提示。
- 测试（`AndroidAppFixesTest` 新增 3 个）：
  - 提供方 3 s 后才返回输入流：复制在 2 s 内放弃，之后返回的流被关闭；
  - 提供方每 50 ms 给 1 个字节、共 80 个字节：总时限 1 s 时复制在 3.5 s 内放弃，没有读完；
  - `providerCall` 返回结果、异常和超时时返回 null，以及总时限的计算。
  - 分别去掉打开时限和总时限后，对应测试失败。
- 验证：Kotlin `:app:testDebugUnitTest` 39 项（1 项原有跳过）全部通过。
- 余留：阻塞在分享方提供方中的线程无法中断，放弃后它会一直留到提供方返回；每次放弃最多留下 1 个这样的守护线程。

### RV-D1 Android 10+ 默认目录下找回已提交文件可能失效（2026-12-18，Android；引擎改动两端一致）
- 原因：AU-D17 的找回逻辑按记录的最终名称查文件，再要求查到的引用与临时引用字面相同（或临时文件已不在）。MediaStore 的临时文件就是最终文件，有两种情况会失效：
  - insert 返回的 URI 可能是 external_primary 卷，按名称查到的 URI 用 external 卷拼出，字面不同，而临时引用仍可读，于是不认领；
  - 应用看不到其他来源的同名文件时，MediaProvider 会自行改名为 “x (1)”，按计划的名称查不到。
  两种情况下续传都会当作部分接收重来，重复文件问题在默认配置下仍在。测试替身没有模拟“临时文件就是最终文件”，测试发现不了。
- 改动：
  - 存储端口新增 `committedTemp`（Kotlin 为接口默认方法、C# 为默认接口实现，均返回 null）：临时文件本身已提交为最终文件时，返回实际名称与长度。
  - Android `AndroidReceiveStorage.committedTemp`：临时引用是下载集合中的项（按 authority、downloads 段与 id 识别，不比较 URI 写法）且已不是待定项时，返回实际的 DISPLAY_NAME 与大小。其他目录返回 null。
  - 引擎（Kotlin、C# `claimCommitted`）：先按临时引用调用 `committedTemp`，长度与文件大小相同即认领，名称以实际的为准；否则照原来按记录的最终名称查找。（修 RV-D2 时去掉了“记录中须有最终名称”这个前提：临时文件已不是待定项本身就说明提交过。）
  - 两端内存测试存储新增“临时文件就是最终文件”模式（提交后临时引用仍可读、返回的引用写法不同、可模拟自行改名）。
- 测试：两端 `FileTransferRecoveryTest(s)` 各新增 2 个（MediaProvider 改名与不改名）：改名之后进程被结束，续传后任务完成，只有 1 个文件，记录的是实际名称，引用就是临时引用。两端去掉按临时引用认领后，4 个测试都失败。
- 验证：C# 解决方案构建 0 警告，Engine.Tests 209/209；Kotlin `:core:engine:test` 206/206，`:app:compileDebugKotlin` 通过。
- 未验证：`AndroidReceiveStorage.committedTemp` 的 MediaStore 查询在 Robolectric 中无法模拟，需要在 Android 10 以上的真机上确认：接收大文件，在改名之后、完成之前结束进程，续传后不出现 “name (1)”。

### RV-D2 提交失败后续传可能认领无关的同名文件（2026-12-18，Android、Windows）
- 原因：提交失败（文件被占用、拒绝访问等）后，任务以“写入失败”中断，可以续传，但记录中仍留着计划的最终名称。之后另一个任务以同名、同大小保存了别的文件，旧的临时文件又被 24 h 清理删除时，续传按名称和长度认领了这个无关的文件，记为已完成。2942473 引入。
- 改动（Kotlin、C# `TransferReducer`）：提交失败时清除文件记录中的最终名称，续传不再按它认领，照常重新接收。
- 测试：两端 `FileTransferRecoveryTest(s)` 各新增 1 个：第一次提交失败；接收目录中放入同名、同大小、内容不同的文件，并删除临时文件；续传后原文件不变，收到的内容另存为 “report (1).pdf”，记录的名称也是它。两端改回保留最终名称后测试失败。
- 验证：C# Domain.Tests 118/118、Engine.Tests 210/210，`dotnet build` 0 警告；Kotlin `:core:domain:test` 109/109、`:core:engine:test` 207/207。

### RV-D3 校验期间取消，文件仍会提交并保留（2026-12-18，Android、Windows）
- 原因：写盘协程校验通过后，经 actor 选定最终名称（AU-D17 的 PlanCommit），actor 只检查文件是否已结束。取消只改任务状态、不改文件状态，所以校验期间取消（本机或对方）时 actor 仍同意提交，文件改名后留在接收目录中；之后的删除命令因文件已提交而跳过。不符合 18.3（取消时删除未完成的文件）。提交前就是这个行为，PlanCommit 本可以拦住。
- 改动（Kotlin、C# `FileTransferEngine.onPlanCommit`）：任务已结束时同样拒绝，写盘协程不再改名，临时文件随取消一并删除。
- 测试：两端 `FileTransferEngineTest(s)` 各新增 1 个：在写盘协程选定最终名称时（测试存储的 exists 钩子）取消任务；接收方任务为已取消、发送方为对方已取消，接收目录中没有文件，临时文件已删除，文件不是已完成。两端去掉新增的检查后测试失败。测试存储（两端 `HookedReceiveStorage`）为此新增 exists 钩子。
- 验证：C# Engine.Tests 211/211，`dotnet build` 0 警告；Kotlin `:core:engine:test` 208/208。

### RV-D4 重名重试跳过最小序号，且可能空转（2026-12-18，Android、Windows）
- 原因：写盘协程选定名称、改名时发现被占用（NameTaken）后，下一次从更大的序号开始选：
  - 基础名在选定之后、改名之前被占用时，下一个名称直接是 “(2)”，跳过 “(1)”，不符合 16.11 的“最小序号”；
  - 名称查询（exists）与改名结果不一致时（例如 MediaStore 看不到其他来源的同名文件），每次都选回同一个名称，并强制写一次库，重试满 256 次才失败。
  2942473 引入。
- 改动（Kotlin、C# 写盘协程 `commitPlanned`）：改名时被占用的名称记下来，之后选名时按已占用处理，序号仍从 1 开始取最小可用的。比较规则与名称查询相同（Windows 不区分大小写）。
- 测试：两端 `FileTransferEngineTest(s)` 各新增 1 个：
  - 选定 a.txt 之后、改名之前放入同名文件：最终名称为 “a (1).txt”（修复前为 “a (2).txt”）；
  - 名称查询总说可用、改名对前 3 个名称都说被占用：依次尝试 b.txt、b (1).txt、b (2).txt、b (3).txt，第 4 个成功。
  - 两端去掉“记下被占用的名称”后测试失败。测试存储（两端 `HookedReceiveStorage`）为此新增 exists、commitAs 的替代钩子。
- 验证：C# Engine.Tests 212/212，`dotnet build` 0 警告；Kotlin `:core:engine:test` 209/209。

### RV-D5 续传时未完成的文件可能被记为已完成（2026-12-18，Android、Windows）
- 原因：归约器处理 RESUME_PLAN 的 SKIP 时，把未结束的文件一律记为已完成。规范规定发送方对已完成、读取失败、校验失败的文件都发 SKIP。发送方读取失败时发的 FILE_READ_FAILED 因断开没有送达，续传时接收方就把一个并不存在的文件记为“已完成”，临时文件也不删除。改动前已有。
- 改动（Kotlin、C# `TransferReducer.onResumePlanned`）：
  - 接收方：未结束的文件收到 SKIP 时按读取失败处理，删除临时文件。接收方报告已完成的文件（包括 AU-D17 按记录找回的）在发出 RESUME_STATE 之前已记为完成，不受影响。
  - 发送方：照旧，SKIP 表示接收方已完成，记为已完成。
- 测试：两端 `TransitionTable(Test|Tests)` 各新增 1 个：接收方第 1 个文件收到一部分后中断，续传计划对它给出 SKIP；文件记为读取失败，产生删除临时文件的效果，任务继续传输。两端去掉新分支后测试失败。
- 验证：C# Domain.Tests 119/119、Engine.Tests 212/212，`dotnet build` 0 警告；Kotlin `:core:domain:test` 110/110、`:core:engine:test` 209/209。

### RV-D6 最近地址失效为本机或其他服务时不回退公告地址（2026-12-18，Android、Windows）
- 原因：AU-L17 让可信设备先试最近一次成功的地址，只有连接层失败才换公告地址。另外几种情况直接返回：
  - 最近地址已分配给本机（例如 DHCP 重新分配后本机拿到了对方原来的地址），得到“不能连接本机”；
  - 最近地址上是另一个服务或另一个版本的程序，得到协议错误或版本不兼容。
  最近地址只在主动连接成功后才更新，所以这台设备一直连不上。2942473 引入。
- 改动（Kotlin、C# `SessionManager.retriesNextAddress`）：尚未认证对方时，SelfConnection、ProtocolError、VersionIncompatible 也换下一个地址。最后一个地址的结果照常返回，公钥不一致等已认证之后的结果不变。
- 测试：两端 `SessionManagerTest(s)` 各新增 1 个：最近地址是本机地址、公告地址正确时连接成功；最近地址上是发送其他数据的服务时，回退到公告地址，连接成功。两端去掉新增的 3 种失败后测试失败。
- 验证：C# Engine.Tests 213/213，`dotnet build` 0 警告；Kotlin `:core:engine:test` 210/210。

### RV-D7 第一个地址认证后连接预算只剩一半（2026-12-18，Android、Windows）
- 原因：AU-L17 让非最后一个候选地址最多用剩余预算的一半，这个截止时间覆盖 TCP、握手和等待 SESSION_RESULT 全过程。第一个地址已经认证了对方，但对方超过约 5 s 才回复 SESSION_RESULT 时（例如对方读信任时被长事务挡住），连接以超时失败；已认证之后也不再换地址，剩下的预算浪费了。设计 C4.1 规定 Device 目标共用 10 s。2942473 引入。
- 改动（Kotlin、C# `SessionManager`）：`connectTo` 新增“认证之后的截止时间”参数，多候选连接传入总截止时间。TCP 连接和握手仍按本地址的一半预算；握手完成、认证对方之后，等待 SESSION_RESULT（以及合并到已有连接时的等待）用总截止时间。其他调用方不传，行为不变。
- 测试：两端 `SessionManagerTest(s)` 各新增 1 个：最近地址上是以 B 身份完成握手、6 s 后才回复 ACCEPTED 的接收方，公告地址无人应答；连接成功。两端去掉新参数后测试失败（5 s 时超时）。
- 验证：C# Engine.Tests 214/214，`dotnet build` 0 警告；Kotlin `:core:engine:test` 211/211。

### RV-D8 唤醒锁续期被推迟，长时间传输中会短暂失去唤醒锁（2026-12-18，Android）
- 原因：AU-D12 的唤醒锁带 60 min 超时、每 50 min 续期。锁已持有时，`acquireLocks` 不再获取，却把续期推后 50 min，而锁的到期时间不变。传输中回到前台时，应用会重新同步前台服务、再次调用 `acquireLocks`，续期被推到原来的到期时间之后，约有 20 min 没有唤醒锁；每回一次前台推迟一次。灭屏后设备可能挂起，传输被判为对方无响应。2942473 引入。
- 改动（`TransferForegroundService`）：续期逻辑提取为 `WakeLockRenewal`。每次 `hold()` 都重新获取（非引用计数的锁再次 acquire 会重新开始计时），并重新安排续期，到期时间与续期一起重新计时。服务只在第一次时创建唤醒锁。
- 测试：`AndroidAppFixesTest.wakeLockRenewal_holdAgainWhileHeld_restartsTheTimeout_soThereIsNoGap`：用假时钟，开始时获取、30 min 时再次 hold，之后到 300 min 每分钟检查，锁一直有效。把 `WakeLockRenewal` 改回原来的做法（已持有时不再获取）后，测试在 60 min 时失败。
- 验证：Kotlin `:app:testDebugUnitTest` 40 项（1 项原有跳过）全部通过。
- 未验证：真机上的唤醒锁行为仍需确认（超过 1 小时的后台传输、期间回到前台一次）。

### RV-D9 复制分享文件期间，本批读授权可能被释放（2026-12-18，Android）
- 原因：AU-L11 把复制移到锁外以后，同一批中已持久化读权限的原 URI，在复制结束、放进待发送列表之前，既不在待发送列表里，也不在发送中的列表里。这期间其他线程释放未使用的授权（另一次添加、任务结束、服务就绪），会把它们释放掉。列表仍引用原 URI，应用被结束后发送或续传会读取失败。2942473 引入。
- 改动（`LanTransferApp.addPendingSources`）：第一段锁内把本批已持久化的 URI 登记为“添加中”，`referencedSources` 把它们算作仍在使用；结束时（无论是否加入列表）撤销登记。
- 测试：`AndroidAppFixesTest.addPendingSources_grantsTakenForTheBatch_surviveAReleaseWhileAnotherFileIsBeingCopied`：先占满授权预算只留 1 个，一批 2 个文件中第 1 个持久化、第 2 个复制；复制停在分享方时，另一次添加触发释放；第 1 个文件的授权仍在，复制结束后它在待发送列表的第一项。去掉“算作仍在使用”后测试失败。测试用的分享方为此新增“打开时等待放行”的开关。
- 验证：Kotlin `:app:testDebugUnitTest` 41 项（1 项原有跳过）全部通过。

### RV-D10 部分提交失败被当成成功（2026-12-18，Android）
- 原因：`AndroidReceiveStorage` 的两个提交方法（`commit`、`commitAs`）中：
  - MediaStore 的 update 没有更新任何行（例如该项已被删除）时，仍返回成功；
  - SAF 的 renameDocument 在提供方出错时返回 null，被当作“名称未变”按成功处理（名称未变时它返回原 URI，不是 null）。
  后果是任务记为完成，文件却不存在，或者仍是 “.lt-…part” 临时名；SAF 的临时文件不在清理列表中，永远不会被删除。改动前已有。
- 改动：两个提交方法中，update 返回 0 或 renameDocument 返回 null 时返回“提交接收文件失败”。任务按写入失败中断，可以续传。
- 测试：`AndroidAppFixesTest.commitAs_mediaStoreUpdateThatChangesNoRow_isAFailure_notASuccess`：替身 MediaStore 的 update 返回 0 时 `commitAs` 和 `commit` 都返回失败，返回 1 时成功。去掉 update 结果检查后测试失败。
- 验证：Kotlin `:app:testDebugUnitTest` 42 项（1 项原有跳过）全部通过。
- 未自动测试：SAF 分支（Robolectric 中 renameDocument 的出错路径难以模拟），按代码审查确认。

### RV-D11 云同步目录中的占位符被当成链接，接收失败（2026-12-18，Windows）
- 原因：AU-L7 只看“重解析点”属性就把临时目录或临时文件当作链接。OneDrive 等云文件占位符（IO_REPARSE_TAG_CLOUD_*）也带这个属性，但不是链接。接收目录设在 OneDrive 同步的“桌面”“文档”下，同步客户端把 `.lantransfer-tmp` 或 .part 转成占位符之后，写入、提交全部失败，续传一直失败，清理也跳过；找回已提交文件（AU-D17）同样失效。2942473 引入。
- 改动（`FileSystemReceiveStorage`）：带重解析点属性时，用 FindFirstFile 读出重解析标记，只有带“名称代理”位（0x20000000，IsReparseTagNameSurrogate，即目录联接、符号链接等把访问转到别处的类型）时才按链接处理；读不到标记时仍按链接处理。写入、读取、提交、删除、清理列表和找回已提交文件都用这个判断。
- 测试：`PlatformWindowsTests.RV_D11_only_name_surrogate_reparse_points_count_as_links_cloud_placeholders_do_not`：
  - 目录联接、符号链接、WSL 符号链接的标记按链接处理；云文件占位符（CLOUD、CLOUD_1、CLOUD_F）、重复数据删除、应用执行别名不按链接处理；
  - 对 `mklink /J` 建立的目录联接读出 IO_REPARSE_TAG_MOUNT_POINT，联接里的临时文件仍被拒绝，普通目录里的不受影响。
  - 把判断改回“有标记就算”后测试失败。原有的 AU-L7 目录联接测试照常通过。
- 验证：`dotnet build` 0 警告，Platform.Windows.Tests 44/44。
- 未验证：没有在开启“文件随选”的 OneDrive 目录中实测，需要在 Windows 电脑上确认：把接收目录设到 OneDrive 同步的文件夹，接收一个大文件并中途断开再续传。

### RV-D12 完整路径超过 260 个字符的文件无法打开或定位（2026-12-18，Windows）
- 原因：AU-D6 之后能收下完整路径超过 260 个字符的文件，但“打开文件”和“在文件夹中显示”仍把原路径交给外壳 API（ShellExecuteEx、SHParseDisplayName、explorer /select），它们不接受超过 MAX_PATH 的路径。结果可能提示“文件已被移动或删除”或“没有可打开此文件的应用”，与实际情况不符；回退到 explorer 时可能打开别的文件夹，却返回成功。
- 改动（`ShellFileLocator`）：
  - 新增 `ShellPath`：路径不超过 MAX_PATH 时原样返回；更长时用 GetShortPathNameW 取 8.3 短路径（去掉 `\\?\` 前缀），短路径仍然超长或卷上没有短名称时返回 null。
  - 打开文件：用 `ShellPath` 的结果；为 null 时返回“没有可打开的应用”，界面照常提供“在文件夹中显示”。
  - 在文件夹中显示：用 `ShellPath` 的结果选中文件；为 null 时退而打开所在文件夹（不选中）。
- 测试：`PlatformWindowsTests.RV_D12_paths_over_max_path_are_given_to_the_shell_as_short_paths`：短路径原样返回；在临时目录中建一个完整路径超过 260 个字符的文件，得到的路径短于 260、没有 `\\?\` 前缀、能读出文件内容（本机得到 60 个字符的短路径）。卷上关闭 8.3 短名称时测试只检查返回 null。去掉长路径转换后测试失败。
- 验证：`dotnet build` 0 警告，Platform.Windows.Tests 45/45。
- 未验证：外壳实际打开和选中长路径文件需要手动确认：收一个文件名约 230 个字符的文件，在记录页点“打开文件”和“在文件夹中显示”。

### RV-D13 身份文件写入在改名失败时退回非原子覆写（2026-12-18，Android）
- 原因：`KeystoreIdentityStore` 写身份文件时先写临时文件再改名，改名失败时退回直接覆写 identity.bin。覆写到一半进程被结束，会留下残缺的文件，下次启动被判为损坏、备份后重置身份（需要重新配对）。AU-L13 的明文转加密让每个明文身份都会走一次这条路径。改动前已有。
- 改动（`DataStoreAndIdentity.kt`）：新增 `replaceAtomically`：临时文件写完后同步到磁盘，再用 `Files.move(ATOMIC_MOVE, REPLACE_EXISTING)` 替换；替换失败时原文件不变，临时文件删除，异常交给调用方（保存身份时报告“无法写入身份文件”，明文转加密时保持明文、下次再试）。
- 测试：`AndroidAppFixesTest.replaceAtomically_replacesTheFile_andOnRenameFailureLeavesTheOldFileIntact`：两次写入都替换成功；改名失败时报告失败、原文件内容不变、目录中没有留下临时文件。加回“改名失败时直接覆写”后测试失败。原有的身份明文转加密测试照常通过。
- 验证：Kotlin `:app:testDebugUnitTest` 43 项（1 项原有跳过）全部通过。

### 复查问题修复后的全量验证（2026-12-18，RV-M1–M4、RV-L1–L3、RV-D1–D13 之后）
- Windows：`dotnet build LanTransfer.sln -c Release` 0 警告 0 错误；`dotnet test --solution LanTransfer.sln -c Release` 447/447 通过。
- Android：`:core:protocol:test` 64、`:core:domain:test` 110、`:core:engine:test` 211、`:app:testDebugUnitTest` 43（1 项原有跳过）全部通过；`:app:assembleDebug` 成功；`:app:lintDebug` 无错误。UseKtx 警告由 34 条变为 35 条，新增 1 条是 RV-D1 在 `AndroidFiles.kt` 中沿用原写法的 `Uri.parse`，其余不变。
- iOS 未构建（iOS 暂停）。
- 需要真机或手动确认：RV-M4（记录页复制与搜索超过 1 KB 的文字）、RV-D1（Android 10 以上 MediaStore 找回）、RV-D8（超过 1 小时的后台传输、期间回到前台）、RV-D11（OneDrive 同步目录接收与续传）、RV-D12（长路径文件打开与选中）。

### RC-1 未安装 Windows App Runtime 的电脑上系统通知可能全部不显示（2026-12-19，Windows）
- 原因：WindowsAppSDK 2.5.1 的自包含、非打包应用在没有安装 Windows App Runtime 的电脑上调用 `AppNotificationManager.Register()` 时抛出 0x8007007E（缺少 `Microsoft.WindowsAppRuntime.Insights.Resource.dll`，上游 microsoft/WindowsAppSDK#6071、#6774，2.6.4 修复）。`TryRegister` 的空 catch 吞掉异常，之后所有通知都不显示，也不显示“通知未开启”横幅。
- 改动（用户决定升级依赖）：
  - `Directory.Packages.props`：`Microsoft.WindowsAppSDK` 2.5.1 元包换成 `Microsoft.WindowsAppSDK.Foundation` 2.7.2 组件包（只含 AppNotifications、AppLifecycle），两个项目的引用与锁文件一并更新（同时处理 RC-15 的安装体积）。
  - `AppNotificationNotifier`：系统调用移到 `INotificationPlatform`。注册失败只影响点击回调，通知照常显示，失败写入 `app.log`；显示失败时停止尝试，`Enabled` 置为 false，界面显示横幅。
- 测试：`PlatformWindowsTests.RC_1_registration_failure_still_shows_notifications_and_a_show_failure_turns_the_banner_on`：注册抛 0x8007007E 时通知仍显示、日志有记录；显示失败后 `Enabled` 为 false 且不再显示；注册成功时点击回调照常。把显示的判断改回“注册成功才显示”后测试失败。
- 验证：发布输出 334 MB → 255 MB，AI、WinUI、Widgets 等组件不再出现，`Microsoft.WindowsAppRuntime.dll`、Bootstrap、`.pri`、`e_sqlite3.dll` 仍在。
- 未验证：本机装有 Windows App Runtime、没有 Windows 沙盒，无法复现原问题；需要在干净的 Windows 10/11 上安装后确认通知显示、点击按钮能回到程序。

### RC-2 release 构建没有配置签名（2026-12-19，Android）
- 改动（`app/build.gradle.kts`）：先读环境变量 `LT_KEYSTORE_FILE`、`LT_KEYSTORE_PASSWORD`、`LT_KEY_ALIAS`、`LT_KEY_PASSWORD`，再读 `android/keystore.properties`；四项齐全时用 v2 + v3 签名（不用 v1，minSdk 26），缺任何一项时仍产出未签名 APK。`android/README.md` 写明配置方法、生成 keystore 的命令和 mapping 归档要求。
- 验证：不配置时产出 `app-release-unsigned.apk`；用临时生成的测试 keystore 时产出 `app-release.apk`，`apksigner verify` 显示 v2、v3 通过，v1 未用。测试 keystore 已删除。
- 未完成：正式 keystore 需要维护者生成并离线备份，不在仓库中。

### RC-3 完整路径超过 260 个字符的文件仍无法打开（2026-12-19，Windows，RV-D12 修复无效）
- 原因：本机实测对这类文件的 8.3 短路径调用 ShellExecuteEx，.bat、.vbs 以及先解析成 PIDL 再打开都返回 SE_ERR_ACCESSDENIED；界面显示“接收目录不存在或无法访问”。另外 8.3 名称只保留扩展名前 3 个字符（.batx → .BAT），外壳若按短扩展名选程序，会绕过打开前的确认。
- 改动（用户选择保存时截短）：
  - `NameCollisionResolver.Fit`、`Resolve(maxLength)`：先截主干、仍超时再截扩展名，截短后成为保留名时加 “_”。
  - `FileSystemReceiveStorage.Commit`：按目录长度算出名称上限，使完整路径不超过 259 个字符，重名序号也在这个长度内；目录本身太长（留给名称不足 32 个字符）时按原名保存。
  - `ShellFileLocator.OpenFile`：短路径扩展名与原名不同时不打开；用短路径打开失败时按“没有可打开的应用”提示，界面提供“在文件夹中显示”。
- 测试：`RC_3_long_names_are_shortened_so_the_full_path_stays_within_259_characters`（保留扩展名、重名加序号后仍不超限、保留名加前缀）；`RC_3_a_short_path_whose_extension_differs_is_not_opened`（.batx 的短路径不交给外壳、不询问确认，.pdf 照常用短路径打开）。AU-D6 的测试改用很深的目录，仍验证长路径能提交。分别去掉两处改动后对应测试失败。
- 未验证：截短后的文件在资源管理器中打开、选中需要手动确认。

### RC-4 前台服务快速启停时应用可能被系统终止（2026-12-19，Android）
- 原因：`syncForegroundServiceState` 在活跃状态变化时先 `startForegroundService`，很快又 `stopService`。stop 先于服务的 `startForeground` 到达时，系统以 “Context.startForegroundService() did not then call Service.startForeground()” 终止应用。关闭“后台接收”时发文件、对方立即拒绝即可触发。
- 改动：新增 `ForegroundServiceGate` 记录尚未被服务处理的启动请求。有未处理的启动请求时推迟停止；服务在 `onStartCommand` 进入前台后调用 `onForegroundServiceStartHandled()`，得知不再需要运行时 `stopSelf(startId)`。后台 30 s 关停网络的路径同样经过这个判断。
- 测试：`ForegroundServiceGateTest`（纯 JVM）：有未处理的启动请求时不能停止，两次请求要处理两次，多余的“已处理”不会使计数为负。原先的 Robolectric 测试在 CI 上与应用后台的设置监听同时启停服务而卡住（2477941 的线程堆栈显示卡在这个测试），已改为直接测试 `ForegroundServiceGate`；`LanTransferApp` 中的接入没有自动测试，需真机确认。
- 未验证：需要真机复现原崩溃并确认修复。

### RC-5、RC-6 分享页顶栏被状态栏遮挡；状态栏图标颜色不随应用内主题（2026-12-19，Android）
- 改动：
  - `ScreenTopBar` 增加 `windowInsets` 参数；分享页在 Scaffold 的 topBar 中传入状态栏与横向刘海区域。其他页面已按 innerPadding 留出状态栏，保持默认 0。
  - `LanTransferTheme` 每次组合后按应用内深浅色设置状态栏、导航栏图标颜色；新增 `values-night/themes.xml`，系统深色时启动窗口背景用深色画布色。
  - RC-16 的一部分：`MainShell` 的 NavHost 在留出 innerPadding 后标记为已消耗，对话页的 `imePadding` 不再重复计入导航栏高度。
- 验证：`:app:assembleDebug`、`:app:lintDebug` 通过。界面效果需要在真机上确认：分享页顶栏、应用内选深色而系统浅色时的状态栏图标、对话页弹出键盘时输入框位置。

### RC-7 没有跨端互通测试（2026-12-19，Android、Windows）
- 原因：`interop.yml` 的场景步骤只输出一行文字，两个 PeerCli 都是返回 2 的占位程序，Android 与 Windows 两套引擎从未互相测试过。
- 改动（用户决定现在实现，tasks.md 任务 22 的大部分）：
  - `android/tools/peer-cli`、`windows/tools/LanTransfer.PeerCli`：各自运行真实的 `EngineHost`（会话、配对、文字、文件传输、发现与 Noise），加上 TCP/UDP 传输、文件系统接收存储与内存存储，通过 stdin/stdout 的 JSON Lines 控制。两端只报告一个虚拟接口（192.168.77.1/24、.2/24），套接字实际绑定 127.0.77.N，进出地址映射回虚拟地址，生产代码的地址检查不变；UDP 广播、组播改为发给其他对端，端口加 1000，避免与本机运行的正式客户端冲突。
  - `interop-tests/run-interop.ps1`：在同一台机器上启动两端，每个场景按两个方向运行；`interop.yml` 改为运行它，失败时上传两端日志。夜间运行另加 4.5 GiB 文件。
  - 场景：发现；手动地址与点选的验证码配对（两端验证码相同、信任记录正确）；解除配对；扫码配对；文字（多种文字与换行、150 000 字节、恰好 1 MiB，超出 1 字节时本地拒绝）；多文件（空文件、5 MiB 随机文件、中文与表情文件名，比对 SHA-256 与保存的名称）；文件名处理（非法字符、`..\`、控制字符、双向控制字符、Windows 保留名）；拒绝、发送方与接收方取消（传输中收发文字）；断开后续传（确认没有从头重传）；源文件修改后续传；中断期间取消、重连后送达。
- 结果：38 个场景全部通过（约 50 s，连续 3 次），夜间模式 40 个全部通过。没有发现两端不一致。
- 未实现：`--proto` 版本参数（`EngineHost` 不能指定协议版本）、注入非法 UTF-8、record 级故障注入代理（目前只有限速和断开全部连接）、公钥不一致、3 个对端并行、Property 51 差分测试。tasks.md 任务 22 未勾选，已写明进度。
- 未验证：本机没有 PowerShell 7，CI 使用的 `pwsh` 未在本地运行（脚本在 Windows PowerShell 5.1 下通过）；需要推送后看 interop 工作流。

### RC-8 VPN 与虚拟网卡被当作局域网接口（2026-12-19，Windows）
- 改动（`WindowsNetworkMonitor`）：排除类型为 Tunnel、PPP 的接口，以及名称或描述含 TAP-、Wintun、WireGuard、OpenVPN、ZeroTier、Tailscale、VPN、tun 的网卡，与 Android 排除 tun/ppp/wg 接口相同。Hyper-V、VMware 等虚拟交换机可能桥接真实局域网，仍只排在最后。
- 测试：`RC_8_vpn_adapters_are_excluded_virtual_switches_are_not`，用本机实际存在的网卡名称和描述（TAP-Windows Adapter V9、OpenVPN Data Channel Offload、Intel Wireless、Realtek、Hyper-V）。把 `IsVpnAdapter` 改成恒为 false 后测试失败。

### RC-9 安装与卸载总提示程序在其他会话中运行，静默安装无法完成（2026-12-19，Windows）
- 原因：`AppMutex` 与 `InitializeSetup` 中的 WMI 查询都会找到当前会话中的实例，用户只能手动退出，`CloseApplications` 不起作用；静默安装时提示框返回“取消”，安装直接退出。
- 改动（`LanTransfer.iss`）：去掉 `AppMutex`；安装时只查找其他会话中的实例（当前会话中的由 Restart Manager 在“准备安装”时关闭，静默安装同样会关闭）；卸载不经过 Restart Manager，仍检查所有会话。提示文字分为“其他用户会话中运行”和“正在运行”两种。
- 未验证：本机没有安装 Inno Setup，脚本未编译；需要手动运行一次 `installer.yml`，并在真机上验证程序运行时升级安装、静默升级和卸载。

### RC-10 写入剪贴板的文字进入剪贴板历史与云剪贴板（2026-12-19，Windows）
- 改动（`Win32Clipboard`）：写入时附带注册格式 `CanIncludeInClipboardHistory`、`CanUploadToCloudClipboard`（DWORD 0），与 Android 的 IS_SENSITIVE（AU-L15）对应；标记写入失败不影响复制结果。
- 测试：`RC_10_clipboard_writes_are_marked_to_stay_out_of_history_and_cloud_sync` 检查两个格式已注册、数据为 4 字节 0。
- 未验证：需要在开启剪贴板历史的电脑上确认 Win+V 中看不到复制的文字。

### RC-11 局域网内任意主机可让二维码配对令牌失效（2026-12-19，Android、Windows）
- 原因：`PairingTokenRegistry` 合计失败 5 次就作废令牌，局域网内任意主机持续发送错误令牌，扫码配对就一直失败。
- 改动：失败按校验请求的来源 IP 计数，一个来源失败满 5 次只拒绝这个来源，令牌对其他来源仍然有效，也不触发二维码刷新；记录的来源最多 256 个，超出的共用一个计数。`PairingService` 传入连接的来源 IP。需求 8.6、协议规范 1 与 11、CHANGELOG、设计 C3.5 与 Property 30 同步。
- 测试：两端 Property 30 的参考模型改为按来源计数（3 个来源随机穿插）；示例测试新增“一个来源失败 20 次后其他来源仍可配对”“来源超过上限时共用计数”。两端 `PairingService` 的令牌测试改为失败后二维码不刷新。把来源参数忽略后 Property 30 与示例测试失败。

### RC-12 启动恢复中途读取失败时，未送达的文字无法重试（2026-12-19，Android、Windows，RV-M3 引入）
- 改动（两端 `TextService.restore`）：某批正文读取失败时只结束这个对端，已读到的照常显示，提示一次存储失败，最后仍执行 `Restored(pending)`。
- 测试：Kotlin `TextServiceTest` “RC-12：启动恢复中途读取正文失败时，未送达的文字仍可重试”，C# `RC_12_Restore_BodyLoadFailsMidway_UndeliveredTextStillRetriable`；测试库的历史存储新增按调用次数注入失败。改回直接返回后两端测试都失败。

### RC-13 复制分享文件在超时边界上可能不关闭文件（2026-12-19，Android）
- 改动（`providerCall`）：结果归属由一次比较并交换决定：工作线程先完成交接时由调用方处理（调用方此时已超时就等它返回后关闭），调用方先放弃时由工作线程关闭。新增只供测试使用的 `afterHandOff`。
- 测试：`AndroidAppFixesTest.providerCall_resultProducedAtTheTimeout_isStillClosed`：交接完成后调用方才超时、以及调用方先放弃两种顺序下结果都被关闭。去掉调用方的关闭后测试失败。

### RC-14 版本号没有传递到程序和安装包（2026-12-19，Windows）
- 改动：`Directory.Build.props` 新增 `<Version>1.0.0</Version>` 作为唯一来源；`installer.yml` 读取它，`v*` 标签与它不一致时失败，并以 `/DMyAppVersion` 传给 Inno Setup；安装包 exe 设置 `VersionInfoVersion`。
- 验证：本地按工作流中的同一段 PowerShell 读出 1.0.0。工作流需要手动运行一次确认。

### RC-15 没有应用图标；安装体积包含大量未使用的组件（2026-12-19，Windows）
- 改动：新增 `tools/make-app-icon.ps1` 生成 `Assets/LanTransfer.ico`（16–256 像素，图案与托盘图标、Android 启动图标相同），`LanTransfer.App.csproj` 设置 `ApplicationIcon`。体积见 RC-1（元包换成组件包，发布输出 334 MB → 255 MB）。
- 验证：从编译出的 `LanTransfer.exe` 中能取出该图标。

### RC-16 Android 其他发布问题（2026-12-19）
- 输入框与键盘的空隙：见 RC-5、RC-6。
- release 包未在 CI 中运行：新增 `android/tools/release-smoke.sh`；`android-instrumented.yml` 用临时调试密钥构建 release 包，在每个模拟器上安装、启动主界面，检查没有崩溃记录且进程仍在。
- 混淆映射未存档：`android-jvm.yml` 上传 `mapping.txt`，保留 90 天；正式发布时随版本归档写入 `android/README.md`。
- 安装包带无用文件：`packaging.resources.excludes` 去掉 `DebugProbesKt.bin` 与 BouncyCastle 的 `CertPathReviewerMessages*.properties`；`bundle.language.enableSplit = false`。签名后的 release APK 中已没有这些文件。
- 未验证：CI 中的冒烟测试需要推送后确认。

### RC-17 构建命令与测试数量过时（2026-12-19，文档）
- 根 README 的 Windows 命令改为在 `windows/` 中运行（`global.json` 生效）、去掉会在新克隆上失败的 `--no-restore`，ISCC 写完整路径；`windows/README.md` 测试数量改为 455，补充 ISCC 路径、发布前清空输出目录、版本号与图标的说明。

### RC-18 规范与实现不一致；FILE_CHUNK 检查顺序两端不同；测试向量清单检查不完整（2026-12-19，Android、Windows）
- 规范（不改线上格式）：第 1 节写入两端已在用的保护性限制；第 14 节按实现写明未知或已结束任务的消息处理；第 11 节写明令牌按来源计数、失败后关闭连接、使用中按无效处理；第 3 节写明取不到接收接口时的处理。CHANGELOG 同步。
- 代码：两端新增同样的 `checkChunk` / `CheckChunk`，先判断 offset 与流控窗口（协议错误），再判断超过 size。以前 Windows 先判断超过 size，同时违反两条时回复 CHECKSUM_FAILED 并继续，Android 则断开。
- 测试：两端新增 FILE_CHUNK 检查顺序测试；两端向量清单测试改为与本端读取的文件完全一致（含 filename-sanitizer.json）。

### RC-19 防火墙状态检查不考虑域网络和组策略（2026-12-19，Windows）
- 改动（`FirewallManager`）：规则覆盖域、专用、公用三个配置文件，检查时把已开启防火墙的域配置文件也计入；`LocalPolicyModifyState` 不为 0（组策略不合并本地规则或阻止全部入站）时显示警告。需求 3.5 与设计 C7.3 同步。已安装的旧规则只覆盖专用 + 公用，域配置文件开启时会提示修复。
- 测试：`RC_19_firewall_rules_cover_the_domain_profile_and_group_policy_overrides_are_flagged`。本机读出 `LocalPolicyModifyState` = 0。

### RC-20 打标签构建安装包前不运行测试（2026-12-19，CI）
- 改动：`installer.yml` 在发布前运行全部测试。

### 发布前检查问题修复后的验证（2026-12-19）
- Windows：`dotnet build LanTransfer.sln -c Release` 0 警告 0 错误；`dotnet test --solution LanTransfer.sln -c Release` 455/455 通过（Protocol 69、Domain 119、Engine 216、Platform.Windows 51）。
- Android：`:core:protocol:test` 64、`:core:domain:test` 110、`:core:engine:test` 213 通过；`:app:testDebugUnitTest` 45（1 项原有跳过）通过；`:app:assembleDebug`、`:app:assembleRelease`（R8）成功；`:app:lintDebug` 无错误；警告 UseKtx 35、ObsoleteSdkInt 1 与之前相同，AppBundleLocaleChanges 因 `bundle.language.enableSplit = false`（RC-16）消失。
- 互通测试：`interop-tests/run-interop.ps1` 38/38 通过（两端都用本节改动后的代码重新构建）。
- 反向验证：RC-1、3、4、8、11、12、13 去掉修复后对应测试失败，恢复后通过。
- 需要真机或手动确认：RC-1（干净系统上的通知）、RC-3（截短后的文件打开）、RC-4（快速启停）、RC-5/6（界面）、RC-9（安装与升级）、RC-10（Win+V）。

### 890daf3 的 CI 失败跟进（2026-12-19）
- 结果：interop 通过；windows 失败在“测试”步骤（93 s，平时约 63 s）；android-jvm 在“构建、静态检查与 JVM 测试”步骤运行 60 min 后被取消（上次 233 s）；android-instrumented 中 API 29、36 失败在“构建 release 冒烟测试 APK”，API 26 失败在模拟器步骤（工程中没有仪器测试，应是 release 冒烟测试），API 33、34 通过；ios 按约定不处理。作业日志需要登录才能下载，未看到具体原因。
- windows：本机限制 2 核运行 2 轮，1 轮在 `RV_D3_cancelling_during_verification_does_not_commit_the_file` 超时 60 s。原因是测试竞态：文件很小时，B 在 A 的 `SendAsync` 返回之前就进入钩子，此时任务 ID 还没赋值，取消没有发出。改为从 B 自己的任务列表取 ID；Kotlin 端同一测试同样修改。改后 2 核下 4 轮 455/455 通过。该测试由 9ddf7cb 引入。
- 诊断：作业日志读不到，改为把失败原因写成错误注释（不登录也能通过 API 读到）。
  - `.github/scripts/annotate-failure.py`：从日志中提取 Gradle 的 “What went wrong”、失败的测试、开始后没有结束的测试、dotnet 失败的测试、release 冒烟测试的结果。
  - `.github/scripts/test-diagnostics.init.gradle.kts`：android-jvm 打印每个测试的开始与结束，测试任务 12 min 时限，步骤 30 min 时限；`dump-test-jvms.sh` 在 6、9、12 min 导出测试进程的线程堆栈，卡住时能看到是哪个测试、卡在哪里。
  - android-jvm、android-instrumented、windows 的构建与测试输出另存一份，失败或取消时写成注释；`release-smoke.sh` 记录设备 API 级别、失败的命令和崩溃记录。
- `android/local.properties`（不入仓库）的 `sdk.dir` 改为实际的 SDK 目录 `D:\ProgramFiles\Android\SDK`，Gradle 不再提示目录不存在。
- android-jvm 卡住的原因（abb9e33 的错误注释）：Robolectric 运行测试前自己从 Maven Central 下载约 150 MB 的 `android-all-instrumented` 运行时，没有超时和重试，CI 上下载卡住（20 min、60 min 超时）或失败（“Failed to fetch maven artifact”）。改为由 Gradle 下载（新增 `robolectricRuntime` 配置，版本写在 `libs.versions.toml`，锁文件同步），测试以 `robolectric.offline` 模式使用这份文件；隐藏本机原有缓存后 `:app:testDebugUnitTest` 45 项（1 项原有跳过）通过。
- 2477941 的 CI：Robolectric 运行时下载问题已解决；android-jvm 改为卡在 RC-4 的 Robolectric 测试（线程堆栈与超时前的测试事件都指向它），按上一条改为纯 JVM 测试。另外 `finishSend_removesOnlySentFiles_andInFlightSendKeepsItsCopies` 在本地偶发失败一次：测试先复制再加入待发送列表，应用后台的清理恰好落在两步之间时删掉副本。改为先把副本放进列表再复制（实际的 `addPendingSources` 在复制期间登记“复制中”，没有这个空档）。debug、release 单元测试各 45 项（1 项原有跳过）通过。
- Windows 偶发失败 `EngineHostTests.Discovery_routes_text_and_file_transfer_and_unpair_cancels_tasks`（等“B 发现 A”超过 10 s）：测试把假时钟推进固定的 2.5 s 后停住，再按真实时间等待。公告循环在线程池上启动，CI 机器慢时它在时钟推进之后才开始等下一次公告，时钟停住后这次公告永远不会发出。新增 `TextKit.StepUntilAsync`，一边推进假时钟一边等待；同样写法的 `Shutdown_stops_all_and_restart_reuses_identity` 和 DiscoveryServiceTests 中两处一并修改。2 核下 3 轮 455/455 通过。
