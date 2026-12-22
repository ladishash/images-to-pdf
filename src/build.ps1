$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Split-Path -Parent $here
Add-Type -AssemblyName System.Drawing

# --- generate icon (PNG-in-ICO) ---
$bmp = New-Object System.Drawing.Bitmap 256,256
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.Clear([System.Drawing.Color]::Transparent)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,214,48,49))), 40,16,176,224)
$g.FillRectangle([System.Drawing.Brushes]::White, 56,32,144,192)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,100,181,246))), 72,56,112,80)
$g.FillPolygon((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,67,160,71))), @(
  (New-Object System.Drawing.Point 72,136),(New-Object System.Drawing.Point 108,92),(New-Object System.Drawing.Point 136,120),(New-Object System.Drawing.Point 156,100),(New-Object System.Drawing.Point 184,136)))
$f = New-Object System.Drawing.Font 'Segoe UI',34,([System.Drawing.FontStyle]::Bold)
$g.DrawString('PDF',$f,(New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,214,48,49))),66,156)
$g.Dispose()
$ms = New-Object System.IO.MemoryStream
$bmp.Save($ms,[System.Drawing.Imaging.ImageFormat]::Png)
$png = $ms.ToArray()
$ico = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ico
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)
$w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0)
$w.Write([uint16]1); $w.Write([uint16]32)
$w.Write([uint32]$png.Length); $w.Write([uint32]22)
$w.Write($png); $w.Flush()
[System.IO.File]::WriteAllBytes("$here\app.ico", $ico.ToArray())

# --- compile ---
$winmd = "$env:WINDIR\System32\WinMetadata"   # part of Windows: its PDF renderer draws the page previews
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /optimize+ /out:"$out\ImagesToPdf.exe" /win32icon:"$here\app.ico" `
  /lib:"$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF" /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
  /r:System.Runtime.dll /r:System.Runtime.InteropServices.WindowsRuntime.dll /r:System.Runtime.WindowsRuntime.dll /r:"$winmd\Windows.Data.winmd" /r:"$winmd\Windows.Foundation.winmd" /r:"$winmd\Windows.Storage.winmd" `
  "$here\ImagesToPdf.cs" "$here\PdfImport.cs"
if ($LASTEXITCODE -ne 0) { throw "Compile failed" }
Write-Host "Built $out\ImagesToPdf.exe"
