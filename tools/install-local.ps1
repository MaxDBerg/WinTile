# Installs release\WinTile.exe for the current user and shows the result.
& "$PSScriptRoot\..\release\WinTile.exe" --install
Start-Sleep 6
"autostart: " + (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name WinTile -ErrorAction SilentlyContinue).WinTile
$u = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\WinTile' -ErrorAction SilentlyContinue
"apps list: $($u.DisplayName) $($u.DisplayVersion)"
"start menu: " + (Test-Path "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\WinTile.lnk")
Get-Process WinTile -ErrorAction SilentlyContinue | ForEach-Object { "running: $($_.Id) $($_.Path)" }
