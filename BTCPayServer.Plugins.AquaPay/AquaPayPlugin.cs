using System;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BTCPayServer.Plugins.AquaPay;

public class AquaPayPlugin : BaseBTCPayServerPlugin
{
    /// <summary>The payment method: USDT on Liquid, through AQUA Pay.</summary>
    public static readonly PaymentMethodId PaymentMethodId = new("USDT-AQUAPAY");
    public const string Currency = "USDT";

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.4.7" }
    ];

    public override void Execute(IServiceCollection services)
    {
        services.AddHttpClient(AquaPayClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<AquaPayClient>();

        services.AddSingleton<AquaPayPaymentMethodHandler>();
        services.AddSingleton<IPaymentMethodHandler>(p => p.GetRequiredService<AquaPayPaymentMethodHandler>());
        services.AddSingleton<AquaPayPaymentLinkExtension>();
        services.AddSingleton<IPaymentLinkExtension>(p => p.GetRequiredService<AquaPayPaymentLinkExtension>());
        services.AddSingleton<ICheckoutModelExtension, AquaPayCheckoutModelExtension>();
        services.AddDefaultPrettyName(PaymentMethodId, "USDT (Liquid) via AQUA Pay");

        // USDT is priced 1:1 with the US dollar, as AQUA Pay prices it; any other currency
        // goes through BTC, as AQUA Pay converts it.
        services.AddSingleton(new DefaultRules(new[]
        {
            "USDT_USD = 1;",
            "USDT_BTC = 1 / BTC_USD;",
            "USDT_X = BTC_X / BTC_USD;"
        }));
        services.AddCurrencyData(new CurrencyData
        {
            Code = Currency,
            Name = "Tether USD",
            Divisibility = 2,
            Symbol = null,
            Crypto = true
        });

        services.AddSingleton<AquaPayListener>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<AquaPayListener>());

        services.AddUIExtension("store-wallets-nav", "/Views/AquaPay/StoreNavExtension.cshtml");
        base.Execute(services);
    }
}
