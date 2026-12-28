param([switch]$Test, [switch]$Stage)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
$refs = @(
    'System.dll','System.Core.dll','System.Web.dll','System.Web.Extensions.dll',
    'System.Net.Http.dll','System.Security.dll','System.Drawing.dll','System.Windows.Forms.dll',
    'System.Runtime.dll','System.Runtime.WindowsRuntime.dll','System.Runtime.InteropServices.WindowsRuntime.dll',
    'System.Threading.Tasks.dll','System.Collections.dll','System.Xaml.dll',
    'WPF\WindowsBase.dll','WPF\PresentationFramework.dll','WPF\PresentationCore.dll'
) | ForEach-Object { "/reference:$framework\$_" }
foreach ($ns in 'Foundation','Media','Storage') {
    $refs += "/reference:$env:WINDIR\System32\WinMetadata\Windows.$ns.winmd"
}
$sources = @(Get-ChildItem -LiteralPath src -Filter '*.cs' | ForEach-Object FullName)
$common = @('/nologo','/codepage:65001','/optimize+','/platform:x64','/langversion:5') + $refs
$common += '/resource:src\Window.xaml,Window.xaml'
$common += '/win32manifest:src\Linecast.manifest'
if (!(Test-Path -LiteralPath build)) { New-Item -ItemType Directory -Path build | Out-Null }

function New-LinecastIcon {
    Add-Type -AssemblyName System.Drawing
    $stream = [System.IO.File]::Create((Join-Path $PSScriptRoot 'build\Linecast.ico'))
    $writer = [System.IO.BinaryWriter]::new($stream)
    $pen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(16, 37, 28), 3.2)
    $pen.StartCap = $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $brush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(132, 241, 191))
    $shape = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $shape.AddArc(0,0,22,22,180,90)
    $shape.AddArc(16,0,22,22,270,90)
    $shape.AddArc(16,16,22,22,0,90)
    $shape.AddArc(0,16,22,22,90,90)
    $shape.CloseFigure()
    try {
        $sizes = @(16, 24, 32, 48, 64, 128, 256)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        $images = [System.Collections.Generic.List[byte[]]]::new()
        foreach ($size in $sizes) {
            $bitmap = [System.Drawing.Bitmap]::new($size, $size)
            $g = [System.Drawing.Graphics]::FromImage($bitmap)
            $buffer = [System.IO.MemoryStream]::new()
            try {
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
                $g.ScaleTransform(($size / 38.0), ($size / 38.0))
                $g.FillPath($brush, $shape)
                $heights = @(3,8,11,6,3)
                for ($i = 0; $i -lt 5; $i++) {
                    $x = 9 + 5 * $i
                    $g.DrawLine($pen, $x, (19 - $heights[$i]), $x, (19 + $heights[$i]))
                }
                $bitmap.Save($buffer, [System.Drawing.Imaging.ImageFormat]::Png)
                $bytes = $buffer.ToArray()
                $images.Add($bytes)
                $writer.Write([byte]($size % 256))
                $writer.Write([byte]($size % 256))
                $writer.Write([uint16]0)
                $writer.Write([uint16]1)
                $writer.Write([uint16]32)
                $writer.Write([int]$bytes.Length)
                $writer.Write([int]$offset)
                $offset += $bytes.Length
            } finally { $g.Dispose(); $bitmap.Dispose(); $buffer.Dispose() }
        }
        foreach ($data in $images) { $writer.Write($data) }
    } finally { $brush.Dispose(); $pen.Dispose(); $shape.Dispose(); $writer.Dispose() }
}

New-LinecastIcon
$appResources = @()
if (Test-Path -LiteralPath 'src\DiscordApplication.txt') {
    $appId = (Get-Content -LiteralPath 'src\DiscordApplication.txt' -Raw).Trim()
    if ($appId -notmatch '\A[1-9][0-9]{16,19}\z') { throw 'Invalid Discord Application ID' }
    $appResources += '/resource:src\DiscordApplication.txt,DiscordApplication.txt'
}
$output = if ($Stage) { 'build\Linecast.exe' } else { 'Linecast.exe' }
& $csc @common @appResources /target:winexe /win32icon:build\Linecast.ico "/out:$output" @sources
if ($LASTEXITCODE) { exit $LASTEXITCODE }
if ($Test) {
    # A fixture is embedded only in the test executable, never in the app.
    Set-Content -LiteralPath 'build\TestId.txt' -Value '123456789012345678' -Encoding ASCII
    & $csc @common /resource:build\TestId.txt,DiscordApplication.txt /target:exe /main:Linecast.Tests /out:build\Tests.exe @sources tests\Tests.cs
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    & .\build\Tests.exe
    exit $LASTEXITCODE
}
