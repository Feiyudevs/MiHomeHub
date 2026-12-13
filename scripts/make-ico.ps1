# 生成 Windows 图标：Assets/logo.ico 与 Assets/logo-256.png
#
# 源图用 macOS 母版 Assets/logo-macos-1024.png（1024 画布、图形 824x824 居中、四周留 100px 透明边）。
# 裁掉留白后按 Windows 规范满画布渲染，每一档尺寸都独立从 1024 母版降采样，
# 不靠小图逐级放大——资源管理器的「大图标」(96px)、「超大图标」(256px)、
# 125%/150% 缩放 (20px/40px) 都要有对应档位，缺档就会被系统拉伸发虚。
#
# 用法：
#   .\scripts\make-ico.ps1
#   .\scripts\make-ico.ps1 -Ico .\Assets\logo.ico -Png256 .\Assets\logo-256.png
param(
    [string]$Input = "",
    [string]$Ico = "",
    [string]$Png256 = "",
    [int]$CropX = 100,
    [int]$CropY = 100,
    [int]$CropSize = 824,
    # png = 所有档位都用 PNG 帧（Windows 10/11 全尺寸支持，Avalonia 也能直接解）；
    # mix = 64px 及以下改经典 DIB 帧，兼容极老的第三方取图工具。
    [ValidateSet("png", "mix")][string]$FrameFormat = "png"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
if (-not $Input) { $Input = Join-Path $root "Assets\logo-macos-1024.png" }
if (-not $Ico) { $Ico = Join-Path $root "Assets\logo.ico" }
if (-not $Png256) { $Png256 = Join-Path $root "Assets\logo-256.png" }

# 标准档位：16/24/32/48 老视图，20/40 是 125%/150% DPI，64 中图标，72/96 大图标，
# 128 系统缩放，144 是 150% 下的大图标，192 是 200% 超大图标，256 是超大图标（也是 ICO 上限）。
$sizes = @(16, 20, 24, 32, 40, 48, 64, 72, 96, 128, 144, 192, 256)

function Resolve-OutPath([string]$p) {
    if ([System.IO.Path]::IsPathRooted($p)) { return $p }
    return (Join-Path $root $p)
}
$Ico = Resolve-OutPath $Ico
$Png256 = Resolve-OutPath $Png256

function New-EncoderGraphics([System.Drawing.Bitmap]$bmp) {
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    return $g
}

function Resize-Bitmap([System.Drawing.Bitmap]$src, [int]$size) {
    # 先按倍数折半，再落到目标尺寸：一次性大比例压缩容易把细边压糊。
    $cur = $src
    $owns = $false
    while (($cur.Width / 2) -ge $size -and $cur.Width -ge $size * 2) {
        $half = [Math]::Max($size, [int][Math]::Floor($cur.Width / 2))
        $tmp = New-Object System.Drawing.Bitmap($half, $half, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = New-EncoderGraphics $tmp
        $g.DrawImage($cur, (New-Object System.Drawing.Rectangle(0, 0, $half, $half)))
        $g.Dispose()
        if ($owns) { $cur.Dispose() }
        $cur = $tmp
        $owns = $true
    }
    $dst = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g2 = New-EncoderGraphics $dst
    $g2.DrawImage($cur, (New-Object System.Drawing.Rectangle(0, 0, $size, $size)))
    $g2.Dispose()
    if ($owns) { $cur.Dispose() }
    return $dst
}

# ICO 里的 DIB 帧：BITMAPINFOHEADER(40) + 自下而上 BGRA + 1bpp AND 掩码（Alpha 通道生效，掩码全 0）
function Get-DibFrame([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width
    $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $bw.Write([uint32]40)              # biSize
    $bw.Write([int32]$w)               # biWidth
    $bw.Write([int32]($h * 2))         # biHeight（XOR + AND）
    $bw.Write([uint16]1)               # biPlanes
    $bw.Write([uint16]32)              # biBitCount
    $bw.Write([uint32]0)               # biCompression = BI_RGB
    $bw.Write([uint32]($w * $h * 4))   # biSizeImage
    $bw.Write([int32]0); $bw.Write([int32]0)
    $bw.Write([uint32]0); $bw.Write([uint32]0)
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $stride = $data.Stride
        $row = New-Object byte[] $stride
        for ($y = $h - 1; $y -ge 0; $y--) {
            [System.Runtime.InteropServices.Marshal]::Copy([IntPtr]($data.Scan0.ToInt64() + $y * $stride), $row, 0, $stride)
            $bw.Write($row, 0, $w * 4)
        }
    } finally {
        $bmp.UnlockBits($data)
    }
    $maskStride = [int]([Math]::Floor(($w + 31) / 32) * 4)
    $mask = New-Object byte[] ($maskStride * $h)
    $bw.Write($mask, 0, $mask.Length)
    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose(); $ms.Dispose()
    return $bytes
}

function Get-PngFrame([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return $bytes
}

$master = [System.Drawing.Bitmap]::FromFile((Resolve-Path -LiteralPath $Input))
$crop = New-Object System.Drawing.Bitmap($CropSize, $CropSize, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = New-EncoderGraphics $crop
$g.DrawImage($master, (New-Object System.Drawing.Rectangle(0, 0, $CropSize, $CropSize)), (New-Object System.Drawing.Rectangle($CropX, $CropY, $CropSize, $CropSize)), [System.Drawing.GraphicsUnit]::Pixel)
$g.Dispose()
$master.Dispose()

$frames = @()
$rendered = @{}
foreach ($s in $sizes) {
    $bmp = Resize-Bitmap $crop $s
    $rendered[$s] = $bmp
    # 96 及以上用 PNG 帧（体积小、质量无损）
    if ($FrameFormat -eq "mix" -and $s -le 64) { $frames += ,@($s, (Get-DibFrame $bmp)) }
    else { $frames += ,@($s, (Get-PngFrame $bmp)) }
}
$crop.Dispose()

$icoMs = New-Object System.IO.MemoryStream
$icoBw = New-Object System.IO.BinaryWriter($icoMs)
$icoBw.Write([uint16]0)
$icoBw.Write([uint16]1)
$icoBw.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $s = [int]$f[0]
    $bytes = [byte[]]$f[1]
    $icoBw.Write([byte]$(if ($s -ge 256) { 0 } else { $s }))
    $icoBw.Write([byte]$(if ($s -ge 256) { 0 } else { $s }))
    $icoBw.Write([byte]0)
    $icoBw.Write([byte]0)
    $icoBw.Write([uint16]1)
    $icoBw.Write([uint16]32)
    $icoBw.Write([uint32]$bytes.Length)
    $icoBw.Write([uint32]$offset)
    $offset += $bytes.Length
}
foreach ($f in $frames) { $icoBw.Write([byte[]]$f[1]) }
$icoBw.Flush()
[System.IO.File]::WriteAllBytes($Ico, $icoMs.ToArray())
$icoBw.Dispose(); $icoMs.Dispose()

# Windows 版 256 PNG：满画布，供安装界面、关于页与窗口图标兜底用
$icon256 = $rendered[256]
$icon256.Save($Png256, [System.Drawing.Imaging.ImageFormat]::Png)
foreach ($k in $rendered.Keys) { $rendered[$k].Dispose() }

$icoLen = (Get-Item -LiteralPath $Ico).Length
$pngLen = (Get-Item -LiteralPath $Png256).Length
"logo.ico  $icoLen bytes  ($($sizes -join '/'))"
"logo-256  $pngLen bytes"
