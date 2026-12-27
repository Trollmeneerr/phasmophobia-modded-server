@echo off
rem Builds the ready-made programs (Windows and Linux, no .NET needed to run them) into dist\
cd /d "%~dp0"
for %%r in (win-x64 linux-x64) do (
  dotnet publish server\PhasmoServer.csproj -c Release -r %%r -p:ReadyMade=true -o dist\%%r || exit /b 1
)
