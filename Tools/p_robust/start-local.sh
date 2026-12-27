#!/bin/sh
set -eu
cd "$(dirname "$0")"
export P_DECK_RUST="${P_DECK_RUST:-on}"
exec dotnet Robust.Server.dll --config-file "$PWD/p-robust.local.toml" "$@"
