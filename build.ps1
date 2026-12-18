# Builds release\WinTile.exe (one self-contained file, runs on any Windows 10/11 x64)
# and release\WinTile-<version>-win-x64.zip for sharing.
#   powershell -ExecutionPolicy Bypass -File build.ps1
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$out = Join-Path $PSScriptRoot 'release'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish WinTile.csproj -c Release -o "$out\bin" --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed" }

Copy-Item "$out\bin\WinTile.exe" "$out\WinTile.exe"
Remove-Item "$out\bin" -Recurse -Force

$version = (Get-Item "$out\WinTile.exe").VersionInfo.ProductVersion -replace '\+.*$', ''
$zip = Join-Path $out "WinTile-$version-win-x64.zip"
Compress-Archive -Path "$out\WinTile.exe", "$PSScriptRoot\README.md" -DestinationPath $zip

# SHA256SUMS.txt in the standard `sha256sum` format: "<hash>  <file>"
$sums = Get-ChildItem "$out\WinTile.exe", $zip | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
[IO.File]::WriteAllText("$out\SHA256SUMS.txt", ($sums -join "`n") + "`n")

$mb = [math]::Round((Get-Item "$out\WinTile.exe").Length / 1MB, 1)
Write-Host ""
Write-Host "WinTile $version  ->  $out\WinTile.exe ($mb MB)"
Write-Host "zip               ->  $zip"
Write-Host "checksums         ->  $out\SHA256SUMS.txt"
$sums | ForEach-Object { Write-Host "  $_" }
