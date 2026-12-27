# Windows標準のC#コンパイラで MagnetSnap.exe を作る。SDKは不要
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
$ico = Join-Path $src 'app.ico'

if (-not (Test-Path $ico)) {
    # 磁石の絵を描き、PNG形式の32x32アイコンとして保存する
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object Drawing.Bitmap 32, 32
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $red = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(225, 45, 55)), 8
    $tip = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(205, 212, 220))
    $g.DrawArc($red, 6, 7, 20, 20, 0, 180)
    $g.DrawLine($red, 6, 9, 6, 18)
    $g.DrawLine($red, 26, 9, 26, 18)
    $g.FillRectangle($tip, 2, 2, 8, 7)
    $g.FillRectangle($tip, 22, 2, 8, 7)
    $g.Dispose()
    $png = New-Object IO.MemoryStream
    $bmp.Save($png, [Drawing.Imaging.ImageFormat]::Png)
    $w = New-Object IO.BinaryWriter ([IO.File]::Create($ico))
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)
    $w.Write([byte]32); $w.Write([byte]32); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$png.Length); $w.Write([uint32]22)
    $w.Write($png.ToArray()); $w.Close()
}

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /warn:4 `
    "/out:$(Join-Path $PSScriptRoot 'MagnetSnap.exe')" "/win32icon:$ico" "/win32manifest:$(Join-Path $src 'app.manifest')" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll "$src\*.cs"
if ($LASTEXITCODE -ne 0) { throw "csc failed: $LASTEXITCODE" }
