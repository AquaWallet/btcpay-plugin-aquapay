using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.AquaPay;

[Route("stores/{storeId}/plugins/aquapay")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIAquaPayController : Controller
{
    private readonly StoreRepository _storeRepository;
    private readonly AquaPayHandlers _handlers;
    private readonly AquaPayClient _client;
    private readonly IAuthorizationService _authorizationService;

    public UIAquaPayController(StoreRepository storeRepository, AquaPayHandlers handlers, AquaPayClient client,
        IAuthorizationService authorizationService)
    {
        _authorizationService = authorizationService;
        _storeRepository = storeRepository;
        _handlers = handlers;
        _client = client;
    }

    private StoreData? Store => HttpContext.GetStoreData();

    [HttpGet("")]
    public IActionResult Settings(string storeId)
    {
        if (Store is not { } store)
            return NotFound();
        return View("/Views/AquaPay/Settings.cshtml", ToViewModel(store));
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string storeId, AquaPaySettingsViewModel vm, string? command)
    {
        if (Store is not { } store)
            return NotFound();
        var current = GetConfig(store);

        if (command == "remove")
        {
            foreach (var rail in AquaPayRail.All)
                store.SetPaymentMethodConfig(rail.PaymentMethodId, null);
            await _storeRepository.UpdateStore(store);
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Success,
                Message = "AQUA Pay was removed from this store."
            });
            return RedirectToAction(nameof(Settings), new { storeId });
        }

        // An empty key field keeps the saved key: it is never sent back to the page.
        var secretKey = string.IsNullOrWhiteSpace(vm.SecretKey) ? current?.SecretKey : vm.SecretKey.Trim();
        var apiUrl = string.IsNullOrWhiteSpace(vm.ApiUrl) ? AquaPayConfig.DefaultApiUrl : vm.ApiUrl.Trim().TrimEnd('/');

        if (string.IsNullOrEmpty(secretKey) || !secretKey.StartsWith("ak_live_", StringComparison.Ordinal))
            ModelState.AddModelError(nameof(vm.SecretKey), "Enter your AQUA Pay secret key. It starts with ak_live_.");
        if (!AquaPayClient.IsAllowedApiUrl(apiUrl, out _))
            ModelState.AddModelError(nameof(vm.ApiUrl), "The AQUA Pay URL must start with https://");
        // The server calls this URL: only an admin may point it anywhere but AQUA Pay.
        if (!AquaPayPaymentMethodHandler.IsDefaultUrl(apiUrl) && apiUrl != current?.ApiUrl &&
            !(await _authorizationService.AuthorizeAsync(User, null,
                new BTCPayServer.Security.PolicyRequirement(Policies.CanModifyServerSettings))).Succeeded)
            ModelState.AddModelError(nameof(vm.ApiUrl), "Only a server admin can change the AQUA Pay URL.");

        var config = new AquaPayConfig { ApiUrl = apiUrl, SecretKey = secretKey, OnlyWhenChosen = vm.OnlyWhenChosen };
        if (ModelState.IsValid)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await _client.CheckKey(config, cts.Token);
            }
            catch (AquaPayException ex)
            {
                ModelState.AddModelError(nameof(vm.SecretKey), $"AQUA Pay refused this key. {ex.Message}");
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
            {
                ModelState.AddModelError(nameof(vm.ApiUrl), "AQUA Pay could not be reached from this server.");
            }
        }
        if (!ModelState.IsValid)
        {
            var back = ToViewModel(store);
            back.ApiUrl = apiUrl;
            back.Usdt = vm.Usdt;
            back.Lightning = vm.Lightning;
            back.Bitcoin = vm.Bitcoin;
            back.OnlyWhenChosen = vm.OnlyWhenChosen;
            return View("/Views/AquaPay/Settings.cshtml", back);
        }

        // One key for every rail; each rail is its own payment method, on or off.
        var blob = store.GetStoreBlob();
        var on = new System.Collections.Generic.List<string>();
        foreach (var rail in AquaPayRail.All)
        {
            var enabled = vm.IsOn(rail);
            store.SetPaymentMethodConfig(_handlers.For(rail), config);
            blob.SetExcluded(rail.PaymentMethodId, !enabled);
            if (enabled)
                on.Add(rail.Label);
        }
        store.SetStoreBlob(blob);
        await _storeRepository.UpdateStore(store);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = on.Count > 0
                ? $"AQUA Pay is set up. Buyers can now pay with {string.Join(", ", on)}."
                : "AQUA Pay settings saved (every method is off)."
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    /// <summary>The settings saved with any rail (they are the same for all of them).</summary>
    private AquaPayConfig? GetConfig(StoreData store)
    {
        foreach (var handler in _handlers.All)
        {
            var raw = store.GetPaymentMethodConfig(handler.PaymentMethodId);
            if (raw is not null)
                return handler.ParsePaymentMethodConfig(raw);
        }
        return null;
    }

    /// <summary>
    /// Whether the rail is on. A rail never saved is on by default, unless the store already
    /// takes the same thing with BTCPay's own method (its Lightning node, its on-chain wallet).
    /// </summary>
    private static bool IsOn(StoreData store, StoreBlob blob, AquaPayRail rail)
    {
        if (store.GetPaymentMethodConfig(rail.PaymentMethodId) is not null)
            return !blob.IsExcluded(rail.PaymentMethodId);
        return !HasNative(store, blob, rail);
    }

    private static bool HasNative(StoreData store, StoreBlob blob, AquaPayRail rail) =>
        rail.NativeEquivalent is { } native && store.GetPaymentMethodConfig(native) is not null && !blob.IsExcluded(native);

    private AquaPaySettingsViewModel ToViewModel(StoreData store)
    {
        var config = GetConfig(store);
        var key = config?.SecretKey;
        var blob = store.GetStoreBlob();
        return new AquaPaySettingsViewModel
        {
            Configured = config is not null,
            ApiUrl = config?.ApiUrl ?? AquaPayConfig.DefaultApiUrl,
            OnlyWhenChosen = config?.OnlyWhenChosen ?? true,
            Usdt = IsOn(store, blob, AquaPayRail.Usdt),
            Lightning = IsOn(store, blob, AquaPayRail.Lightning),
            Bitcoin = IsOn(store, blob, AquaPayRail.Bitcoin),
            HasOwnLightning = HasNative(store, blob, AquaPayRail.Lightning),
            HasOwnBitcoin = HasNative(store, blob, AquaPayRail.Bitcoin),
            SavedKeyHint = string.IsNullOrEmpty(key) || key.Length < 12 ? null : "ak_live_…" + key[^4..]
        };
    }
}

public class AquaPaySettingsViewModel
{
    public bool Configured { get; set; }
    public bool Usdt { get; set; } = true;
    public bool Lightning { get; set; } = true;
    public bool Bitcoin { get; set; } = true;
    /// <summary>The store already takes Lightning or on-chain Bitcoin with BTCPay's own methods.</summary>
    public bool HasOwnLightning { get; set; }
    public bool HasOwnBitcoin { get; set; }

    public bool IsOn(AquaPayRail rail) =>
        rail == AquaPayRail.Usdt ? Usdt : rail == AquaPayRail.Lightning ? Lightning : Bitcoin;
    [Display(Name = "Secret key")]
    public string? SecretKey { get; set; }
    public string? SavedKeyHint { get; set; }
    [Display(Name = "AQUA Pay URL")]
    public string? ApiUrl { get; set; }
    [Display(Name = "Create the AQUA Pay payment only when the buyer picks the method")]
    public bool OnlyWhenChosen { get; set; } = true;
}
