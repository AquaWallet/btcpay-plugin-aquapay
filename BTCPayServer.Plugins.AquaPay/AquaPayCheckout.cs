#nullable enable
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>The QR/payment link: AQUA Pay's USDT BIP21 (liquidnetwork:...?amount=...&amp;assetid=...).</summary>
public class AquaPayPaymentLinkExtension : IPaymentLinkExtension
{
    private readonly AquaPayPaymentMethodHandler _handler;

    public AquaPayPaymentLinkExtension(AquaPayPaymentMethodHandler handler)
    {
        _handler = handler;
    }

    public PaymentMethodId PaymentMethodId => AquaPayPlugin.PaymentMethodId;

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        if (prompt.Details is not { Type: JTokenType.Object } details)
            return null;
        return _handler.ParsePaymentPromptDetails(details).Bip21;
    }
}

/// <summary>
/// Shows the USDT prompt in BTCPay's checkout with the standard address/QR body.
/// </summary>
public class AquaPayCheckoutModelExtension : ICheckoutModelExtension
{
    private readonly AquaPayPaymentLinkExtension _link;

    public AquaPayCheckoutModelExtension(AquaPayPaymentLinkExtension link)
    {
        _link = link;
    }

    public PaymentMethodId PaymentMethodId => AquaPayPlugin.PaymentMethodId;
    public string Image => "imlegacy/liquid-tether.svg";
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context is not { Handler: AquaPayPaymentMethodHandler })
            return;
        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        context.Model.ShowRecommendedFee = false;
        var link = _link.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrl = link;
        context.Model.InvoiceBitcoinUrlQR = link;
    }
}
