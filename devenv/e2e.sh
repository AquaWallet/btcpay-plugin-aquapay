#!/usr/bin/env bash
# End-to-end check against the local BTCPay (docker compose up -d, then ./redeploy.sh) and the
# stand-in AQUA Pay. Creates an admin and a store on first run, then checks:
#   config validation · lazy activation · 0-conf accepted → Processing · paid → Settled ·
#   AQUA Pay payment about to close → renewed · late payment to the closed one → Settled ·
#   acceptance withdrawn → back to New · BTC / SATS / JPY invoices priced ·
#   Lightning: link, paid → Settled, renewed by expiry, BTC invoice priced ·
#   Bitcoin: link, transaction seen → Processing, paid → Settled, too small → not offered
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
pm() { j "$B/api/v1/stores/$STORE/invoices/$1/payment-methods" | jq -c --arg m "${2:-USDT-AQUAPAY}" '.[] | select(.paymentMethodId==$m)'; }
status() { j "$B/api/v1/stores/$STORE/invoices/$1" | jq -r .status; }
activate() { j -X POST "$B/api/v1/stores/$STORE/invoices/$1/payment-methods/${2:-USDT-AQUAPAY}/activate" -o /dev/null -w '%{http_code}'; }
invoice() { j -d "{\"amount\":\"$1\",\"currency\":\"$2\"}" "$B/api/v1/stores/$STORE/invoices" | jq -r .id; }
wait_status() { for _ in $(seq 1 15); do [ "$(status "$1")" = "$2" ] && return 0; sleep 2; done; return 1; }

STORE=$(j -d '{"name":"e2e '"$(date +%s)"'","defaultCurrency":"USD"}' $B/api/v1/stores | jq -r .id)
ok "store $STORE"

r=$(j -X PUT -d '{"enabled":true,"config":{"apiUrl":"http://evil.example","secretKey":"nope"}}' $B/api/v1/stores/$STORE/payment-methods/USDT-AQUAPAY)
echo "$r" | grep -q "must be https" && echo "$r" | grep -q "ak_live_" || fail "bad config accepted: $r"
ok "bad URL and key refused"
j -X PUT -d '{"enabled":true,"config":{"apiUrl":"http://127.0.0.1:8787","secretKey":"ak_live_testkey000000000000","onlyWhenChosen":true}}' \
  $B/api/v1/stores/$STORE/payment-methods/USDT-AQUAPAY | jq -e '.enabled == true' >/dev/null || fail "config not saved"
for m in BTC-LN-AQUAPAY BTC-CHAIN-AQUAPAY; do
  j -X PUT -d '{"enabled":true,"config":{"apiUrl":"http://127.0.0.1:8787","secretKey":"ak_live_testkey000000000000","onlyWhenChosen":true}}' \
    $B/api/v1/stores/$STORE/payment-methods/$m | jq -e '.enabled == true' >/dev/null || fail "$m config not saved"
done
j "$B/api/v1/stores/$STORE/payment-methods" | grep -q ak_live_ && fail "key returned without includeConfig"
ok "config saved (USDT, Lightning, Bitcoin), key not returned"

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

# Lightning
LN=BTC-LN-AQUAPAY
I=$(invoice 30 USD)
[ "$(pm $I $LN | jq -r .activated)" = false ] || fail "Lightning created before the buyer chose it"
[ "$(activate $I $LN)" = 200 ] || fail "activate Lightning"
pm $I $LN | jq -r .paymentLink | grep -q '^lightning:lnbc' || fail "no Lightning link: $(pm $I $LN)"
P=$(pm $I $LN | jq -r .additionalData.paymentId)
[ "$(pm $I | jq -r .activated)" = false ] || fail "activating Lightning also activated USDT"
ok "Lightning activated: $P, $(pm $I $LN | jq -r .amount) BTC"
curl -s -X POST $M/_mock/$P/pay >/dev/null; wait_status $I Settled || fail "Lightning paid did not settle"
ok "Lightning paid → Settled"
curl -s -X POST $M/_mock/ttl/100 >/dev/null
I=$(invoice 12 USD); activate $I $LN >/dev/null; P1=$(pm $I $LN | jq -r .additionalData.paymentId)
curl -s -X POST $M/_mock/ttl/600 >/dev/null
for _ in $(seq 1 15); do P2=$(pm $I $LN | jq -r .additionalData.paymentId); [ "$P2" != "$P1" ] && break; sleep 2; done
[ "$P2" != "$P1" ] || fail "Lightning invoice not renewed before it closed"
ok "Lightning renewed before it closed ($P1 → $P2)"
I=$(invoice 0.0005 BTC); [ "$(activate $I $LN)" = 200 ] || fail "BTC invoice could not price Lightning"
[ "$(pm $I $LN | jq -r .amount)" = "0.0005" ] || fail "BTC invoice Lightning amount $(pm $I $LN | jq -r .amount)"
ok "0.0005 BTC invoice → $(pm $I $LN | jq -r .amount) BTC over Lightning"

# Bitcoin on-chain
OC=BTC-CHAIN-AQUAPAY
I=$(invoice 40 USD); [ "$(activate $I $OC)" = 200 ] || fail "activate Bitcoin"
pm $I $OC | jq -r .paymentLink | grep -q '^bitcoin:bc1q' || fail "no Bitcoin link: $(pm $I $OC)"
P=$(pm $I $OC | jq -r .additionalData.paymentId)
ok "Bitcoin activated: $P, $(pm $I $OC | jq -r .destination)"
curl -s -X POST $M/_mock/$P/detect >/dev/null; wait_status $I Processing || fail "seen transaction did not give Processing"
ok "Bitcoin transaction seen → Processing"
curl -s -X POST $M/_mock/$P/pay >/dev/null; wait_status $I Settled || fail "Bitcoin paid did not settle"
ok "Bitcoin confirmed → Settled"
I=$(invoice 5 USD); activate $I $OC >/dev/null
[ "$(pm $I $OC | jq -r .activated)" != true ] || fail "Bitcoin offered below AQUA Pay's minimum"
ok "Bitcoin below 20,000 sats → not offered"
echo "all passed"
