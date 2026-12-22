#!/usr/bin/env bash
# Rebuild the plugin package, install it into the local BTCPay, clear any "disabled after a
# crash" state, and restart BTCPay (and the mock, which shares its network).
set -euo pipefail
cd "$(dirname "$0")"
PATH="$HOME/.dotnet:$PATH" ../release.sh
V=$(ls ../release/BTCPayServer.Plugins.AquaPay | sort -V | tail -1)
docker compose exec -T btcpay sh -c 'rm -f /plugins/commands /plugins/disabled /plugins/plugin-failures.json; rm -rf /plugins/BTCPayServer.Plugins.AquaPay/*' || true
mkdir -p plugins/BTCPayServer.Plugins.AquaPay
unzip -q -o "../release/BTCPayServer.Plugins.AquaPay/$V/BTCPayServer.Plugins.AquaPay.btcpay" -d plugins/BTCPayServer.Plugins.AquaPay
cp "../release/BTCPayServer.Plugins.AquaPay/$V/BTCPayServer.Plugins.AquaPay.btcpay.json" plugins/BTCPayServer.Plugins.AquaPay/BTCPayServer.Plugins.AquaPay.json
docker compose restart btcpay mock-aquapay
for i in $(seq 1 60); do curl -sf -o /dev/null http://127.0.0.1:14143/api/v1/health && break; sleep 2; done
docker compose logs btcpay --since 2m 2>&1 | grep -E "Running plugin|Skipping disabled|crashed" || true
