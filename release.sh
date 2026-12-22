#!/usr/bin/env bash
# Builds the plugin package (release/<name>/<version>/<name>.btcpay) the same way
# plugin-builder.btcpayserver.org does.
set -euo pipefail
cd "$(dirname "$0")"
rm -rf publish
dotnet publish BTCPayServer.Plugins.AquaPay -c Release -o ./publish
dotnet run --project btcpayserver/BTCPayServer.PluginPacker -- ./publish BTCPayServer.Plugins.AquaPay ./release
