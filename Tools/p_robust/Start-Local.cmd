@echo off
setlocal
pushd "%~dp0" || exit /b 1
if not defined P_DECK_RUST set "P_DECK_RUST=on"
dotnet Robust.Server.dll --config-file "%CD%\p-robust.local.toml" %*
set "code=%ERRORLEVEL%"
popd
exit /b %code%
