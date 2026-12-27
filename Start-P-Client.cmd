@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
if exist "bin\Content.Client\Content.Client.dll" if exist "RobustToolbox\bin\Client\Robust.Client.dll" goto run
git submodule update --init --recursive || goto failed
dotnet build Content.Client\Content.Client.csproj -c Release -m:3 -p:RobustILLink=false || goto failed
:run
dotnet "RobustToolbox\bin\Client\Robust.Client.dll" --self-contained --connect --connect-address 127.0.0.1:12142 %*
if errorlevel 1 goto failed
popd
exit /b 0
:failed
echo Failed to start the SS14 client. See the messages above.
popd
if not defined SS14_P_NONINTERACTIVE pause
exit /b 1
