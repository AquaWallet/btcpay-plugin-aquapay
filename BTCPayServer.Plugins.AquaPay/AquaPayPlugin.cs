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

/// <summary>The handler and payment link of each rail, made once.</summary>
public class AquaPayHandlers
{
    private readonly System.Collections.Generic.Dictionary<AquaPayRail, AquaPayPaymentMethodHandler> _handlers = new();
    private readonly System.Collections.Generic.Dictionary<AquaPayRail, AquaPayPaymentLinkExtension> _links = new();

    public AquaPayHandlers(AquaPayClient client)
    {
        foreach (var rail in AquaPayRail.All)
        {
            _handlers[rail] = new AquaPayPaymentMethodHandler(rail, client);
            _links[rail] = new AquaPayPaymentLinkExtension(_handlers[rail]);
        }
    }

    public AquaPayPaymentMethodHandler For(AquaPayRail rail) => _handlers[rail];
    public AquaPayPaymentLinkExtension LinkFor(AquaPayRail rail) => _links[rail];
    public System.Collections.Generic.IEnumerable<AquaPayPaymentMethodHandler> All => _handlers.Values;
}

public class AquaPayPlugin : BaseBTCPayServerPlugin
{
    /// <summary>The USDT payment method (the plugin's first; the other rails are in <see cref="AquaPayRail"/>).</summary>
    public static readonly PaymentMethodId PaymentMethodId = AquaPayRail.Usdt.PaymentMethodId;
    public const string Currency = "USDT";

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.4.7" }
    ];

    public override void Execute(IServiceCollection services)
    {
        services.AddHttpClient(AquaPayClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<AquaPayClient>();

        services.AddSingleton<AquaPayHandlers>();
        foreach (var rail in AquaPayRail.All)
        {
            services.AddSingleton<IPaymentMethodHandler>(p => p.GetRequiredService<AquaPayHandlers>().For(rail));
            services.AddSingleton<IPaymentLinkExtension>(p => p.GetRequiredService<AquaPayHandlers>().LinkFor(rail));
            services.AddSingleton<ICheckoutModelExtension>(p =>
                new AquaPayCheckoutModelExtension(rail, p.GetRequiredService<AquaPayHandlers>().LinkFor(rail)));
            services.AddDefaultPrettyName(rail.PaymentMethodId, rail.PrettyName);
        }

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
