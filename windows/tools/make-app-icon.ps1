# 生成 Windows 应用图标 LanTransfer.ico（RC-15）：蓝色圆角方块与白色双向箭头，与托盘图标、Android 启动图标一致。
# 用法（在仓库根目录）：powershell -NoProfile -File windows/tools/make-app-icon.ps1
# 输出 windows/src/LanTransfer.App/Assets/LanTransfer.ico，含 16、20、24、32、40、48、64、128、256 像素，每个尺寸是一张 PNG。
param(
    [string]$OutFile = (Join-Path $PSScriptRoot '..\src\LanTransfer.App\Assets\LanTransfer.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        # 按 32 像素的设计坐标缩放（与 App.xaml.cs 中的托盘图标相同）
        $k = $size / 32.0
        $g.ScaleTransform([single]$k, [single]$k)

        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $r = 8
        $path.AddArc(1, 1, $r * 2, $r * 2, 180, 90)
        $path.AddArc(31 - $r * 2, 1, $r * 2, $r * 2, 270, 90)
        $path.AddArc(31 - $r * 2, 31 - $r * 2, $r * 2, $r * 2, 0, 90)
        $path.AddArc(1, 31 - $r * 2, $r * 2, $r * 2, 90, 90)
        $path.CloseFigure()
        $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF(1, 1)), (New-Object System.Drawing.PointF(31, 31)),
            [System.Drawing.Color]::FromArgb(59, 130, 246), [System.Drawing.Color]::FromArgb(29, 78, 216))
        $g.FillPath($bg, $path)

        # 小尺寸下线条略粗，保持可辨认
        $width = if ($size -le 24) { 3.0 } else { 2.4 }
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [single]$width)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        $g.DrawLine($pen, 9, 13, 23, 13)
        $g.DrawLines($pen, [System.Drawing.Point[]]@((New-Object System.Drawing.Point(19, 9)), (New-Object System.Drawing.Point(23, 13)), (New-Object System.Drawing.Point(19, 17))))
        $g.DrawLine($pen, 23, 20, 9, 20)
        $g.DrawLines($pen, [System.Drawing.Point[]]@((New-Object System.Drawing.Point(13, 16)), (New-Object System.Drawing.Point(9, 20)), (New-Object System.Drawing.Point(13, 24))))
        $pen.Dispose(); $bg.Dispose(); $path.Dispose()
    }
    finally {
        $g.Dispose()
    }

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) { , (New-IconPng $s) }

# ICO 容器：ICONDIR（6 字节）+ 每个尺寸一条 ICONDIRENTRY（16 字节）+ PNG 数据
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $data = $images[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$data.Length); $w.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $images) { $w.Write($data) }
$w.Flush()

$dir = Split-Path -Parent $OutFile
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
[System.IO.File]::WriteAllBytes((Resolve-Path -LiteralPath $dir).Path + '\' + (Split-Path -Leaf $OutFile), $out.ToArray())
Write-Host "wrote $OutFile ($($out.Length) bytes)"
