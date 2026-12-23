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
    /// Create the AQUA Pay payment only when the buyer picks this method (or a client activates it
    /// through the Greenfield API). When false, every invoice creates an AQUA Pay payment up front.
    /// </summary>
    public bool OnlyWhenChosen { get; set; } = true;
}

/// <summary>
/// What an invoice's AQUA Pay prompt holds: the AQUA Pay payment it shows now, and any earlier
/// ones (an AQUA Pay payment closes after 10 minutes and is replaced while the invoice is open;
/// a late payment to an earlier one is still credited).
/// </summary>
public class AquaPayPromptDetails
{
    public string PaymentId { get; set; } = "";
    /// <summary>Where the buyer pays: the Liquid or Bitcoin address, or the Lightning invoice.</summary>
    public string? Address { get; set; }
    public string? CheckoutUrl { get; set; }
    public string? Bip21 { get; set; }
    /// <summary>What AQUA Pay asks the buyer to send, in USDT.</summary>
    public string? UsdtAmount { get; set; }
    /// <summary>What AQUA Pay asks the buyer to send, in sats (Lightning and Bitcoin).</summary>
    public string? AmountSats { get; set; }
    /// <summary>
    /// The amount due this payment covers, in the prompt's currency (USDT, or BTC); recorded
    /// as the payment once AQUA Pay says it is paid.
    /// </summary>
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
    public string? Txid { get; set; }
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
    [JsonProperty("lightning_invoice")] public string? LightningInvoice { get; set; }
    [JsonProperty("amount_sats")] public long? AmountSats { get; set; }
    [JsonProperty("btc_address")] public string? BtcAddress { get; set; }
    [JsonProperty("btc_bip21_uri")] public string? BtcBip21Uri { get; set; }
    [JsonProperty("btc_amount_sat")] public long? BtcAmountSat { get; set; }
    [JsonProperty("btc_window_ends_at")] public string? BtcWindowEndsAt { get; set; }
    [JsonProperty("btc_stage")] public string? BtcStage { get; set; }
    [JsonProperty("btc_txid")] public string? BtcTxid { get; set; }
}

/// <summary>The answer to POST /payments/:id/bitcoin.</summary>
public class AquaPayBitcoinAllocation
{
    [JsonProperty("btc_address")] public string? BtcAddress { get; set; }
    [JsonProperty("btc_bip21_uri")] public string? BtcBip21Uri { get; set; }
    [JsonProperty("btc_amount_sat")] public long? BtcAmountSat { get; set; }
    [JsonProperty("btc_window_ends_at")] public string? BtcWindowEndsAt { get; set; }
}

/// <summary>GET /api/v1/store/status: what the store has set up in AQUA Pay.</summary>
public class AquaPayStoreStatus
{
    [JsonProperty("store_name")] public string? StoreName { get; set; }
    [JsonProperty("wallet_connected")] public bool WalletConnected { get; set; }
    [JsonProperty("methods")] public AquaPayStoreMethods Methods { get; set; } = new();
    [JsonProperty("plan")] public string? Plan { get; set; }
    [JsonProperty("rest_api_allowed")] public bool? RestApiAllowed { get; set; }
}

public class AquaPayStoreMethods
{
    [JsonProperty("usdt")] public bool Usdt { get; set; }
    [JsonProperty("lightning")] public bool Lightning { get; set; }
    [JsonProperty("liquid")] public bool Liquid { get; set; }
    [JsonProperty("bitcoin")] public bool Bitcoin { get; set; }
}

/// <summary>POST /api/v1/connect/btcpay/token: the key a connect code was swapped for.</summary>
public class AquaPayConnectToken
{
    [JsonProperty("secret_key")] public string? SecretKey { get; set; }
    [JsonProperty("store_name")] public string? StoreName { get; set; }
}
