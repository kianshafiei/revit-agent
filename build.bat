@echo off
cd /d "%~dp0"
set LOG=%~dp0build_log.txt
echo build %date% %time% > "%LOG%"
set DOTNET=dotnet
if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" set DOTNET="%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
%DOTNET% build src\RevitAgent.csproj -c Release -o out >> "%LOG%" 2>&1
if not exist out\RevitAgent.dll (echo BUILD FAILED >> "%LOG%" & exit /b 1)
set ADDINS=%APPDATA%\Autodesk\Revit\Addins\2027
mkdir "%ADDINS%\RevitAgent" 2>nul
copy /y out\RevitAgent.dll "%ADDINS%\RevitAgent\" >> "%LOG%"
copy /y out\*.png "%ADDINS%\RevitAgent\" >> "%LOG%"
copy /y RevitAgent.addin "%ADDINS%\" >> "%LOG%"
echo INSTALLED >> "%LOG%"
