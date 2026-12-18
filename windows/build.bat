@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET SDK was not found.
  echo Install the free .NET 10 SDK from https://dotnet.microsoft.com/download and run this again.
  exit /b 1
)

dotnet publish YTAutoQueue.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -o publish
if errorlevel 1 exit /b 1

echo.
echo Built: %CD%\publish\YTAutoQueue.exe
echo Copy it somewhere permanent (for example %%LOCALAPPDATA%%\YTAutoQueue) and run it.
