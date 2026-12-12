# Probe-only build asset preparation. Canonical PNGs remain the source of truth.
# Raw premultiplied BGRA DIBs are generated under obj, never committed.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$dest = Join-Path $PSScriptRoot 'obj/NativeArt'
New-Item -ItemType Directory -Force $dest | Out-Null
foreach ($name in @('butterfly','header','grain-baked','footer-light-baked','footer-dark-baked')) {
    $source = [Drawing.Image]::FromFile((Join-Path $root "Assets/Botanical/$name.png"))
    try {
        $bitmap = [Drawing.Bitmap]::new($source.Width, $source.Height, [Drawing.Imaging.PixelFormat]::Format32bppPArgb)
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
                $graphics.DrawImage($source, [Drawing.Rectangle]::new(0,0,$bitmap.Width,$bitmap.Height))
            } finally { $graphics.Dispose() }
            $data = $bitmap.LockBits([Drawing.Rectangle]::new(0,0,$bitmap.Width,$bitmap.Height),
                [Drawing.Imaging.ImageLockMode]::ReadOnly,[Drawing.Imaging.PixelFormat]::Format32bppPArgb)
            try {
                $stride = $bitmap.Width * 4
                $bytes = New-Object byte[] ($stride * $bitmap.Height)
                for ($y=0; $y -lt $bitmap.Height; $y++) {
                    $ptr = [IntPtr]::Add($data.Scan0, $y * $data.Stride)
                    [Runtime.InteropServices.Marshal]::Copy($ptr, $bytes, $y * $stride, $stride)
                }
                $file = [IO.File]::Create((Join-Path $dest "$name.dib"))
                try {
                    $writer = [IO.BinaryWriter]::new($file)
                    try { $writer.Write([int]$bitmap.Width); $writer.Write([int]$bitmap.Height); $writer.Write($bytes) }
                    finally { $writer.Dispose() }
                } finally { $file.Dispose() }
            } finally { $bitmap.UnlockBits($data) }
        } finally { $bitmap.Dispose() }
    } finally { $source.Dispose() }
}
Get-ChildItem -LiteralPath $dest -Filter '*.dib' | Select-Object Name,Length
