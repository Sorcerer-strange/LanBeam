$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null

$icoPath = Join-Path $dist 'lanbeam.ico'
$exePath = Join-Path $dist 'LanBeam.exe'
$nativeDir = Join-Path $root 'src\native'
$uiDir = Join-Path $root 'src\ui'

# Generate clean 64x64 PNG-in-ICO icon
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 64, 64
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

$bgBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 37, 99, 235))
$g.FillEllipse($bgBrush, 2, 2, 60, 60)

$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 4.5
$pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$g.DrawLine($pen, 16, 25, 45, 25)
$g.DrawLine($pen, 37, 17, 45, 25)
$g.DrawLine($pen, 37, 33, 45, 25)
$g.DrawLine($pen, 48, 41, 19, 41)
$g.DrawLine($pen, 27, 33, 19, 41)
$g.DrawLine($pen, 27, 49, 19, 41)

$pen.Dispose()
$bgBrush.Dispose()
$g.Dispose()

$pngStream = New-Object System.IO.MemoryStream
$bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
$pngBytes = $pngStream.ToArray()
$bmp.Dispose()
$pngStream.Dispose()

$fs = [System.IO.File]::Open($icoPath, [System.IO.FileMode]::Create)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]1)
$bw.Write([byte]64)
$bw.Write([byte]64)
$bw.Write([byte]0)
$bw.Write([byte]0)
$bw.Write([uint16]1)
$bw.Write([uint16]32)
$bw.Write([uint32]$pngBytes.Length)
$bw.Write([uint32]22)
$bw.Write($pngBytes)
$bw.Close()
$fs.Close()

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
  throw "C# compiler not found at $csc"
}

$csFiles = @(
  (Join-Path $nativeDir 'Models.cs'),
  (Join-Path $nativeDir 'NetworkDiscovery.cs'),
  (Join-Path $nativeDir 'TransferEngine.cs'),
  (Join-Path $nativeDir 'ControlHttpServer.cs'),
  (Join-Path $nativeDir 'Program.cs')
)

$resArgs = @(
  "/resource:$(Join-Path $uiDir 'index.html'),index.html",
  "/resource:$(Join-Path $uiDir 'styles.css'),styles.css",
  "/resource:$(Join-Path $uiDir 'app.js'),app.js",
  "/resource:$(Join-Path $uiDir 'guest.html'),guest.html"
)

$refs = @(
  '/r:System.dll',
  '/r:System.Core.dll',
  '/r:System.Drawing.dll',
  '/r:System.Windows.Forms.dll',
  '/r:System.Web.Extensions.dll'
)

& $csc /nologo /target:winexe /optimize+ "/win32icon:$icoPath" "/out:$exePath" @refs @resArgs @csFiles
if ($LASTEXITCODE -ne 0) {
  throw "csc.exe failed with exit code $LASTEXITCODE"
}

Write-Output "Built $exePath"
Get-Item $exePath | Select-Object FullName, Length | Format-List
