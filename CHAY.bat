@echo off
cd /d "%~dp0"
dotnet publish src\AVOPSEMU.WPF -c Release -o dist || (echo Can .NET 10 SDK & pause & exit /b 1)
start "" dist\AVOPSEMU.WPF.exe
