# Regenerate startup-only decorative assets from the existing canonical renderer.
# The runtime keeps the original renderer as a fallback. No new artwork is created.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path $root '.scratchpad/botanical-startup-art-bake'
New-Item -ItemType Directory -Force $work | Out-Null
$project = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWindowsForms>true</UseWindowsForms>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
'@
$source = Get-Content -LiteralPath (Join-Path $root 'BotanicalArt.cs') -Raw
$start = $source.IndexOf('    private static Bitmap CreateGrain()', [StringComparison]::Ordinal)
$end = $source.LastIndexOf('}')
if ($start -lt 0 -or $end -le $start) { throw 'Canonical renderer changed; review the generator.' }
$methods = $source.Substring($start, $end - $start)
$methods = $methods.Replace('private static Bitmap CreateGrain()', 'public static Bitmap CreateGrain()').Replace('private static Bitmap CreateLandscape(bool dark)', 'public static Bitmap CreateLandscape(bool dark)')
$header = @'
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
UiKit.Root = args[0];
string destination = args[1];
Directory.CreateDirectory(destination);
using (var grain = Renderer.CreateGrain()) grain.Save(Path.Combine(destination, "grain-baked.png"), ImageFormat.Png);
using (var light = Renderer.CreateLandscape(false)) light.Save(Path.Combine(destination, "footer-light-baked.png"), ImageFormat.Png);
using (var dark = Renderer.CreateLandscape(true)) dark.Save(Path.Combine(destination, "footer-dark-baked.png"), ImageFormat.Png);
static class UiKit
{
    internal static string Root = "";
    internal static Image? LoadImage(string name)
    {
        string path = Path.Combine(Root, "Assets", name);
        if (!File.Exists(path)) return null;
        using var image = Image.FromFile(path);
        return new Bitmap(image);
    }
}
static class Renderer
{
'@
[IO.File]::WriteAllText((Join-Path $work 'Bake.csproj'), $project)
[IO.File]::WriteAllText((Join-Path $work 'Program.cs'), $header + [Environment]::NewLine + $methods + '}')
$output = Join-Path $work 'output'
dotnet run --project (Join-Path $work 'Bake.csproj') -c Release -- $root $output
if ($LASTEXITCODE -ne 0) { throw 'Artwork generation failed.' }
foreach ($name in @('grain-baked.png','footer-light-baked.png','footer-dark-baked.png')) {
    $file = Get-Item -LiteralPath (Join-Path $output $name)
    if ($file.Length -le 0) { throw "Missing generated asset $name" }
}
foreach ($name in @('grain-baked.png','footer-light-baked.png','footer-dark-baked.png')) {
    Copy-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $root "Assets/Botanical/$name") -Force
}
Write-Output 'Startup art regenerated. Run native preview and startup qualification before release.'
