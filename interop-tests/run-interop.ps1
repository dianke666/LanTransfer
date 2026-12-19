# 跨端互通场景运行器：在同一台 Windows 电脑上启动 JVM peer-cli（Android 引擎）与 .NET PeerCli（Windows 引擎），
# 经各自 stdin / stdout 的 JSON Lines 控制接口驱动，按两个方向（.NET 为 A、JVM 为 B，再交换）各运行一遍全部场景。
# 用法见 interop-tests/README.md。任何不一致或超时都以非零退出码结束，并打印失败的场景、原因与两端日志末尾。
#
# 兼容 Windows PowerShell 5.1 与 PowerShell 7：5.1 按系统代码页读取无 BOM 的脚本，所以字符串字面量只用 ASCII，
# 非 ASCII 的测试数据由码点生成；控制通道上的 JSON 也只含 ASCII（非 ASCII 写成 \uXXXX）。

[CmdletBinding()]
param(
    # installDist 输出的 lib 目录（android/tools/peer-cli/build/install/peer-cli/lib）
    [string]$JvmLib,
    # dotnet build 输出的 LanTransfer.PeerCli.dll
    [string]$DotnetPeer,
    # 工作目录（每次运行前清空）
    [string]$WorkDir,
    # 只运行一个方向：Both、DotnetFirst（.NET 为 A）、JvmFirst（JVM 为 A）
    [ValidateSet('Both', 'DotnetFirst', 'JvmFirst')]
    [string]$Direction = 'Both',
    # 仅夜间运行的场景（> 4 GiB 文件等）；默认取环境变量 LT_INTEROP_NIGHTLY
    [switch]$Nightly,
    # 多文件场景中随机文件的大小（字节）
    [long]$RandomFileBytes = 0,
    # 夜间场景的大文件大小（字节），默认 4.5 GiB
    [long]$HugeFileBytes = 4831838208
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $JvmLib) { $JvmLib = Join-Path $repo 'android/tools/peer-cli/build/install/peer-cli/lib' }
if (-not $DotnetPeer) { $DotnetPeer = Join-Path $repo 'windows/tools/LanTransfer.PeerCli/bin/Release/net10.0/LanTransfer.PeerCli.dll' }
if (-not $WorkDir) { $WorkDir = Join-Path $PSScriptRoot 'build' }
if (-not $PSBoundParameters.ContainsKey('Nightly')) { $Nightly = [bool]($env:LT_INTEROP_NIGHTLY -eq 'true') }
if ($RandomFileBytes -le 0) { $RandomFileBytes = if ($Nightly) { 256MB + 123 } else { 5MB + 123 } }

$Utf8 = New-Object System.Text.UTF8Encoding($false)
$MiB = 1048576

# ---------------------------------------------------------------- 输出与断言

function Write-Step([string]$msg) {
    Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $msg)
}

function Fail([string]$msg) {
    throw "CHECK FAILED: $msg"
}

function Assert-Equal($expected, $actual, [string]$what) {
    if ("$expected" -cne "$actual") { Fail "$what`: expected '$expected', got '$actual'" }
}

function Assert-True([bool]$cond, [string]$what) {
    if (-not $cond) { Fail $what }
}

# ---------------------------------------------------------------- JSON

function ConvertTo-AsciiJson($obj) {
    $json = ConvertTo-Json -InputObject $obj -Compress -Depth 10
    return [regex]::Replace($json, '[^\x00-\x7F]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
}

function Get-Prop($obj, [string]$name) {
    $p = $obj.PSObject.Properties[$name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

# ---------------------------------------------------------------- 对端进程

function Resolve-Exe([string]$envRoot, [string]$relative, [string]$command) {
    if ($envRoot) {
        $candidate = Join-Path $envRoot $relative
        if (Test-Path $candidate) { return $candidate }
    }
    $c = Get-Command $command -ErrorAction SilentlyContinue
    if ($null -eq $c) { throw "cannot find $command (set JAVA_HOME / DOTNET_ROOT or put it on PATH)" }
    return $c.Source
}

function Start-Peer([string]$Kind, [string]$Address, [string]$Name, [string]$Work) {
    New-Item -ItemType Directory -Force -Path $Work | Out-Null
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    if ($Kind -eq 'jvm') {
        $psi.FileName = $script:JavaExe
        $psi.Arguments = "-Xmx384m -cp `"$JvmLib\*`" com.lantransfer.peercli.MainKt --address $Address --work `"$Work`" --name $Name"
    } else {
        $psi.FileName = $script:DotnetExe
        $psi.Arguments = "`"$DotnetPeer`" --address $Address --work `"$Work`" --name $Name"
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.StandardOutputEncoding = $Utf8
    $proc = [System.Diagnostics.Process]::Start($psi)
    $peer = [pscustomobject]@{
        Kind = $Kind; Name = $Name; Address = $Address; Work = $Work; Proc = $proc
        Pending = $null; Stash = @{}; NextId = 0; Info = $null
    }
    $script:Peers += $peer
    $ready = Read-PeerMessage $peer 60000
    if ((Get-Prop $ready 'event') -ne 'ready') { throw "$Name did not start: $(ConvertTo-AsciiJson $ready)" }
    $peer.Info = $ready
    Write-Step "started $Name ($Kind) device=$($ready.deviceId) at $($ready.address):$($ready.port)"
    return $peer
}

# 读取下一行并解析；在 timeoutMs 内没有输出时返回 $null。
function Read-PeerMessage($peer, [int]$timeoutMs) {
    if ($null -eq $peer.Pending) { $peer.Pending = $peer.Proc.StandardOutput.ReadLineAsync() }
    if (-not $peer.Pending.Wait([Math]::Max(1, $timeoutMs))) { return $null }
    $line = $peer.Pending.Result
    $peer.Pending = $null
    if ($null -eq $line) {
        $code = if ($peer.Proc.HasExited) { $peer.Proc.ExitCode } else { 'still running' }
        throw "$($peer.Name) closed its output (exit code: $code)"
    }
    return ($line | ConvertFrom-Json)
}

function Send-Request($peer, [string]$Cmd, [hashtable]$Params) {
    $peer.NextId = $peer.NextId + 1
    $req = @{ id = $peer.NextId; cmd = $Cmd }
    if ($Params) { foreach ($k in $Params.Keys) { $req[$k] = $Params[$k] } }
    $peer.Proc.StandardInput.Write((ConvertTo-AsciiJson $req) + "`n")
    $peer.Proc.StandardInput.Flush()
    return $peer.NextId
}

function Receive-Reply($peer, [int]$Id, [int]$TimeoutMs, [string]$Cmd, [switch]$AllowError) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while (-not $peer.Stash.ContainsKey("$Id")) {
        $left = [int]($deadline - [DateTime]::UtcNow).TotalMilliseconds
        if ($left -le 0) { Fail "no reply from $($peer.Name) to '$Cmd' (#$Id) within $TimeoutMs ms" }
        $m = Read-PeerMessage $peer $left
        if ($null -eq $m) { continue }
        if ($null -ne (Get-Prop $m 'event')) { Write-Step "$($peer.Name) event: $(ConvertTo-AsciiJson $m)"; continue }
        $peer.Stash["$($m.id)"] = $m
    }
    $r = $peer.Stash["$Id"]
    $peer.Stash.Remove("$Id")
    if (-not $r.ok -and -not $AllowError) { Fail "$($peer.Name) '$Cmd' failed: $($r.error)" }
    return $r
}

# 发送命令并等待回复。peer 端的等待类命令使用 timeoutMs，脚本多等 10 s。
function Invoke-Peer($peer, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 30000, [switch]$AllowError) {
    $p = @{} + $Params
    $p['timeoutMs'] = $TimeoutMs
    $id = Send-Request $peer $Cmd $p
    return Receive-Reply $peer $id ($TimeoutMs + 10000) $Cmd -AllowError:$AllowError
}

function Stop-Peers {
    foreach ($p in $script:Peers) {
        try {
            if (-not $p.Proc.HasExited) {
                try { $p.Proc.StandardInput.Close() } catch { }
                if (-not $p.Proc.WaitForExit(10000)) { $p.Proc.Kill() ; $p.Proc.WaitForExit(5000) | Out-Null }
            }
        } catch {
            Write-Step "could not stop $($p.Name): $_"
        }
    }
    $script:Peers = @()
}

function Show-PeerLogs {
    foreach ($p in $script:Peers) {
        $log = Join-Path $p.Work 'peer.log'
        if (Test-Path $log) {
            Write-Host "----- last lines of $($p.Name) log ($log) -----"
            Get-Content -Path $log -Tail 60 -Encoding UTF8 | ForEach-Object { Write-Host $_ }
        }
    }
}

# ---------------------------------------------------------------- 测试数据

function U([int[]]$cps) {
    return -join ($cps | ForEach-Object { [char]::ConvertFromUtf32($_) })
}

function Get-Sha256Hex([byte[]]$bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '') } finally { $sha.Dispose() }
}

function Get-FileSha256([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-TextFile([string]$path, [string]$text) {
    $bytes = $Utf8.GetBytes($text)
    [System.IO.File]::WriteAllBytes($path, $bytes)
    return [pscustomobject]@{ Path = $path; Bytes = $bytes.Length; Sha = Get-Sha256Hex $bytes }
}

# 由种子决定内容的随机文件，按 1 MiB 分块写出。
function New-RandomFile([string]$path, [long]$size, [int]$seed) {
    $rng = New-Object System.Random($seed)
    $buf = New-Object byte[] $MiB
    $fs = [System.IO.File]::Create($path)
    try {
        $left = $size
        while ($left -gt 0) {
            $n = [int][Math]::Min([long]$MiB, $left)
            $rng.NextBytes($buf)
            $fs.Write($buf, 0, $n)
            $left -= $n
        }
    } finally { $fs.Dispose() }
}

# 内容全为 0 的大文件：只设置长度、不写入数据（NTFS 读取未写入的部分时返回 0），供 > 4 GiB 场景使用。
function New-ZeroFile([string]$path, [long]$size) {
    $fs = [System.IO.File]::Create($path)
    try { $fs.SetLength($size) } finally { $fs.Dispose() }
}

# 构造恰好 targetBytes 个 UTF-8 字节的文字：重复多种文字的行，末尾用 ASCII 补齐。
function New-LongText([int]$targetBytes, [string]$tag) {
    $sb = New-Object System.Text.StringBuilder
    $unit = ' ' + (U 0x4E2D, 0x6587, 0x6D4B, 0x8BD5) + ' ' + (U 0x0394, 0x03B5, 0x03BB, 0x03C4, 0x03B1) + ' ' + (U 0x1F680, 0x1F30D) + ' e' + (U 0x0301) + "`r`n"
    $unitBytes = $Utf8.GetByteCount($unit)
    $len = 0
    $i = 0
    while ($true) {
        $head = '{0} {1:D6}' -f $tag, $i
        $need = $Utf8.GetByteCount($head) + $unitBytes
        if ($len + $need -gt $targetBytes) { break }
        [void]$sb.Append($head).Append($unit)
        $len += $need
        $i++
    }
    [void]$sb.Append('x' * ($targetBytes - $len))
    $text = $sb.ToString()
    if ($Utf8.GetByteCount($text) -ne $targetBytes) { throw "internal: long text has $($Utf8.GetByteCount($text)) bytes" }
    return $text
}

function New-ShortText([string]$tag) {
    return "$tag Hello, " + (U 0x4F60, 0x597D, 0xFF0C, 0x4E16, 0x754C) + ' Gr' + (U 0x00FC) + (U 0x00DF) + 'e ' +
        (U 0x041F, 0x0440, 0x0438, 0x0432, 0x0435, 0x0442) + ' ' + (U 0x05E9, 0x05DC, 0x05D5, 0x05DD) + ' ' +
        (U 0x1F600, 0x1F44D, 0x1F3FD, 0x1F468, 0x200D, 0x1F469, 0x200D, 0x1F467) + ' a' + (U 0x0308) + "`tTAB`r`nCRLF`nLF`rCR " +
        (U 0xFEFF) + 'zwnbsp ' + (U 0x200B) + 'zwsp ' + (U 0x10FFFF) + ' end'
}

# ---------------------------------------------------------------- 场景

$script:Peers = @()
$script:Results = New-Object System.Collections.Generic.List[object]

function Invoke-Scenario([string]$name, [scriptblock]$body) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Step "=== $name"
    try {
        & $body
    } catch {
        $script:Results.Add([pscustomobject]@{ Scenario = $name; Result = 'FAIL'; Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1) })
        throw "[$name] $($_.Exception.Message)"
    }
    $script:Results.Add([pscustomobject]@{ Scenario = $name; Result = 'PASS'; Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1) })
}

function Get-Trusted($peer, [string]$deviceId) {
    $r = Invoke-Peer $peer 'trusted'
    return ,@($r.devices | Where-Object { $_.deviceId -eq $deviceId })
}

function Assert-Trusts($peer, $other) {
    $t = Get-Trusted $peer $other.Info.deviceId
    Assert-Equal 1 $t.Count "$($peer.Name) trusts $($other.Name)"
    Assert-Equal $other.Info.publicKey $t[0].publicKey "$($peer.Name): saved public key of $($other.Name)"
    Assert-Equal $other.Info.deviceType $t[0].deviceType "$($peer.Name): saved device type of $($other.Name)"
    Assert-Equal $other.Info.name $t[0].name "$($peer.Name): saved name of $($other.Name)"
}

function Wait-Session($peer, $other, [bool]$open) {
    Invoke-Peer $peer 'waitSession' @{ peer = $other.Info.deviceId; open = $open } 20000 | Out-Null
}

# 发现：两端经（映射后的）UDP 公告看到对方，公告中的名称、设备类型、协议版本、地址与监听端口正确。
function Test-Discovery($A, $B) {
    foreach ($pair in @(@($A, $B), @($B, $A))) {
        $me = $pair[0]; $other = $pair[1]
        $d = (Invoke-Peer $me 'waitDevice' @{ deviceId = $other.Info.deviceId } 20000).device
        Assert-Equal $other.Info.name $d.name "$($me.Name): announced name of $($other.Name)"
        Assert-Equal $other.Info.deviceType $d.deviceType "$($me.Name): announced device type of $($other.Name)"
        Assert-Equal $other.Info.address $d.address "$($me.Name): source address of $($other.Name)"
        Assert-Equal $other.Info.port $d.port "$($me.Name): announced port of $($other.Name)"
        Assert-Equal '1.0' $d.version "$($me.Name): announced protocol version of $($other.Name)"
        Assert-Equal $false $d.trusted "$($me.Name): $($other.Name) is not trusted yet"
    }
}

# 验证码配对：I 发起（target 为手动地址或设备列表中的设备），两端显示的验证码一致，接收方 R 接受。
function Test-CodePairing($I, $R, [hashtable]$target, [bool]$force) {
    $req = @{ force = $force; timeoutMs = 60000 } + $target
    $pairId = Send-Request $I 'pair' $req
    $request = Invoke-Peer $R 'waitPairing' @{ state = 'REQUEST' } 20000
    $code = Invoke-Peer $I 'waitPairing' @{ state = 'SHOWING_CODE' } 20000
    Assert-Equal $I.Info.deviceId $request.peerId "$($R.Name): pairing request comes from $($I.Name)"
    Assert-Equal $R.Info.deviceId $code.peerId "$($I.Name): pairing peer is $($R.Name)"
    Assert-True ($code.sas -match '^\d{6}$') "verification code has 6 digits (got '$($code.sas)')"
    Assert-Equal $code.sas $request.sas "verification code shown by $($I.Name) (initiator) vs $($R.Name) (receiver)"
    Invoke-Peer $R 'respondPairing' @{ requestId = [long]$request.requestId; accept = $true } | Out-Null
    $out = Receive-Reply $I $pairId 70000 'pair'
    Assert-Equal 'SUCCESS' $out.result "$($I.Name) pairing result (failure=$($out.failure))"
    $n = Invoke-Peer $R 'waitPairingNotice' @{ role = 'RECEIVER' } 20000
    Assert-Equal 'SUCCESS' $n.result "$($R.Name) pairing notice"
    Assert-Equal $I.Info.deviceId $n.peerId "$($R.Name) pairing notice peer"
    Assert-Trusts $I $R
    Assert-Trusts $R $I
    Wait-Session $I $R $true
    Wait-Session $R $I $true
    Write-Step "verification code $($code.sas) matched"
}

# 解除配对：A 删除 B 并关闭 Session；[checkText] 时 B 之后发来的文字被 A 以 NOT_TRUSTED 拒绝，B 端显示“发送失败”。
function Test-Unpair($A, $B, [string]$dir, [bool]$checkText) {
    $r = Invoke-Peer $A 'unpair' @{ peer = $B.Info.deviceId }
    Assert-Equal 'OK' $r.store "$($A.Name) unpair store result"
    Assert-Equal 0 (Get-Trusted $A $B.Info.deviceId).Count "$($A.Name) no longer trusts $($B.Name)"
    Wait-Session $B $A $false
    Wait-Session $A $B $false
    if (-not $checkText) { return }
    $t = New-TextFile (Join-Path $dir "after-unpair-$($B.Name).txt") 'sent after unpair'
    $sent = Invoke-Peer $B 'sendText' @{ peer = $A.Info.deviceId; file = $t.Path }
    Assert-Equal 'SENT' $sent.result "$($B.Name) sendText after unpair"
    Invoke-Peer $B 'waitText' @{ peer = $A.Info.deviceId; messageId = $sent.messageId; status = 'FAILED' } 30000 | Out-Null
    Assert-Equal 0 (Get-Trusted $A $B.Info.deviceId).Count "$($A.Name) still does not trust $($B.Name)"
}

# 扫码配对：A 显示二维码，B 扫描（文本即二维码内容），不需要确认。
function Test-QrPairing($A, $B) {
    $qr = Invoke-Peer $A 'qrShow' @{} 10000
    Assert-True ($qr.text.Length -gt 0) "QR text is not empty"
    Write-Step "QR payload ($($qr.text.Length) chars): $($qr.text)"
    $out = Invoke-Peer $B 'qrScan' @{ text = $qr.text } 40000
    Assert-Equal 'SUCCESS' $out.result "$($B.Name) QR pairing result (failure=$($out.failure))"
    $n = Invoke-Peer $A 'waitPairingNotice' @{ role = 'QR_DISPLAY' } 20000
    Assert-Equal 'SUCCESS' $n.result "$($A.Name) QR pairing notice"
    Assert-Equal $B.Info.deviceId $n.peerId "$($A.Name) QR pairing notice peer"
    Invoke-Peer $A 'qrHide' | Out-Null
    Assert-Trusts $A $B
    Assert-Trusts $B $A
    $tb = Get-Trusted $B $A.Info.deviceId
    Assert-Equal $A.Info.address $tb[0].lastAddress "$($B.Name): saved address of $($A.Name)"
    Assert-Equal $A.Info.port $tb[0].lastPort "$($B.Name): saved port of $($A.Name)"
    Wait-Session $A $B $true
    Wait-Session $B $A $true
}

# 文字：短文本（多种文字、组合字符、换行、零宽字符）、> 64 KiB 的长文本、恰好 1 MiB 的文本；接收方逐字节比较。
function Test-Texts($S, $R, [string]$dir) {
    $tag = "$($S.Name)->$($R.Name)"
    $texts = @(
        (New-TextFile (Join-Path $dir "short-$($S.Name).txt") (New-ShortText $tag)),
        (New-TextFile (Join-Path $dir "long-$($S.Name).txt") (New-LongText 150000 $tag)),
        (New-TextFile (Join-Path $dir "max-$($S.Name).txt") (New-LongText $MiB $tag))
    )
    $ids = @()
    foreach ($t in $texts) {
        $sent = Invoke-Peer $S 'sendText' @{ peer = $R.Info.deviceId; file = $t.Path }
        Assert-Equal 'SENT' $sent.result "$($S.Name) sendText ($($t.Bytes) bytes)"
        Invoke-Peer $S 'waitText' @{ peer = $R.Info.deviceId; messageId = $sent.messageId; status = 'DELIVERED' } 30000 | Out-Null
        $ids += $sent.messageId
    }
    $got = Invoke-Peer $R 'waitReceivedTexts' @{ peer = $S.Info.deviceId; count = $texts.Count } 30000
    $received = @($got.texts)
    Assert-Equal $texts.Count $received.Count "$($R.Name) received text count"
    for ($i = 0; $i -lt $texts.Count; $i++) {
        Assert-Equal $ids[$i] $received[$i].messageId "message id of text $i"
        Assert-Equal 'RECEIVED' $received[$i].status "status of received text $i"
        Assert-Equal $texts[$i].Bytes $received[$i].bytes "UTF-8 length of text $i"
        Assert-Equal $texts[$i].Sha $received[$i].sha256 "SHA-256 of text $i (as decoded by $($R.Name))"
        $a = [System.IO.File]::ReadAllBytes($texts[$i].Path)
        $b = [System.IO.File]::ReadAllBytes($received[$i].file)
        Assert-Equal (Get-Sha256Hex $a) (Get-Sha256Hex $b) "bytes of text $i written by $($R.Name)"
    }
    # 超过 1 MiB 一个字节：发送前在本机拒绝
    $over = New-TextFile (Join-Path $dir "over-$($S.Name).txt") (New-LongText ($MiB + 1) $tag)
    $sent = Invoke-Peer $S 'sendText' @{ peer = $R.Info.deviceId; file = $over.Path }
    Assert-Equal 'TOO_LONG' $sent.result "$($S.Name) sendText of $($over.Bytes) bytes"
}

function Assert-ReceivedFiles($task, [object[]]$sources) {
    $files = @($task.files)
    Assert-Equal $sources.Count $files.Count 'file count'
    for ($i = 0; $i -lt $sources.Count; $i++) {
        $src = $sources[$i]
        $f = $files[$i]
        Assert-Equal 'COMPLETED' $f.state "state of '$($src.Name)'"
        Assert-Equal $src.Name $f.name "original name of file $i"
        Assert-Equal $src.Name $f.finalName "saved name of '$($src.Name)'"
        Assert-True (Test-Path -LiteralPath $f.fullPath) "saved file exists: $($f.fullPath)"
        Assert-Equal $src.Name (Split-Path -Leaf $f.fullPath) "saved file name on disk"
        Assert-Equal $src.Size (Get-Item -LiteralPath $f.fullPath).Length "size of '$($src.Name)'"
        Assert-Equal $src.Sha (Get-FileSha256 $f.fullPath) "SHA-256 of '$($src.Name)'"
        Assert-Equal $src.Sha $f.sha256 "SHA-256 recorded by the receiving engine for '$($src.Name)'"
        Assert-Equal $src.Size $f.persisted "bytes recorded as written for '$($src.Name)'"
    }
    $total = ($sources | Measure-Object -Property Size -Sum).Sum
    Assert-Equal $total $task.total "receiver task total"
    Assert-Equal $total $task.transferred "receiver task progress at completion"
}

function Assert-SentFiles($task, [object[]]$sources) {
    $files = @($task.files)
    for ($i = 0; $i -lt $sources.Count; $i++) {
        Assert-Equal 'COMPLETED' $files[$i].state "sender state of '$($sources[$i].Name)'"
        if ($null -ne $files[$i].sha256) { Assert-Equal $sources[$i].Sha $files[$i].sha256 "SHA-256 recorded by the sending engine for '$($sources[$i].Name)'" }
    }
}

function Get-TempLeftovers($peer) {
    $tmp = Join-Path $peer.Info.receiveDir '.lantransfer-tmp'
    if (-not (Test-Path $tmp)) { return ,@() }
    return ,@(Get-ChildItem -LiteralPath $tmp -Force -File)
}

function Wait-NoTempFiles($peer) {
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-TempLeftovers $peer).Count -gt 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    $left = Get-TempLeftovers $peer
    Assert-Equal 0 $left.Count "temporary files left in $($peer.Name) receive directory ($(($left | ForEach-Object Name) -join ', '))"
}

function Get-TransferTimeout([long]$bytes) {
    return [int][Math]::Min(1800000, [Math]::Max(60000, $bytes / 2MB * 1000))
}

# 发出 Offer、接收方接受、两端完成；返回 [发送方任务, 接收方任务]。
function Send-Files($S, $R, [object[]]$sources) {
    $total = ($sources | Measure-Object -Property Size -Sum).Sum
    $sent = Invoke-Peer $S 'sendFiles' @{ peer = $R.Info.deviceId; files = @($sources | ForEach-Object { $_.Path }) }
    Assert-Equal 'SENT' $sent.result "$($S.Name) sendFiles (failure=$(Get-Prop $sent 'failure'))"
    $offer = Invoke-Peer $R 'waitOffer' @{} 30000
    Assert-Equal $sent.transferId $offer.task.transferId "offer transfer id"
    $names = @($offer.task.files | ForEach-Object { $_.name })
    Assert-Equal (($sources | ForEach-Object { $_.Name }) -join '|') ($names -join '|') "offered file names"
    Assert-Equal (($sources | ForEach-Object { $_.Size }) -join '|') (@($offer.task.files | ForEach-Object { $_.size }) -join '|') "offered file sizes"
    Invoke-Peer $R 'accept' @{ transferId = $sent.transferId } | Out-Null
    $timeout = Get-TransferTimeout $total
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $rt = Invoke-Peer $R 'waitTask' @{ transferId = $sent.transferId; states = @('COMPLETED') } $timeout
    $st = Invoke-Peer $S 'waitTask' @{ transferId = $sent.transferId; states = @('COMPLETED') } 30000
    $secs = [Math]::Max(0.001, $sw.Elapsed.TotalSeconds)
    Write-Step ("{0} -> {1}: {2:N0} bytes in {3:N1} s ({4:N1} MiB/s)" -f $S.Name, $R.Name, $total, $secs, ($total / $MiB / $secs))
    Assert-SentFiles $st.task $sources
    return @($st.task, $rt.task)
}

function New-SourceFile([string]$path, [long]$size, [int]$seed) {
    if ($size -eq 0) { [System.IO.File]::WriteAllBytes($path, [byte[]]@()) } else { New-RandomFile $path $size $seed }
    return [pscustomobject]@{ Path = $path; Name = (Split-Path -Leaf $path); Size = $size; Sha = Get-FileSha256 $path }
}

# 文件：一个 Offer 中包含空文件、多 MiB 随机文件与非 ASCII 文件名的文件。
function Test-Files($S, $R, [string]$dir) {
    $sub = Join-Path $dir "files-$($S.Name)"
    New-Item -ItemType Directory -Force -Path $sub | Out-Null
    $odd = (U 0x62A5, 0x544A) + ' ' + (U 0x00DC) + 'n' + (U 0x00EF) + 'c' + (U 0x00F8) + 'd' + (U 0x00E9) + ' ' + (U 0x1F600) + " $($S.Kind).txt"
    $oddPath = Join-Path $sub $odd
    [System.IO.File]::WriteAllBytes($oddPath, $Utf8.GetBytes((New-ShortText $odd)))
    $sources = @(
        (New-SourceFile (Join-Path $sub "empty-$($S.Kind).bin") 0 0),
        (New-SourceFile (Join-Path $sub "random-$($S.Kind).bin") $RandomFileBytes 17),
        [pscustomobject]@{ Path = $oddPath; Name = $odd; Size = (Get-Item -LiteralPath $oddPath).Length; Sha = Get-FileSha256 $oddPath }
    )
    $tasks = Send-Files $S $R $sources
    Assert-ReceivedFiles $tasks[1] $sources
    Wait-NoTempFiles $R
}

# 发出 Offer、接收方接受，并等待接收方至少收到 minBytes 字节（发送方限速，传输停在中途）；返回 transferId。
function Start-ThrottledTransfer($S, $R, $src, [long]$minBytes) {
    Invoke-Peer $S 'throttle' @{ bytesPerSec = 4 * $MiB } | Out-Null
    $sent = Invoke-Peer $S 'sendFiles' @{ peer = $R.Info.deviceId; files = @($src.Path) }
    Assert-Equal 'SENT' $sent.result "$($S.Name) sendFiles (failure=$(Get-Prop $sent 'failure'))"
    $offer = Invoke-Peer $R 'waitOffer' @{} 30000
    Assert-Equal $sent.transferId $offer.task.transferId "offer transfer id"
    Invoke-Peer $R 'accept' @{ transferId = $sent.transferId } | Out-Null
    Invoke-Peer $R 'waitProgress' @{ transferId = $sent.transferId; bytes = $minBytes } 30000 | Out-Null
    return $sent.transferId
}

# 发一条文字并检查接收方收到的最后一条与之逐字节一致。
function Test-TextDelivery($S, $R, [string]$path, [string]$text) {
    $t = New-TextFile $path $text
    $before = @((Invoke-Peer $R 'waitReceivedTexts' @{ peer = $S.Info.deviceId; count = 0 }).texts).Count
    $sent = Invoke-Peer $S 'sendText' @{ peer = $R.Info.deviceId; file = $t.Path }
    Assert-Equal 'SENT' $sent.result "$($S.Name) sendText"
    Invoke-Peer $S 'waitText' @{ peer = $R.Info.deviceId; messageId = $sent.messageId; status = 'DELIVERED' } 30000 | Out-Null
    $got = @((Invoke-Peer $R 'waitReceivedTexts' @{ peer = $S.Info.deviceId; count = $before + 1 } 30000).texts)
    Assert-Equal ($before + 1) $got.Count "$($R.Name) received text count"
    $last = $got[$got.Count - 1]
    Assert-Equal $sent.messageId $last.messageId "message id of the last text received by $($R.Name)"
    Assert-Equal $t.Sha $last.sha256 "SHA-256 of the last text received by $($R.Name)"
}

function Assert-NothingSaved($R, $src) {
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $R.Info.receiveDir $src.Name))) "$($R.Name) did not save '$($src.Name)'"
    Wait-NoTempFiles $R
}

# 文件名处理：发送方在 FILE_OFFER 中给出 Windows 上不合法或带路径的名称（Android 上可以存在），接收方按共同的
# 文件名规则（S1 只保留最后一段、S2 替换非法与控制字符、Windows 的 L1 去掉末尾空格与“.”、L3 保留设备名加“_”）保存，
# 文件不会写到接收目录之外。期望值按规则写出，两端引擎的实现必须与之一致。
function Test-SanitizedNames($S, $R, [string]$dir) {
    $k = $S.Kind
    $cases = @(
        @("rep:ort?<1>-$k.txt", "rep_ort__1_-$k.txt"),
        @("..\..\evil-$k.txt", "evil-$k.txt"),
        @("a/b/c-$k.txt", "c-$k.txt"),
        @(("bell" + (U 0x07) + "-$k.txt"), "bell_-$k.txt"),
        @(((U 0x202E) + "fdp-$k.exe"), "_fdp-$k.exe")
    )
    if ($R.Kind -eq 'dotnet') {
        # 只对 Windows 文件名规则成立（JVM 对端按 Android 规则处理，但实际写在 NTFS 上，这些名称不适合测试它）
        $cases += , @('CON.txt', '_CON.txt')
        $cases += , @("trailing-$k. . ", "trailing-$k")
        $cases += , @("nul.tar-$k.gz", "_nul.tar-$k.gz")
    }
    $sub = Join-Path $dir "names-$($S.Kind)"
    New-Item -ItemType Directory -Force -Path $sub | Out-Null
    $sources = @()
    for ($i = 0; $i -lt $cases.Count; $i++) {
        $src = New-SourceFile (Join-Path $sub "name-$i.bin") (100 + $i) (50 + $i)
        $sources += [pscustomobject]@{ Path = $src.Path; Raw = $cases[$i][0]; Expected = $cases[$i][1]; Size = $src.Size; Sha = $src.Sha }
    }
    $sent = Invoke-Peer $S 'sendFiles' @{ peer = $R.Info.deviceId; files = @($sources | ForEach-Object { $_.Path }); names = @($sources | ForEach-Object { $_.Raw }) }
    Assert-Equal 'SENT' $sent.result "$($S.Name) sendFiles"
    $offer = Invoke-Peer $R 'waitOffer' @{} 30000
    Assert-Equal (($sources | ForEach-Object { $_.Raw }) -join '|') ((@($offer.task.files) | ForEach-Object { $_.name }) -join '|') "names in the offer as received by $($R.Name)"
    Invoke-Peer $R 'accept' @{ transferId = $sent.transferId } | Out-Null
    $rt = Invoke-Peer $R 'waitTask' @{ transferId = $sent.transferId; states = @('COMPLETED') } 60000
    Invoke-Peer $S 'waitTask' @{ transferId = $sent.transferId; states = @('COMPLETED') } 30000 | Out-Null
    $files = @($rt.task.files)
    $receiveDir = (Resolve-Path -LiteralPath $R.Info.receiveDir).Path
    for ($i = 0; $i -lt $sources.Count; $i++) {
        $c = $sources[$i]
        $f = $files[$i]
        Assert-Equal $c.Expected $f.finalName "$($R.Name) saved name for raw name '$($c.Raw)'"
        Assert-Equal (Join-Path $receiveDir $c.Expected) $f.fullPath "$($R.Name) saved path for raw name '$($c.Raw)'"
        Assert-Equal $c.Sha (Get-FileSha256 $f.fullPath) "SHA-256 of '$($c.Expected)'"
    }
    $outside = @(Get-ChildItem -LiteralPath (Split-Path $receiveDir -Parent) -Recurse -Filter "evil-$k.txt" -ErrorAction SilentlyContinue | Where-Object { $_.DirectoryName -ne $receiveDir })
    Assert-Equal 0 $outside.Count "files written outside the receive directory"
    Wait-NoTempFiles $R
}

# 拒绝：接收方拒绝 Offer，两端均为 REJECTED。
function Test-Reject($S, $R, [string]$dir) {
    $src = New-SourceFile (Join-Path $dir "reject-$($S.Kind).bin") 4096 31
    $sent = Invoke-Peer $S 'sendFiles' @{ peer = $R.Info.deviceId; files = @($src.Path) }
    Assert-Equal 'SENT' $sent.result "$($S.Name) sendFiles"
    $offer = Invoke-Peer $R 'waitOffer' @{} 30000
    Invoke-Peer $R 'reject' @{ transferId = $offer.task.transferId } | Out-Null
    Invoke-Peer $S 'waitTask' @{ transferId = $sent.transferId; states = @('REJECTED') } 20000 | Out-Null
    Invoke-Peer $R 'waitTask' @{ transferId = $sent.transferId; states = @('REJECTED') } 20000 | Out-Null
    Assert-NothingSaved $R $src
}

# 取消：发送方限速，传输进行中两端互发文字（文字不被文件块阻塞），然后由发送方或接收方取消；
# 取消方为 CANCELLED，对方为 PEER_CANCELLED，接收方不留下文件与临时文件。
function Test-Cancel($S, $R, [string]$dir, [string]$by) {
    $src = New-SourceFile (Join-Path $dir "cancel-by-$by-$($S.Kind).bin") (32 * $MiB) 23
    try {
        $id = Start-ThrottledTransfer $S $R $src (2 * $MiB)
        if ($by -eq 'sender') {
            Test-TextDelivery $S $R (Join-Path $dir "during-$($S.Name).txt") (New-ShortText "during transfer $($S.Name)")
            Test-TextDelivery $R $S (Join-Path $dir "during-$($R.Name).txt") (New-ShortText "during transfer $($R.Name)")
            $canceller = $S; $other = $R
        } else {
            $canceller = $R; $other = $S
        }
        Invoke-Peer $canceller 'cancel' @{ transferId = $id } | Out-Null
        Invoke-Peer $canceller 'waitTask' @{ transferId = $id; states = @('CANCELLED') } 20000 | Out-Null
        $ot = Invoke-Peer $other 'waitTask' @{ transferId = $id; states = @('PEER_CANCELLED') } 20000
        $rt = Invoke-Peer $R 'task' @{ transferId = $id }
        Write-Step "cancelled by $($canceller.Name) after $($rt.task.transferred) of $($src.Size) bytes"
        Assert-True ([long]$rt.task.transferred -lt $src.Size) "transfer was still running when cancelled"
    } finally {
        Invoke-Peer $S 'throttle' @{ bytesPerSec = 0 } | Out-Null
    }
    Assert-NothingSaved $R $src
}

# 待送达的取消（18.9）：传输中断后发送方取消“已中断”的任务；接收方重新连接（发文字时按记录的地址直连）后
# 收到 TRANSFER_CANCEL，任务变为 PEER_CANCELLED 并删除临时文件。
function Test-PendingCancel($S, $R, [string]$dir) {
    $src = New-SourceFile (Join-Path $dir "pending-cancel-$($S.Kind).bin") (16 * $MiB) 37
    try {
        $id = Start-ThrottledTransfer $S $R $src (2 * $MiB)
        Invoke-Peer $R 'dropConnections' | Out-Null
        Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000 | Out-Null
        Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000 | Out-Null
    } finally {
        Invoke-Peer $S 'throttle' @{ bytesPerSec = 0 } | Out-Null
    }
    Wait-Session $S $R $false
    Invoke-Peer $S 'cancel' @{ transferId = $id } | Out-Null
    Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('CANCELLED') } 20000 | Out-Null
    Assert-Equal 'INTERRUPTED' (Invoke-Peer $R 'task' @{ transferId = $id }).task.state "$($R.Name) task before reconnecting"
    Test-TextDelivery $R $S (Join-Path $dir "reconnect-$($R.Name).txt") (New-ShortText "reconnect $($R.Name)")
    Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('PEER_CANCELLED') } 20000 | Out-Null
    Assert-NothingSaved $R $src
}

# 断点续传：发送方限速，接收方在传输中途断开全部连接；两端进入 INTERRUPTED 后由接收方点“继续”，
# 重新建立可信连接（按 B 记录的 A 地址直连），从已落盘位置续传，最终 SHA-256 一致。
function Test-Resume($S, $R, [string]$dir) {
    $src = New-SourceFile (Join-Path $dir "resume-$($S.Kind).bin") (24 * $MiB + 7) 29
    Invoke-Peer $S 'throttle' @{ bytesPerSec = 4 * $MiB } | Out-Null
    try {
        $sent = Invoke-Peer $S 'sendFiles' @{ peer = $R.Info.deviceId; files = @($src.Path) }
        Assert-Equal 'SENT' $sent.result "$($S.Name) sendFiles"
        $id = $sent.transferId
        $offer = Invoke-Peer $R 'waitOffer' @{} 30000
        Invoke-Peer $R 'accept' @{ transferId = $offer.task.transferId } | Out-Null
        Invoke-Peer $R 'waitProgress' @{ transferId = $id; bytes = 8 * $MiB } 30000 | Out-Null
        $d = Invoke-Peer $R 'dropConnections'
        Write-Step "$($R.Name) dropped $($d.closed) connection(s)"
        $ri = Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000
        $si = Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000
        Write-Step "interrupted: receiver persisted $($ri.task.files[0].persisted) bytes ($($ri.task.interrupt)), sender acked $($si.task.files[0].persisted) bytes ($($si.task.interrupt))"
    } finally {
        Invoke-Peer $S 'throttle' @{ bytesPerSec = 0 } | Out-Null
    }
    $persisted = [long]$ri.task.files[0].persisted
    Assert-True ($persisted -gt 0) "receiver kept a partial file before resuming"
    Invoke-Peer $R 'netStats' @{ reset = $true } | Out-Null
    $res = Invoke-Peer $R 'resume' @{ transferId = $id } 20000
    Assert-Equal 'STARTED' $res.result "$($R.Name) resume (failure=$(Get-Prop $res 'failure'))"
    $rt = Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('COMPLETED') } (Get-TransferTimeout $src.Size)
    $st = Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('COMPLETED') } 30000
    Assert-ReceivedFiles $rt.task @($src)
    Assert-SentFiles $st.task @($src)
    $read = [long](Invoke-Peer $R 'netStats').bytesRead
    Write-Step "after resume $($R.Name) read $read bytes for a $($src.Size)-byte file ($persisted already on disk)"
    Assert-True ($read -lt ($src.Size - $persisted + 2 * $MiB)) "resume continued from the partial file instead of starting over (read $read bytes)"
    Wait-NoTempFiles $R
}

# 续传前源文件被修改（17.5）：中断后发送方改写源文件（内容与大小都变化）并由发送方点“继续”
# （按发现得到的地址连接接收方）；续传计划为 RESTART，接收方从头重收，保存的文件与修改后的内容一致。
function Test-ResumeModified($S, $R, [string]$dir) {
    $path = Join-Path $dir "modified-$($S.Kind).bin"
    $old = New-SourceFile $path (12 * $MiB) 41
    try {
        $id = Start-ThrottledTransfer $S $R $old (2 * $MiB)
        Invoke-Peer $R 'dropConnections' | Out-Null
        Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000 | Out-Null
        Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('INTERRUPTED') } 30000 | Out-Null
    } finally {
        Invoke-Peer $S 'throttle' @{ bytesPerSec = 0 } | Out-Null
    }
    Start-Sleep -Milliseconds 50
    $new = New-SourceFile $path (12 * $MiB + 1000) 43
    Assert-True ($new.Sha -ne $old.Sha) "modified source differs"
    $res = Invoke-Peer $S 'resume' @{ transferId = $id } 20000
    Assert-Equal 'STARTED' $res.result "$($S.Name) resume (failure=$(Get-Prop $res 'failure'))"
    $rt = Invoke-Peer $R 'waitTask' @{ transferId = $id; states = @('COMPLETED') } (Get-TransferTimeout $new.Size)
    $st = Invoke-Peer $S 'waitTask' @{ transferId = $id; states = @('COMPLETED') } 30000
    Assert-ReceivedFiles $rt.task @($new)
    Assert-SentFiles $st.task @($new)
    Wait-NoTempFiles $R
}

# 夜间：> 4 GiB 的全零文件（偏移与大小超出 32 位）。
function Test-HugeFile($S, $R, [string]$dir) {
    $path = Join-Path $dir "huge-$($S.Kind).bin"
    New-ZeroFile $path $HugeFileBytes
    $src = [pscustomobject]@{ Path = $path; Name = (Split-Path -Leaf $path); Size = $HugeFileBytes; Sha = Get-FileSha256 $path }
    try {
        $tasks = Send-Files $S $R @($src)
        Assert-ReceivedFiles $tasks[1] @($src)
    } finally {
        Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath $R.Info.receiveDir -Filter 'huge-*' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-Round([string]$aKind, [string]$bKind) {
    $round = "$aKind-first"
    $dir = Join-Path $WorkDir $round
    New-Item -ItemType Directory -Force -Path (Join-Path $dir 'data') | Out-Null
    $data = Join-Path $dir 'data'
    try {
        $A = Start-Peer $aKind '192.168.77.1' "A-$aKind" (Join-Path $dir "peer-a-$aKind")
        $B = Start-Peer $bKind '192.168.77.2' "B-$bKind" (Join-Path $dir "peer-b-$bKind")
        Invoke-Scenario "$round / discovery announcements" { Test-Discovery $A $B }
        Invoke-Scenario "$round / verification-code pairing, manual address ($($B.Name) connects to $($A.Name))" {
            Test-CodePairing $B $A @{ address = $A.Info.address; port = [int]$A.Info.port } $false
        }
        Invoke-Scenario "$round / $($A.Name) unpairs, then text from $($B.Name) rejected as not trusted" { Test-Unpair $A $B $data $true }
        Invoke-Scenario "$round / verification-code pairing, device list ($($A.Name) selects $($B.Name))" {
            Test-CodePairing $A $B @{ device = $B.Info.deviceId } $false
        }
        Invoke-Scenario "$round / $($B.Name) unpairs" { Test-Unpair $B $A $data $false }
        Invoke-Scenario "$round / QR pairing ($($A.Name) shows, $($B.Name) scans)" { Test-QrPairing $A $B }
        Invoke-Scenario "$round / texts $($A.Name) -> $($B.Name)" { Test-Texts $A $B $data }
        Invoke-Scenario "$round / texts $($B.Name) -> $($A.Name)" { Test-Texts $B $A $data }
        Invoke-Scenario "$round / files $($A.Name) -> $($B.Name)" { Test-Files $A $B $data }
        Invoke-Scenario "$round / files $($B.Name) -> $($A.Name)" { Test-Files $B $A $data }
        Invoke-Scenario "$round / file name rules $($A.Name) -> $($B.Name)" { Test-SanitizedNames $A $B $data }
        Invoke-Scenario "$round / file name rules $($B.Name) -> $($A.Name)" { Test-SanitizedNames $B $A $data }
        Invoke-Scenario "$round / receiver rejects $($A.Name) -> $($B.Name)" { Test-Reject $A $B $data }
        Invoke-Scenario "$round / texts during a transfer, sender cancels $($A.Name) -> $($B.Name)" { Test-Cancel $A $B $data 'sender' }
        Invoke-Scenario "$round / receiver cancels $($A.Name) -> $($B.Name)" { Test-Cancel $A $B $data 'receiver' }
        Invoke-Scenario "$round / interrupt and resume $($A.Name) -> $($B.Name)" { Test-Resume $A $B $data }
        Invoke-Scenario "$round / source modified, sender resumes $($A.Name) -> $($B.Name)" { Test-ResumeModified $A $B $data }
        Invoke-Scenario "$round / cancel while interrupted, delivered on reconnect $($A.Name) -> $($B.Name)" { Test-PendingCancel $A $B $data }
        if ($Nightly) {
            Invoke-Scenario "$round / > 4 GiB file $($A.Name) -> $($B.Name)" { Test-HugeFile $A $B $data }
        }
        Invoke-Scenario "$round / shutdown" {
            foreach ($p in @($A, $B)) {
                Invoke-Peer $p 'shutdown' | Out-Null
                Assert-True ($p.Proc.WaitForExit(15000)) "$($p.Name) exited after shutdown"
                Assert-Equal 0 $p.Proc.ExitCode "$($p.Name) exit code"
            }
        }
    } catch {
        Show-PeerLogs
        throw
    } finally {
        Stop-Peers
    }
}

# ---------------------------------------------------------------- 入口

$script:JavaExe = Resolve-Exe $env:JAVA_HOME 'bin/java.exe' 'java'
$script:DotnetExe = Resolve-Exe $env:DOTNET_ROOT 'dotnet.exe' 'dotnet'
if (-not (Test-Path (Join-Path $JvmLib 'peer-cli.jar'))) { throw "JVM peer not built: $JvmLib (run gradlew :tools:peer-cli:installDist)" }
if (-not (Test-Path $DotnetPeer)) { throw ".NET peer not built: $DotnetPeer (run dotnet build tools/LanTransfer.PeerCli -c Release)" }
if (Test-Path $WorkDir) { Remove-Item -LiteralPath $WorkDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
Write-Step "java: $script:JavaExe; dotnet: $script:DotnetExe; work: $WorkDir; nightly: $Nightly; random file: $RandomFileBytes bytes"

$total = [System.Diagnostics.Stopwatch]::StartNew()
$failure = $null
try {
    if ($Direction -ne 'JvmFirst') { Invoke-Round 'dotnet' 'jvm' }
    if ($Direction -ne 'DotnetFirst') { Invoke-Round 'jvm' 'dotnet' }
} catch {
    $failure = $_.Exception.Message
}

Write-Host ''
$script:Results | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
$passed = @($script:Results | Where-Object { $_.Result -eq 'PASS' }).Count
Write-Host ("{0} scenario(s) passed in {1:N1} s" -f $passed, $total.Elapsed.TotalSeconds)
if ($failure) {
    Write-Host "INTEROP FAILURE: $failure"
    exit 1
}
Write-Host 'INTEROP OK'
exit 0
