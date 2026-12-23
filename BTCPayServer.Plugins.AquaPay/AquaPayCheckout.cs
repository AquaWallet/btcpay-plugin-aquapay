#nullable enable
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>
/// The QR/payment link AQUA Pay gave: the USDT BIP21 (liquidnetwork:...), the Lightning
/// invoice (lightning:...) or the Bitcoin BIP21 (bitcoin:...).
/// </summary>
public class AquaPayPaymentLinkExtension : IPaymentLinkExtension
{
    private readonly AquaPayPaymentMethodHandler _handler;

    public AquaPayPaymentLinkExtension(AquaPayPaymentMethodHandler handler)
    {
        _handler = handler;
    }

    public PaymentMethodId PaymentMethodId => _handler.PaymentMethodId;

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        if (prompt.Details is not { Type: JTokenType.Object } details)
            return null;
        return _handler.ParsePaymentPromptDetails(details).Bip21;
    }
}

/// <summary>
/// Shows an AQUA Pay prompt in BTCPay's checkout with the standard body for its kind: the
/// address/QR body for USDT and Bitcoin, the Lightning body for Lightning.
/// </summary>
public class AquaPayCheckoutModelExtension : ICheckoutModelExtension
{
    private readonly AquaPayPaymentLinkExtension _link;
    private readonly AquaPayRail _rail;

    public AquaPayCheckoutModelExtension(AquaPayRail rail, AquaPayPaymentLinkExtension link)
    {
        _rail = rail;
        _link = link;
    }

    public PaymentMethodId PaymentMethodId => _rail.PaymentMethodId;
    public string Image => _rail.Image;
    public string Badge => _rail.Badge;

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context is not { Handler: AquaPayPaymentMethodHandler handler } || handler.Rail != _rail)
            return;
        context.Model.CheckoutBodyComponentName = _rail.CheckoutBody;
        context.Model.ShowRecommendedFee = false;
        var link = _link.GetPaymentLink(context.Prompt, context.UrlHelper);
        context.Model.InvoiceBitcoinUrl = link;
        // Upper case makes a Lightning QR smaller, as BTCPay's own Lightning checkout does.
        context.Model.InvoiceBitcoinUrlQR = link is not null && _rail == AquaPayRail.Lightning
            ? "lightning:" + link.Substring("lightning:".Length).ToUpperInvariant()
            : link;
    }
}
