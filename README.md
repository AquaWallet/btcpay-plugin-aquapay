# AQUA Pay plugin for BTCPay Server

Take **USDT on Liquid**, **Lightning** and **Bitcoin** at BTCPay checkout through
[AQUA Pay](https://pay.aqua.net). The money goes straight to the merchant's own AQUA wallet;
neither BTCPay Server nor AQUA Pay ever holds it. The merchant needs no Lightning node and no
Bitcoin wallet of their own.

| Method | Payment method id | Buyer pays | Merchant receives |
|---|---|---|---|
| USDT (Liquid) | `USDT-AQUAPAY` | USDT from any Liquid wallet | USDT in AQUA |
| Lightning | `BTC-LN-AQUAPAY` | a Lightning invoice | L-BTC in AQUA (AQUA Pay swaps it, less its fee) |
| Bitcoin | `BTC-CHAIN-AQUAPAY` | on-chain BTC, 20,000 to 10,000,000 sats | BTC in AQUA's Bitcoin account |

## Setup

1. In BTCPay Server, go to Server Settings → Plugins, install **AQUA Pay**, and restart.
2. Open your store → Wallets → **AQUA Pay** and press **Connect AQUA Pay**. On AQUA Pay you sign
   in or sign up, link your AQUA wallet by scanning a QR code with the AQUA app, turn on the
   methods you want, and approve this server. You come straight back to BTCPay, connected.
3. Tick the methods to offer at checkout and save.

The settings page then shows what AQUA Pay has set up ("Connected to <store> · wallet linked ·
USDT on · …") and anything still to do there. **Reconnect** gets a fresh key; **Disconnect**
removes it from BTCPay (revoke it in AQUA Pay under Developer too).

How the connection works: the plugin sends the merchant to `/connect/btcpay` with its callback
URL and a random `state`, kept in an encrypted cookie bound to the store, the user and the
AQUA Pay URL (30 minutes, one use). AQUA Pay sends back a one-time code, never a key; the
BTCPay server swaps it for a secret key directly with AQUA Pay
(`POST /api/v1/connect/btcpay/token`). The status comes from `GET /api/v1/store/status`.
An AQUA Pay without these endpoints still works with a pasted key: open **Advanced: paste a
key**, paste the store's secret key (`ak_live_…`, from AQUA Pay → Developer; it needs the
Business plan), and save. BTCPay checks a key with AQUA Pay before saving it.

USDT is on by default. Lightning and Bitcoin are on by default too, except in a store that
already takes them with BTCPay's own Lightning node or on-chain wallet: there they start off,
so buyers don't see two of each.

## How it works

- When the buyer picks a method, the plugin creates an AQUA Pay payment (`POST /api/v1/payments`)
  for the amount still due, in USD. The BTCPay invoice id goes in `reference` and `metadata`.
  The checkout then shows what AQUA Pay gave: the Liquid address and USDT QR code
  (`liquidnetwork:` BIP21), the Lightning invoice, or, after `POST /payments/:id/bitcoin`, the
  Bitcoin address (`bitcoin:` BIP21). Each method makes its own AQUA Pay payment.
- The plugin asks AQUA Pay about every open invoice every 10 seconds (`GET /api/v1/payments/:id`):
  - AQUA Pay **accepted** the payment before its first confirmation → the invoice goes to
    *Processing*. If AQUA Pay later withdraws that acceptance, the payment no longer counts.
  - A Bitcoin transaction is seen and waiting for its confirmations → *Processing*.
  - AQUA Pay says **paid** → *Settled*.
- An AQUA Pay payment (and its Lightning invoice) closes after 10 minutes; a Bitcoin address
  stays open for 60. About 90 seconds before that, if the invoice is
  still open and unpaid, the plugin swaps in a new one, so the checkout never shows a link that
  is about to close. It keeps watching the old one, and for 25 hours after expired
  invoices (8 days for Bitcoin), so a late payment is still credited (BTCPay marks it *paid late*).
- **Pricing:** 1 USDT = 1 USD, the same as AQUA Pay. Lightning and Bitcoin are priced in BTC by
  the store's exchange, and sent to AQUA Pay in USD at the store's `BTC_USD` rate. For USDT,
  other currencies convert through BTC with the store's exchange (`USDT_X = BTC_X / BTC_USD`), so BTC, SATS and fiat invoices all work.
  This applies when the store uses BTCPay's default rate rules. With a custom rate script, add a
  `USDT_…` rule yourself.
- AQUA Pay works out the amount the buyer sends with its own rate (for USDT, less the Liquid
  network fee it lets the merchant cover, about a cent). When AQUA Pay reports the payment paid,
  the plugin records the full amount BTCPay asked for.

### "Create the AQUA Pay payment only when the buyer picks the method" (on by default)

With this on, an invoice paid another way never creates an AQUA Pay payment. If your own front
end reads payment details through the Greenfield API, activate the method first:
`POST /api/v1/stores/{storeId}/invoices/{invoiceId}/payment-methods/{USDT-AQUAPAY|BTC-LN-AQUAPAY|BTC-CHAIN-AQUAPAY}/activate`.
The response from `GET …/payment-methods` then has `destination` (the address or Lightning
invoice), `paymentLink` (the BIP21 or `lightning:` link) and `additionalData.checkoutUrl`
(AQUA Pay's own checkout page).

## Security

- The secret key is stored in the store's payment method config, like a Lightning connection
  string. The settings page never shows it back, and Greenfield returns it only with
  `includeConfig` to users who can modify the store's settings.
- Only a **server admin** can point a store at anything other than `https://pay.aqua.net`.
  The URL must be https; plain http is accepted only to a loopback host, for local development.
- The plugin makes outgoing requests only to the AQUA Pay URL. It adds no public endpoints.

## Development

```
git submodule update --init --depth 1 btcpayserver
dotnet build BTCPayServer.Plugins.AquaPay
./release.sh            # release/BTCPayServer.Plugins.AquaPay/<version>/*.btcpay
```

`devenv/` runs a local BTCPay Server 2.4.7 with the plugin and a stand-in AQUA Pay
(`mock-aquapay.mjs`, which has test routes to accept, pay or withdraw a payment, see a Bitcoin
transaction, and shorten new payments' window):

```
cd devenv
docker compose up -d
./redeploy.sh           # build, install the plugin, restart BTCPay
./e2e.sh                # end-to-end checks
```

BTCPay is at http://127.0.0.1:14143 (dev@example.com / DevPass123!), and the stand-in AQUA Pay at
http://127.0.0.1:8787. Both run on the host network bound to 127.0.0.1, so a store can also be
pointed (by an admin, under Advanced) at a real AQUA Pay running locally, e.g.
http://127.0.0.1:3998, to try **Connect AQUA Pay** end to end.

## Publishing

Build on [plugin-builder.btcpayserver.org](https://plugin-builder.btcpayserver.org) from this
repository. A built version can be installed right away by any server whose admin enables
pre-release plugins, or uploaded as a `.btcpay` file under Server Settings → Plugins. Being
listed in BTCPay's public plugin store is a separate step that the BTCPay team reviews.

## License

MIT
