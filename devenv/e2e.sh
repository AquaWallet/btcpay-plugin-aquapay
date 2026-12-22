#!/usr/bin/env bash
# End-to-end check against the local BTCPay (docker compose up -d, then ./redeploy.sh) and the
# stand-in AQUA Pay. Creates an admin and a store on first run, then checks:
#   config validation · lazy activation · 0-conf accepted → Processing · paid → Settled ·
#   AQUA Pay payment about to close → renewed · late payment to the closed one → Settled ·
#   acceptance withdrawn → back to New · BTC / SATS / JPY invoices priced
set -euo pipefail
cd "$(dirname "$0")"
B=http://127.0.0.1:14143 M=http://127.0.0.1:18787
EMAIL=dev@example.com PASS='DevPass123!' KEYFILE=.apikey
fail() { echo "FAIL: $*"; exit 1; }
ok() { echo "ok   $*"; }

if [ ! -s "$KEYFILE" ]; then
  curl -s -o /dev/null -H 'Content-Type: application/json' -d "{\"email\":\"$EMAIL\",\"password\":\"$PASS\",\"isAdministrator\":true}" $B/api/v1/users || true
  curl -s -u "$EMAIL:$PASS" -H 'Content-Type: application/json' -d '{"label":"e2e","permissions":["unrestricted"]}' $B/api/v1/api-keys | jq -r .apiKey > "$KEYFILE"
  chmod 600 "$KEYFILE"
fi
j() { curl -s -H "Authorization: token $(cat "$KEYFILE")" -H 'Content-Type: application/json' "$@"; }
pm() { j "$B/api/v1/stores/$STORE/invoices/$1/payment-methods" | jq -c '.[] | select(.paymentMethodId=="USDT-AQUAPAY")'; }
status() { j "$B/api/v1/stores/$STORE/invoices/$1" | jq -r .status; }
activate() { j -X POST "$B/api/v1/stores/$STORE/invoices/$1/payment-methods/USDT-AQUAPAY/activate" -o /dev/null -w '%{http_code}'; }
invoice() { j -d "{\"amount\":\"$1\",\"currency\":\"$2\"}" "$B/api/v1/stores/$STORE/invoices" | jq -r .id; }
wait_status() { for _ in $(seq 1 15); do [ "$(status "$1")" = "$2" ] && return 0; sleep 2; done; return 1; }

STORE=$(j -d '{"name":"e2e '"$(date +%s)"'","defaultCurrency":"USD"}' $B/api/v1/stores | jq -r .id)
ok "store $STORE"

r=$(j -X PUT -d '{"enabled":true,"config":{"apiUrl":"http://evil.example","secretKey":"nope"}}' $B/api/v1/stores/$STORE/payment-methods/USDT-AQUAPAY)
echo "$r" | grep -q "must be https" && echo "$r" | grep -q "ak_live_" || fail "bad config accepted: $r"
ok "bad URL and key refused"
j -X PUT -d '{"enabled":true,"config":{"apiUrl":"http://127.0.0.1:8787","secretKey":"ak_live_testkey000000000000","onlyWhenChosen":true}}' \
  $B/api/v1/stores/$STORE/payment-methods/USDT-AQUAPAY | jq -e '.enabled == true' >/dev/null || fail "config not saved"
j "$B/api/v1/stores/$STORE/payment-methods" | grep -q ak_live_ && fail "key returned without includeConfig"
ok "config saved, key not returned"

# Lazy activation, accepted, paid
I=$(invoice 10 USD)
[ "$(pm $I | jq -r .activated)" = false ] || fail "USDT created before the buyer chose it"
[ "$(activate $I)" = 200 ] || fail "activate"
P=$(pm $I | jq -r .additionalData.paymentId); [ "$(pm $I | jq -r .destination)" != null ] || fail "no destination"
pm $I | jq -r .paymentLink | grep -q '^liquidnetwork:' || fail "no BIP21 link"
ok "activated on request: $P"
curl -s -X POST $M/_mock/$P/accept >/dev/null; wait_status $I Processing || fail "accept did not give Processing"
ok "0-conf accepted → Processing"
curl -s -X POST $M/_mock/$P/pay >/dev/null; wait_status $I Settled || fail "paid did not settle"
ok "paid → Settled"

# Closing and renewal, then a late payment to the first one
# AQUA Pay keeps "pending" after the window closes; the plugin must go by expires_at.
curl -s -X POST $M/_mock/ttl/100 >/dev/null
I=$(invoice 25.50 USD); activate $I >/dev/null; P1=$(pm $I | jq -r .additionalData.paymentId)
curl -s -X POST $M/_mock/ttl/600 >/dev/null
for _ in $(seq 1 15); do P2=$(pm $I | jq -r .additionalData.paymentId); [ "$P2" != "$P1" ] && break; sleep 2; done
[ "$P2" != "$P1" ] || fail "closed AQUA Pay payment not renewed"
pm $I | jq -e --arg p "$P1" '.additionalData.earlier | map(.paymentId) | index($p) != null' >/dev/null || fail "earlier payment not kept"
ok "closed payment renewed ($P1 → $P2)"
A1=$(curl -s $M/_mock/payments | jq -r --arg p "$P1" '.[] | select(.payment_id==$p) | .liquid_address')
curl -s -X POST $M/_mock/$P1/pay >/dev/null; wait_status $I Settled || fail "late payment not credited"
[ "$(pm $I | jq -r '.payments[0].destination')" = "$A1" ] || fail "late payment recorded under the wrong address"
ok "late payment to the closed one → Settled, at its own address"

# Acceptance withdrawn
I=$(invoice 5 USD); activate $I >/dev/null; P=$(pm $I | jq -r .additionalData.paymentId)
curl -s -X POST $M/_mock/$P/accept >/dev/null; wait_status $I Processing || fail "accept"
curl -s -X POST $M/_mock/$P/revoke >/dev/null; wait_status $I New || fail "revoked acceptance still counted"
ok "acceptance withdrawn → New"

# Pricing in other currencies
for c in "0.0001 BTC" "10000 SATS" "1500 JPY"; do
  set -- $c; I=$(invoice "$1" "$2")
  [ "$(activate $I)" = 200 ] || fail "$2 invoice could not price USDT"
  ok "$1 $2 → $(pm $I | jq -r .amount) USDT"
done
echo "all passed"
