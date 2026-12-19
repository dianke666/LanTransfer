# 协议变更记录

每个 Protocol_Version 一节。新增消息类型、字段或枚举值时，在规范中的“引入”列写明版本号，并在这里登记。修改协议或测试向量时，两端测试必须同时通过。

## 1.0

首个版本，引入以下全部内容：

- 通用编码：大端整数、严格 UTF‑8 String、TLV Struct（tag 严格递增、未知 tag 跳过）、List\<Struct\>、规范编码。
- Discovery_Announcement（`LTDA`，tag 1–6；`device_type` 预留 `3 = iOS`）。
- QR_Payload（`LT1:` + RFC 4648 Base32，tag 1–6）。
- 连接前导 `LANT` + major + minor 与版本协商。
- 握手 Noise_XX_25519_AESGCM_SHA256，prologue `LanTransfer-Noise-v1` ‖ Preamble_I ‖ Preamble_R，HandshakeIdentity（tag 1–4）。
- 安全记录层（AES‑256‑GCM，`len:u16`）。
- Frame（magic `4C 54`，7 字节帧头，`MAX_PAYLOAD` = 2 MiB）。
- 消息类型 `01`–`03`、`10`–`17`、`20`–`22`、`30`–`3A` 及其全部字段与枚举值。
- 配对验证码（commitment、SAS）。

### 1.0 规范澄清（不改变线上格式）

- 文件名处理（接收方本地规则，不影响线上格式）：S2 另外把双向控制字符 U+061C、U+200E、U+200F、U+202A–U+202E、U+2066–U+2069 替换为 "_"（需求 16.5）。`filename-sanitizer.json` 新增 2 条向量。iOS 实现尚未跟进，iOS 的向量一致性测试会在这 2 条上失败。
- HandshakeIdentity 的 display_name：接收方只检查码点数 1–32，控制字符原样保留，与 Discovery_Announcement 一致（规范 6）。此前规范写的是“不含控制字符”，三端实现一直只检查码点数（AU-D2）。
- Pending 阶段的限制写入规范 12：单帧载荷 64 KiB、最多 32 条消息、R 只在等待时接受 PAIR_COMPLETE。三端实现早已如此（iOS 按尚未读取的消息数计算 32 条上限，Android、Windows 按已交付的消息数），此前只写在设计文档中（AU-D3）。
- intent 为 PAIR / QR_PAIR 时，I 的设备 ID 已是 R 的 Trusted_Device、公钥却不一致：R 直接关闭连接（规范 12，AU-L16）。此前 R 会进入配对流程，用户接受后替换保存的公钥。iOS 尚未跟进。
- 续传时接收方对 RESUME_PLAN 的处理（规范 9）：SKIP 只对本地已结束的文件表示“跳过”，本地仍未结束的文件按读取失败处理并删除临时文件；本地已结束的文件收到 RESTART 时保持不变。此前 Android、Windows 把未结束的文件记为已完成，并会删除已完成文件的临时引用（在 Android 的 MediaStore 上就是最终文件）（RV-D5、RV-L1）。iOS 尚未跟进。
- 扫码配对的令牌失败次数按来源 IP 计算（规范 1、11，RC-11）：一个来源失败 5 次只拒绝这个来源，令牌对其他来源仍然有效，也不刷新二维码。此前合计失败 5 次即作废令牌，局域网内任意主机持续发送错误令牌即可让扫码配对一直失败。线上格式不变。iOS 尚未跟进。
- 写明各端已经在用、此前只在设计文档中的保护性限制（规范 1）：每个对端 16 个未结束接收任务、每分钟 30 个新任务、32 MiB 待发送数据、未认证入站 16 / 每 IP 4 个连接、续传每步 30 s、等待配对完成 15 s、256 个未配对设备。
- 未知或已结束任务的消息处理按实现写明（规范 14）：TRANSFER_CANCEL、FILE_ACK、FILE_RESULT、FILE_OFFER_REPLY 引用未知 transfer_id 时忽略。此前规范要求对 TRANSFER_CANCEL 回复 UNKNOWN_TRANSFER，Android、Windows 一直没有回复。
- 显示方校验令牌失败后关闭连接、令牌使用中时按无效处理，按实现写明（规范 11）。
- FILE_OFFER、RESUME_STATE、RESUME_PLAN 的 `files` 列表元素数上限为 1000：`count` 超过 1000 时在解析元素之前即为 `MalformedPayload` 并关闭连接（规范 2.3、9.5）。此前文本把文件数超过 1000 写成回复 INVALID_OFFER 的语义错误；文件数为 0 仍是语义错误，回复 INVALID_OFFER。
