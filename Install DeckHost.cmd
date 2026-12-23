@echo off
rem Double-click to build DeckHost and install it for this Windows account (no admin needed).
rem Run it again after pulling new code to update the installed copy. Your pairing, allowlist
rem and deck.json live in %LOCALAPPDATA%\DeckHost and are not touched.
setlocal
cd /d "%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\DeckHost"
title DeckHost installer

where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET SDK is not installed. Install it with:  winget install Microsoft.DotNet.SDK.10
  pause
  exit /b 1
)

tasklist /fi "imagename eq DeckHost.exe" 2>nul | find /i "DeckHost.exe" >nul
if not errorlevel 1 (
  echo DeckHost is running. Right-click its tray icon, choose Exit, then run this again.
  echo If you started it with "dotnet run", press Ctrl+C in that window instead.
  pause
  exit /b 1
)

echo Building DeckHost into %DEST% ...
dotnet publish src\DeckHost -c Release -o "%DEST%" --nologo -v quiet
if errorlevel 1 (
  echo.
  echo The build failed. Nothing was changed in the installed copy's shortcuts.
  pause
  exit /b 1
)

echo Creating shortcuts ...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$exe = Join-Path $env:DEST 'DeckHost.exe';" ^
  "$shell = New-Object -ComObject WScript.Shell;" ^
  "foreach ($dir in [Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs')) {" ^
  "  $link = $shell.CreateShortcut((Join-Path $dir 'DeckHost.lnk'));" ^
  "  $link.TargetPath = $exe; $link.WorkingDirectory = $env:DEST; $link.IconLocation = $exe + ',0';" ^
  "  $link.Description = 'Tablet Stream Deck'; $link.Save() }" ^
  "$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run';" ^
  "if ((Get-ItemProperty $run -ErrorAction SilentlyContinue).DeckHost) { Set-ItemProperty $run DeckHost ('\"' + $exe + '\"'); 'Start with Windows now points at the installed copy.' }"

echo Starting DeckHost ...
start "" "%DEST%\DeckHost.exe"
echo.
echo Done. Next time, double-click DeckHost on the Desktop or in the Start menu.
timeout /t 6 >nul
