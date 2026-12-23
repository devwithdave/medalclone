$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

# Generate a crisp PNG-based .ico file for MedalClone.exe
Add-Type -AssemblyName System.Drawing
$icoPath = Join-Path $PSScriptRoot "src\app.ico"
$bmp = New-Object System.Drawing.Bitmap(64, 64)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

$bgBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(24, 27, 36))
$borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 87, 34), 5.0)
$centerBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 87, 34))

$g.FillEllipse($bgBrush, 4, 4, 56, 56)
$g.DrawEllipse($borderPen, 4, 4, 56, 56)
$g.FillEllipse($centerBrush, 20, 20, 24, 24)
$g.Dispose()

$pngMs = New-Object System.IO.MemoryStream
$bmp.Save($pngMs, [System.Drawing.Imaging.ImageFormat]::Png)
$pngBytes = $pngMs.ToArray()
$bmp.Dispose()

$icoFs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($icoFs)
$bw.Write([UInt16]0) # Reserved
$bw.Write([UInt16]1) # Type: 1 = ICO
$bw.Write([UInt16]1) # Image count: 1
$bw.Write([Byte]64)  # Width
$bw.Write([Byte]64)  # Height
$bw.Write([Byte]0)   # Color count
$bw.Write([Byte]0)   # Reserved
$bw.Write([UInt16]1) # Planes
$bw.Write([UInt16]32)# BitCount
$bw.Write([UInt32]$pngBytes.Length)
$bw.Write([UInt32]22)# Offset (6 + 16)
$bw.Write($pngBytes)
$bw.Close()
$icoFs.Close()

$outExe = Join-Path $PSScriptRoot "MedalClone.exe"
$srcFiles = Get-ChildItem -Path (Join-Path $PSScriptRoot "src") -Filter "*.cs" | Select-Object -ExpandProperty FullName

Write-Host "Compiling MedalClone.exe..." -ForegroundColor Cyan
& $csc /nologo /target:winexe /platform:x64 /optimize+ /win32icon:$icoPath /out:$outExe `
    /r:System.dll `
    /r:System.Core.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    $srcFiles

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$sizeKb = [math]::Round((Get-Item $outExe).Length / 1KB, 1)
Write-Host "Successfully built standalone single executable: $outExe ($sizeKb KB)" -ForegroundColor Green
