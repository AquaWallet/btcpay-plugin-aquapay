using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>
/// The store's AQUA Pay settings, kept as the payment method's config in the store.
/// </summary>
public class AquaPayConfig
{
    public const string DefaultApiUrl = "https://pay.aqua.net";

    /// <summary>The AQUA Pay site, without the /api/v1 path.</summary>
    public string ApiUrl { get; set; } = DefaultApiUrl;

    /// <summary>The store's AQUA Pay secret key (ak_live_...). Never shown back in the UI.</summary>
    public string? SecretKey { get; set; }

    /// <summary>
    /// Create the AQUA Pay payment only when the buyer picks USDT (or a client activates it
    /// through the Greenfield API). When false, every invoice creates an AQUA Pay payment up front.
    /// </summary>
    public bool OnlyWhenChosen { get; set; } = true;
}

/// <summary>
/// What an invoice's USDT prompt holds: the AQUA Pay payment it shows now, and any earlier
/// ones (an AQUA Pay payment closes after 10 minutes and is replaced while the invoice is open;
/// a late payment to an earlier one is still credited).
/// </summary>
public class AquaPayPromptDetails
{
    public string PaymentId { get; set; } = "";
    /// <summary>The Liquid address AQUA Pay gave for this payment.</summary>
    public string? Address { get; set; }
    public string? CheckoutUrl { get; set; }
    public string? Bip21 { get; set; }
    /// <summary>What AQUA Pay asks the buyer to send, in USDT.</summary>
    public string? UsdtAmount { get; set; }
    /// <summary>The amount this plugin asked AQUA Pay for, in USD (1 USDT = 1 USD).</summary>
    [JsonConverter(typeof(BTCPayServer.JsonConverters.NumericStringJsonConverter))]
    public decimal RequestedAmount { get; set; }
    /// <summary>When AQUA Pay closes the payment, as AQUA Pay gave it (ISO 8601).</summary>
    public string? ExpiresAt { get; set; }
    public List<AquaPayEarlierPayment> Earlier { get; set; } = new();

    public IEnumerable<AquaPayEarlierPayment> All()
    {
        yield return new AquaPayEarlierPayment { PaymentId = PaymentId, Address = Address, RequestedAmount = RequestedAmount };
        foreach (var e in Earlier)
            yield return e;
    }
}

public class AquaPayEarlierPayment
{
    public string PaymentId { get; set; } = "";
    public string? Address { get; set; }
    [JsonConverter(typeof(BTCPayServer.JsonConverters.NumericStringJsonConverter))]
    public decimal RequestedAmount { get; set; }
}

/// <summary>Stored on each BTCPay payment this plugin records.</summary>
public class AquaPayPaymentData
{
    public string PaymentId { get; set; } = "";
    public string? Status { get; set; }
    public string? Acceptance { get; set; }
    public string? AcceptedTxid { get; set; }
    public string? UsdtAmount { get; set; }
}

/// <summary>The fields of an AQUA Pay payment object this plugin reads.</summary>
public class AquaPayPayment
{
    [JsonProperty("payment_id")] public string PaymentId { get; set; } = "";
    [JsonProperty("status")] public string Status { get; set; } = "";
    [JsonProperty("methods")] public string[] Methods { get; set; } = Array.Empty<string>();
    [JsonProperty("liquid_address")] public string? LiquidAddress { get; set; }
    [JsonProperty("usdt_amount")] public string? UsdtAmount { get; set; }
    [JsonProperty("usdt_bip21_uri")] public string? UsdtBip21Uri { get; set; }
    [JsonProperty("checkout_url")] public string? CheckoutUrl { get; set; }
    [JsonProperty("expires_at")] public string? ExpiresAt { get; set; }
    [JsonProperty("settled_asset")] public string? SettledAsset { get; set; }
    [JsonProperty("acceptance")] public string? Acceptance { get; set; }
    [JsonProperty("accepted_txid")] public string? AcceptedTxid { get; set; }
    [JsonProperty("accepted_asset")] public string? AcceptedAsset { get; set; }
}
