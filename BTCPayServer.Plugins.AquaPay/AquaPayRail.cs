using System;
using BTCPayServer.Data;
using BTCPayServer.Payments;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>
/// One way a buyer can pay through AQUA Pay, offered in BTCPay as its own payment method.
/// Every rail creates its own AQUA Pay payment with the store's one secret key, and all of
/// them pay the merchant's AQUA wallet.
/// </summary>
public sealed class AquaPayRail
{
    /// <summary>USDT on Liquid.</summary>
    public static readonly AquaPayRail Usdt = new("usdt", "USDT-AQUAPAY", "USDT", 2, "USDT (Liquid) via AQUA Pay", "USDT",
        "imlegacy/liquid-tether.svg", "", Payments.Bitcoin.BitcoinCheckoutModelExtension.CheckoutBodyComponentName,
        IdempotencyPrefix: "btcpay-");

    /// <summary>Bitcoin over Lightning, swapped into the merchant's AQUA wallet by AQUA Pay.</summary>
    public static readonly AquaPayRail Lightning = new("lightning", "BTC-LN-AQUAPAY", "BTC", 8, "Lightning via AQUA Pay", "Lightning",
        "imlegacy/bitcoin-lightning.svg", "⚡", Payments.Lightning.LNCheckoutModelExtension.CheckoutBodyComponentName,
        IdempotencyPrefix: "btcpay-ln-");

    /// <summary>Bitcoin on-chain, straight to the merchant's AQUA Bitcoin account.</summary>
    public static readonly AquaPayRail Bitcoin = new("bitcoin", "BTC-CHAIN-AQUAPAY", "BTC", 8, "Bitcoin via AQUA Pay", "Bitcoin",
        "imlegacy/bitcoin.svg", "", Payments.Bitcoin.BitcoinCheckoutModelExtension.CheckoutBodyComponentName,
        IdempotencyPrefix: "btcpay-btc-");

    public static readonly AquaPayRail[] All = { Usdt, Lightning, Bitcoin };

    private AquaPayRail(string key, string paymentMethodId, string currency, int divisibility, string prettyName,
        string label, string image, string badge, string checkoutBody, string IdempotencyPrefix)
    {
        Key = key;
        PaymentMethodId = new PaymentMethodId(paymentMethodId);
        Currency = currency;
        Divisibility = divisibility;
        PrettyName = prettyName;
        Label = label;
        Image = image;
        Badge = badge;
        CheckoutBody = checkoutBody;
        this.IdempotencyPrefix = IdempotencyPrefix;
    }

    /// <summary>The rail's name in AQUA Pay's <c>methods</c> list.</summary>
    public string Key { get; }
    public PaymentMethodId PaymentMethodId { get; }
    public string Currency { get; }
    public int Divisibility { get; }
    public string PrettyName { get; }
    public string Label { get; }
    public string Image { get; }
    public string Badge { get; }
    public string CheckoutBody { get; }
    public string IdempotencyPrefix { get; }

    /// <summary>AQUA Pay prices in fiat: USDT is 1:1 with USD; BTC goes through the BTC_USD rate.</summary>
    public bool PricedInBtc => Currency == "BTC";

    /// <summary>
    /// BTCPay's own method this rail would duplicate (the store's Lightning node or on-chain
    /// wallet); the rail starts off for a store that already has it.
    /// </summary>
    public PaymentMethodId? NativeEquivalent =>
        this == Lightning ? PaymentTypes.LN.GetPaymentMethodId("BTC") :
        this == Bitcoin ? PaymentTypes.CHAIN.GetPaymentMethodId("BTC") : null;

    public static AquaPayRail? For(PaymentMethodId? id) => Array.Find(All, r => r.PaymentMethodId == id);

    /// <summary>The address, invoice and link the buyer pays, and when they stop working.</summary>
    public (string? Destination, string? Link, string? Amount, string? ExpiresAt) Target(AquaPayPayment p) =>
        Key switch
        {
            "usdt" => (p.LiquidAddress, p.UsdtBip21Uri, p.UsdtAmount, p.ExpiresAt),
            "lightning" => (p.LightningInvoice, p.LightningInvoice is null ? null : "lightning:" + p.LightningInvoice,
                p.AmountSats?.ToString(System.Globalization.CultureInfo.InvariantCulture), p.ExpiresAt),
            _ => (p.BtcAddress, p.BtcBip21Uri,
                p.BtcAmountSat?.ToString(System.Globalization.CultureInfo.InvariantCulture), p.BtcWindowEndsAt)
        };

    /// <summary>AQUA Pay's state, as a BTCPay payment status; null while nothing was received.</summary>
    public PaymentStatus? WantedStatus(AquaPayPayment payment)
    {
        // Paid in full. (A buyer who opened AQUA Pay's own checkout may have paid it another
        // way; the price was paid either way.)
        if (payment.Status == "paid")
            return PaymentStatus.Settled;
        if (payment.Status != "pending")
            return null;
        if (this == Usdt && payment.Acceptance == "accepted")
            return PaymentStatus.Processing;
        // A Bitcoin transaction was seen and is waiting for its confirmations.
        if (this == Bitcoin && payment.BtcStage == "detected")
            return PaymentStatus.Processing;
        return null;
    }

    /// <summary>A payment counted as Processing that no longer is (acceptance withdrawn, transaction gone).</summary>
    public bool Withdrawn(AquaPayPayment payment) =>
        this == Usdt ? payment.Acceptance == "revoked" :
        this == Bitcoin && payment.Status != "paid" && payment.BtcStage != "detected";

    /// <summary>How long after an invoice expires a late payment can still arrive.</summary>
    public TimeSpan LateWindow => this == Bitcoin ? TimeSpan.FromDays(8) : TimeSpan.FromHours(25);
}
