using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>
/// One AQUA Pay rail (USDT, Lightning or Bitcoin). Each activated prompt is one AQUA Pay
/// payment, created with the store's secret key for the amount still due; the buyer pays the
/// address, invoice and amount AQUA Pay gives, and <see cref="AquaPayListener"/> records the
/// payment once AQUA Pay reports it.
/// </summary>
public class AquaPayPaymentMethodHandler : IPaymentMethodHandler
{
    private static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(20);
    private readonly AquaPayClient _client;

    public AquaPayPaymentMethodHandler(AquaPayRail rail, AquaPayClient client)
    {
        Rail = rail;
        _client = client;
    }

    public AquaPayRail Rail { get; }
    public PaymentMethodId PaymentMethodId => Rail.PaymentMethodId;
    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = Rail.Currency;
        // AQUA Pay prices USDT in whole cents, Bitcoin in sats.
        context.Prompt.Divisibility = Rail.Divisibility;
        context.Prompt.PaymentMethodFee = 0m;
        // AQUA Pay takes amounts in fiat: a BTC amount is sent as USD.
        if (Rail.PricedInBtc)
            context.RequiredRates.Add(new BTCPayServer.Rating.CurrencyPair("BTC", "USD"));

        // A new invoice (no prompt yet): wait until the buyer picks this method, so an invoice
        // paid another way never creates an AQUA Pay payment. Activation goes through
        // InvoiceActivator, where the invoice already has the inactive prompt.
        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        if (config.OnlyWhenChosen && context.InvoiceEntity.GetPaymentPrompt(PaymentMethodId) is null)
            context.Prompt.Inactive = true;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        if (string.IsNullOrEmpty(config.SecretKey))
            throw new PaymentMethodUnavailableException("No AQUA Pay secret key is set for this store");

        var invoice = context.InvoiceEntity;
        if (invoice.Type == BTCPayServer.Client.Models.InvoiceType.TopUp)
            throw new PaymentMethodUnavailableException("AQUA Pay needs a fixed amount; top-up invoices are not supported");

        var due = context.Prompt.Calculate().Due;
        if (due <= 0m)
            throw new PaymentMethodUnavailableException("Nothing is due");

        // On a renewal the invoice still holds the previous prompt: keep its payments, so a
        // late payment to one of them is still credited.
        AquaPayPromptDetails? previous = null;
        if (invoice.GetPaymentPrompt(PaymentMethodId) is { Details: { Type: JTokenType.Object } oldDetails })
            previous = ParsePaymentPromptDetails(oldDetails);
        var earlier = previous?.All().Where(p => !string.IsNullOrEmpty(p.PaymentId)).ToList() ?? new();

        decimal amountUsd = due;
        if (Rail.PricedInBtc)
        {
            if (!invoice.TryGetRate(new BTCPayServer.Rating.CurrencyPair("BTC", "USD"), out var btcUsd) || btcUsd <= 0m)
                throw new PaymentMethodUnavailableException("No BTC_USD rate to price the AQUA Pay payment");
            amountUsd = due * btcUsd;
        }
        amountUsd = Math.Round(amountUsd, 2, MidpointRounding.AwayFromZero);
        if (amountUsd < 0.01m)
            throw new PaymentMethodUnavailableException("The amount due is below one cent");

        var metadata = new JObject
        {
            ["btcpay_invoice_id"] = invoice.Id,
            ["btcpay_store_id"] = invoice.StoreId
        };
        if (!string.IsNullOrEmpty(invoice.Metadata.OrderId))
            metadata["btcpay_order_id"] = invoice.Metadata.OrderId;

        // Same key for a retry of the same activation, a new one for each renewal.
        var idempotencyKey = $"{Rail.IdempotencyPrefix}{invoice.Id}-{earlier.Count}";

        AquaPayPayment payment;
        using (var cts = new CancellationTokenSource(CreateTimeout))
        {
            try
            {
                payment = await _client.CreatePayment(config, amountUsd, invoice.Id, invoice.Metadata.ItemDesc,
                    metadata, idempotencyKey, cts.Token);
                if (Rail == AquaPayRail.Bitcoin)
                {
                    // AQUA Pay gives a payment a Bitcoin address only when it will be shown.
                    var btc = await _client.AllocateBitcoin(config, payment.PaymentId, cts.Token);
                    payment.BtcAddress = btc.BtcAddress;
                    payment.BtcBip21Uri = btc.BtcBip21Uri;
                    payment.BtcAmountSat = btc.BtcAmountSat;
                    payment.BtcWindowEndsAt = btc.BtcWindowEndsAt;
                }
            }
            catch (AquaPayException ex) when (Rail == AquaPayRail.Bitcoin && ex.Code is "bitcoin_not_available")
            {
                throw new PaymentMethodUnavailableException(
                    "AQUA Pay offers no Bitcoin for this payment. Bitcoin needs the store's AQUA wallet linked with its " +
                    "Bitcoin account, and an amount between 20,000 and 10,000,000 sats");
            }
            catch (AquaPayException ex)
            {
                throw new PaymentMethodUnavailableException(ex.Message);
            }
            catch (OperationCanceledException)
            {
                throw new PaymentMethodUnavailableException("AQUA Pay did not answer in time");
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                throw new PaymentMethodUnavailableException($"AQUA Pay could not be reached ({ex.Message})");
            }
        }

        var (destination, link, amount, expiresAt) = Rail.Target(payment);
        if (string.IsNullOrEmpty(destination) || string.IsNullOrEmpty(link) ||
            (Rail != AquaPayRail.Bitcoin && !payment.Methods.Contains(Rail.Key)))
        {
            throw new PaymentMethodUnavailableException(Rail == AquaPayRail.Usdt
                ? "AQUA Pay offered no USDT for this payment. Turn USDT on for the store in AQUA Pay, " +
                  "or the amount is above AQUA Pay's USDT maximum"
                : $"AQUA Pay offered no {Rail.Label} for this payment");
        }

        var details = new AquaPayPromptDetails
        {
            PaymentId = payment.PaymentId,
            Address = destination,
            CheckoutUrl = payment.CheckoutUrl,
            Bip21 = link,
            UsdtAmount = Rail == AquaPayRail.Usdt ? amount : null,
            AmountSats = Rail == AquaPayRail.Usdt ? null : amount,
            RequestedAmount = due,
            ExpiresAt = expiresAt,
            Earlier = earlier
        };
        context.Prompt.Destination = destination;
        context.Prompt.Details = JObject.FromObject(details, Serializer);
        context.TrackedDestinations.Add(destination);
        context.AdditionalSearchTerms.Add(payment.PaymentId);
        context.Logs.Write($"AQUA Pay payment {payment.PaymentId}: {amount} {(Rail == AquaPayRail.Usdt ? "USDT" : "sats")} by {Rail.Label}",
            InvoiceEventData.EventSeverity.Info);
    }

    public AquaPayConfig ParsePaymentMethodConfig(JToken config)
        => config.ToObject<AquaPayConfig>(Serializer) ?? throw new FormatException($"Invalid {nameof(AquaPayConfig)}");

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    public async Task ValidatePaymentMethodConfig(PaymentMethodConfigValidationContext validationContext)
    {
        AquaPayConfig? config = null;
        try
        {
            config = ParsePaymentMethodConfig(validationContext.Config);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
        }
        if (config is null)
        {
            validationContext.ModelState.AddModelError(nameof(validationContext.Config), "Invalid AQUA Pay config");
            return;
        }
        if (!AquaPayClient.IsAllowedApiUrl(config.ApiUrl, out _))
            validationContext.ModelState.AddModelError(nameof(AquaPayConfig.ApiUrl), "The AQUA Pay URL must be https");
        if (string.IsNullOrWhiteSpace(config.SecretKey) || !config.SecretKey.StartsWith("ak_live_", StringComparison.Ordinal))
            validationContext.ModelState.AddModelError(nameof(AquaPayConfig.SecretKey), "An AQUA Pay secret key (ak_live_...) is required");

        // The server calls this URL, so on a shared server only an admin may point it anywhere
        // but AQUA Pay (otherwise a store owner could aim the server at its own network).
        AquaPayConfig? previous = null;
        if (validationContext.PreviousConfig is { Type: JTokenType.Object } prev)
        {
            try { previous = ParsePaymentMethodConfig(prev); }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        if (!IsDefaultUrl(config.ApiUrl) && config.ApiUrl != previous?.ApiUrl)
        {
            var admin = await validationContext.AuthorizationService.AuthorizeAsync(validationContext.User, null,
                new BTCPayServer.Security.PolicyRequirement(BTCPayServer.Client.Policies.CanModifyServerSettings));
            if (!admin.Succeeded)
                validationContext.SetMissingPermission(BTCPayServer.Client.Policies.CanModifyServerSettings,
                    "Only a server admin can change the AQUA Pay URL");
        }
    }

    public static bool IsDefaultUrl(string? url)
        => string.Equals(url?.TrimEnd('/'), AquaPayConfig.DefaultApiUrl, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Never throws: BTCPay calls this while rendering invoices, and an exception there disables
    /// the plugin. Details it cannot read come back empty (no payment to show or watch).
    /// </summary>
    public AquaPayPromptDetails ParsePaymentPromptDetails(JToken details)
    {
        try
        {
            return details.ToObject<AquaPayPromptDetails>(Serializer) ?? new AquaPayPromptDetails();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return new AquaPayPromptDetails();
        }
    }

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    public AquaPayPaymentData ParsePaymentDetails(JToken details)
    {
        try
        {
            return details.ToObject<AquaPayPaymentData>(Serializer) ?? new AquaPayPaymentData();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return new AquaPayPaymentData();
        }
    }

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);
}
