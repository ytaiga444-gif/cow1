# Build distributable zip files of COW1 into .\dist
#
#   powershell -ExecutionPolicy Bypass -File .\publish.ps1 [-Runtime win-x64]
#
# Output (VERSION comes from <Version> in src/Cow.App/Cow.App.csproj):
#   dist\cow1-VERSION-RUNTIME-standalone.zip  .NET runtime included (no .NET install needed)
#   dist\cow1-VERSION-RUNTIME-dotnet10.zip    needs the .NET 10 Desktop Runtime
#
# Each zip holds one folder: cow1.exe, settings.json, sites\, templates\, LICENSE.txt
param(
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$proj = Join-Path $root "src\Cow.App\Cow.App.csproj"
$dist = Join-Path $root "dist"

[xml]$xml = Get-Content -LiteralPath $proj -Encoding UTF8
$version = ($xml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw "<Version> not found in $proj" }

$work = Join-Path $dist "work"
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
New-Item -ItemType Directory -Force -Path $work | Out-Null

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$variants = @(
    @{ Suffix = "standalone"; SelfContained = "true"  },
    @{ Suffix = "dotnet10";   SelfContained = "false" }
)

foreach ($v in $variants) {
    $name = "cow1-$version-$Runtime-$($v.Suffix)"
    $out  = Join-Path $work $name
    Write-Host "== $name" -ForegroundColor Cyan

    & dotnet publish $proj -c Release -r $Runtime -o $out --nologo `
        "-p:SelfContained=$($v.SelfContained)" `
        "-p:PublishSingleFile=true" `
        "-p:IncludeNativeLibrariesForSelfExtract=true" `
        "-p:DebugType=none" `
        "-p:SatelliteResourceLanguages=ja"
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $name" }

    $zip = Join-Path $dist "$name.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    # Entries go under a single folder named $name. Written one by one so the
    # separator is '/' (ZipFile.CreateFromDirectory on PowerShell 5.1 writes '\').
    $archive = [System.IO.Compression.ZipFile]::Open($zip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem -LiteralPath $out -Recurse -File) {
            $rel = $f.FullName.Substring($out.Length).TrimStart('\').Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, $f.FullName, "$name/$rel", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $archive.Dispose() }
    $mb = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
    Write-Host "   -> $zip ($mb MB)" -ForegroundColor Green
}

Remove-Item -LiteralPath $work -Recurse -Force
Write-Host "Done." -ForegroundColor Cyan
