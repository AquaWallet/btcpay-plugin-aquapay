# AQUA Pay plugin for BTCPay Server

Take **USDT on Liquid** at BTCPay checkout through [AQUA Pay](https://pay.aqua.net). The buyer
pays from any Liquid wallet, and the money goes straight to the merchant's own AQUA wallet.
Neither BTCPay Server nor AQUA Pay ever holds it.

## Setup

1. In AQUA Pay, link your AQUA wallet, turn **USDT** on for the store, and copy the store's
   **secret key** (`ak_live_…`). A secret key needs AQUA Pay's Business plan.
2. In BTCPay Server, go to Server Settings → Plugins, install **AQUA Pay**, and restart.
3. Open your store → Wallets → **USDT (AQUA Pay)**, paste the secret key, and save. BTCPay
   checks the key with AQUA Pay before saving it.

USDT now shows at checkout as **USDT (Liquid) via AQUA Pay** (payment method id `USDT-AQUAPAY`).

## How it works

- When the buyer picks USDT, the plugin creates an AQUA Pay payment (`POST /api/v1/payments`)
  for the amount still due, in USD. The BTCPay invoice id goes in `reference` and `metadata`.
  The checkout then shows AQUA Pay's Liquid address and USDT QR code (`liquidnetwork:` BIP21).
- The plugin asks AQUA Pay about every open invoice every 10 seconds (`GET /api/v1/payments/:id`):
  - AQUA Pay **accepted** the payment before its first confirmation → the invoice goes to
    *Processing*. If AQUA Pay later withdraws that acceptance, the payment no longer counts.
  - AQUA Pay says **paid** → *Settled*.
- An AQUA Pay payment closes after 10 minutes. About 90 seconds before that, if the invoice is
  still open and unpaid, the plugin swaps in a new one, so the checkout never shows a link that
  is about to close. It keeps watching the old one, and for 25 hours after expired
  invoices, so a late payment is still credited (BTCPay marks it *paid late*).
- **Pricing:** 1 USDT = 1 USD, the same as AQUA Pay. Other currencies convert through BTC with
  the store's exchange (`USDT_X = BTC_X / BTC_USD`), so BTC, SATS and fiat invoices all work.
  This applies when the store uses BTCPay's default rate rules. With a custom rate script, add a
  `USDT_…` rule yourself.
- AQUA Pay asks the buyer for the price less the Liquid network fee it lets the merchant cover
  (about a cent). When AQUA Pay reports the payment paid, the plugin records the full amount.

### "Create the AQUA Pay payment only when the buyer picks USDT" (on by default)

With this on, an invoice paid another way never creates an AQUA Pay payment. If your own front
end reads payment details through the Greenfield API, activate the method first:
`POST /api/v1/stores/{storeId}/invoices/{invoiceId}/payment-methods/USDT-AQUAPAY/activate`.
The response from `GET …/payment-methods` then has `destination` (the Liquid address),
`paymentLink` (the USDT BIP21) and `additionalData.checkoutUrl` (AQUA Pay's own checkout page).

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
(`mock-aquapay.mjs`, which has test routes to accept, pay, withdraw or close a payment):

```
cd devenv
docker compose up -d
./redeploy.sh           # build, install the plugin, restart BTCPay
./e2e.sh                # end-to-end checks
```

BTCPay is at http://127.0.0.1:14143 (dev@example.com / DevPass123!).

## Publishing

Build on [plugin-builder.btcpayserver.org](https://plugin-builder.btcpayserver.org) from this
repository. A built version can be installed right away by any server whose admin enables
pre-release plugins, or uploaded as a `.btcpay` file under Server Settings → Plugins. Being
listed in BTCPay's public plugin store is a separate step that the BTCPay team reviews.

## License

MIT
