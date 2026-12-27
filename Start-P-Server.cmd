@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
if not exist "p-robust.local.toml" (
    echo Missing local configuration. Server stopped.
    goto failed
)
if not exist "bin\Content.Server\Content.Server.dll" goto build
if not exist "bin\Content.Server\BepuPhysics.dll" goto build
goto run
:build
git submodule update --init --recursive || goto failed
dotnet build Content.Server\Content.Server.csproj -c Release -m:3 -p:RobustILLink=false || goto failed
:run
if not defined P_DECK_RUST if exist "bin\Content.Server\p_deck_sections.dll" set "P_DECK_RUST=on"
dotnet "bin\Content.Server\Content.Server.dll" --config-file "%CD%\p-robust.local.toml" %*
if errorlevel 1 goto failed
popd
exit /b 0
:failed
echo Failed to start or run the SS14 server. See the messages above.
popd
if not defined SS14_P_NONINTERACTIVE pause
exit /b 1
