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
    private readonly AquaPayPaymentMethodHandler _handler;
    private readonly AquaPayClient _client;
    private readonly IAuthorizationService _authorizationService;

    public UIAquaPayController(StoreRepository storeRepository, AquaPayPaymentMethodHandler handler, AquaPayClient client,
        IAuthorizationService authorizationService)
    {
        _authorizationService = authorizationService;
        _storeRepository = storeRepository;
        _handler = handler;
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
            store.SetPaymentMethodConfig(AquaPayPlugin.PaymentMethodId, null);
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
            back.Enabled = vm.Enabled;
            back.OnlyWhenChosen = vm.OnlyWhenChosen;
            return View("/Views/AquaPay/Settings.cshtml", back);
        }

        store.SetPaymentMethodConfig(_handler, config);
        var blob = store.GetStoreBlob();
        blob.SetExcluded(AquaPayPlugin.PaymentMethodId, !vm.Enabled);
        store.SetStoreBlob(blob);
        await _storeRepository.UpdateStore(store);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = vm.Enabled ? "AQUA Pay is set up. Buyers can now pay in USDT." : "AQUA Pay settings saved (USDT is off)."
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    private AquaPayConfig? GetConfig(StoreData store)
    {
        var raw = store.GetPaymentMethodConfig(AquaPayPlugin.PaymentMethodId);
        return raw is null ? null : _handler.ParsePaymentMethodConfig(raw);
    }

    private AquaPaySettingsViewModel ToViewModel(StoreData store)
    {
        var config = GetConfig(store);
        var key = config?.SecretKey;
        return new AquaPaySettingsViewModel
        {
            Configured = config is not null,
            ApiUrl = config?.ApiUrl ?? AquaPayConfig.DefaultApiUrl,
            OnlyWhenChosen = config?.OnlyWhenChosen ?? true,
            Enabled = config is not null && !store.GetStoreBlob().IsExcluded(AquaPayPlugin.PaymentMethodId),
            SavedKeyHint = string.IsNullOrEmpty(key) || key.Length < 12 ? null : "ak_live_…" + key[^4..]
        };
    }
}

public class AquaPaySettingsViewModel
{
    public bool Configured { get; set; }
    public bool Enabled { get; set; } = true;
    [Display(Name = "Secret key")]
    public string? SecretKey { get; set; }
    public string? SavedKeyHint { get; set; }
    [Display(Name = "AQUA Pay URL")]
    public string? ApiUrl { get; set; }
    [Display(Name = "Create the AQUA Pay payment only when the buyer picks USDT")]
    public bool OnlyWhenChosen { get; set; } = true;
}
