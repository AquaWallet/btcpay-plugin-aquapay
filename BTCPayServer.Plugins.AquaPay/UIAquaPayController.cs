using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.AquaPay;

[Route("stores/{storeId}/plugins/aquapay")]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIAquaPayController : Controller
{
    private readonly StoreRepository _storeRepository;
    private readonly AquaPayHandlers _handlers;
    private readonly AquaPayClient _client;
    private readonly IAuthorizationService _authorizationService;
    private readonly IDataProtector _connectProtector;
    private readonly IMemoryCache _cache;

    // The connect round trip (BTCPay → AQUA Pay sign-up, wallet, approval → back) must finish
    // within this time, in the same browser, by the same user, for the same store.
    private static readonly TimeSpan ConnectLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StatusCacheTime = TimeSpan.FromSeconds(30);
    private const string ConnectCookie = "aquapay_connect";

    public UIAquaPayController(StoreRepository storeRepository, AquaPayHandlers handlers, AquaPayClient client,
        IAuthorizationService authorizationService, IDataProtectionProvider dataProtection, IMemoryCache cache)
    {
        _authorizationService = authorizationService;
        _connectProtector = dataProtection.CreateProtector("BTCPayServer.Plugins.AquaPay.Connect");
        _cache = cache;
        _storeRepository = storeRepository;
        _handlers = handlers;
        _client = client;
    }

    private StoreData? Store => HttpContext.GetStoreData();

    [HttpGet("")]
    public async Task<IActionResult> Settings(string storeId)
    {
        if (Store is not { } store)
            return NotFound();
        var vm = ToViewModel(store);
        await AddStatus(store, vm);
        return View("/Views/AquaPay/Settings.cshtml", vm);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(string storeId, AquaPaySettingsViewModel vm, string? command)
    {
        if (Store is not { } store)
            return NotFound();
        var current = GetConfig(store);

        if (command == "connect")
            return await StartConnect(store, current, vm);

        if (command == "remove")
        {
            foreach (var rail in AquaPayRail.All)
                store.SetPaymentMethodConfig(rail.PaymentMethodId, null);
            await _storeRepository.UpdateStore(store);
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Success,
                Message = "AQUA Pay was disconnected from this store. Its key still works in AQUA Pay until you revoke it there (Developer)."
            });
            return RedirectToAction(nameof(Settings), new { storeId });
        }

        // An empty key field keeps the saved key: it is never sent back to the page.
        var secretKey = string.IsNullOrWhiteSpace(vm.SecretKey) ? current?.SecretKey : vm.SecretKey.Trim();
        var apiUrl = NormalizeUrl(vm.ApiUrl);
        if (string.IsNullOrEmpty(secretKey) || !secretKey.StartsWith("ak_live_", StringComparison.Ordinal))
            ModelState.AddModelError(nameof(vm.SecretKey), "Enter your AQUA Pay secret key. It starts with ak_live_.");
        await CheckApiUrl(apiUrl, current);

        var config = new AquaPayConfig { ApiUrl = apiUrl, SecretKey = secretKey, OnlyWhenChosen = vm.OnlyWhenChosen };
        if (ModelState.IsValid)
            await CheckKey(config);
        if (!ModelState.IsValid)
            return await Back(store, vm, apiUrl);

        var on = await Save(store, config, vm.IsOn);
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = on.Count > 0
                ? $"AQUA Pay is set up. Buyers can now pay with {string.Join(", ", on)}."
                : "AQUA Pay settings saved (every method is off)."
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    // ── Connect AQUA Pay ─────────────────────────────────────────────────────────────────
    // The merchant goes to AQUA Pay (sign in or up, link the AQUA wallet, turn methods on,
    // approve this server) and comes back to ConnectCallback with a one-time code, which this
    // server swaps for a secret key directly with AQUA Pay. The key never passes through the
    // browser. A random state, kept in an encrypted cookie bound to this store, this user and
    // the AQUA Pay URL, makes sure the code coming back answers a connect started here.

    private async Task<IActionResult> StartConnect(StoreData store, AquaPayConfig? current, AquaPaySettingsViewModel vm)
    {
        var apiUrl = NormalizeUrl(vm.ApiUrl);
        await CheckApiUrl(apiUrl, current);
        if (!ModelState.IsValid)
            return await Back(store, vm, apiUrl);

        var pending = new PendingConnect
        {
            State = Base64Url(RandomNumberGenerator.GetBytes(32)),
            StoreId = store.Id,
            UserId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "",
            ApiUrl = apiUrl,
            IssuedAt = DateTimeOffset.UtcNow,
            Usdt = vm.Usdt,
            Lightning = vm.Lightning,
            Bitcoin = vm.Bitcoin,
            OnlyWhenChosen = vm.OnlyWhenChosen
        };
        Response.Cookies.Append(ConnectCookie, _connectProtector.Protect(JsonConvert.SerializeObject(pending)),
            new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                // Lax: the cookie must come back on AQUA Pay's top-level redirect to the callback.
                SameSite = SameSiteMode.Lax,
                Path = CallbackPath(store.Id),
                MaxAge = ConnectLifetime,
                IsEssential = true
            });

        var target = $"{apiUrl}/connect/btcpay?redirect={Uri.EscapeDataString(CallbackUrl(store.Id))}" +
                     $"&state={Uri.EscapeDataString(pending.State)}&store_name={Uri.EscapeDataString(store.StoreName ?? "")}";
        return Redirect(target);
    }

    [HttpGet("connect/callback")]
    public async Task<IActionResult> ConnectCallback(string storeId, string? state, string? code, string? error)
    {
        if (Store is not { } store)
            return NotFound();

        PendingConnect? pending = null;
        if (Request.Cookies.TryGetValue(ConnectCookie, out var raw) && !string.IsNullOrEmpty(raw))
        {
            try { pending = JsonConvert.DeserializeObject<PendingConnect>(_connectProtector.Unprotect(raw)); }
            catch (Exception ex) when (ex is CryptographicException or JsonException) { }
        }
        // One use, whatever happens next.
        Response.Cookies.Delete(ConnectCookie, new CookieOptions { Path = CallbackPath(store.Id) });

        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "";
        if (pending is null || string.IsNullOrEmpty(state) ||
            pending.StoreId != store.Id || pending.UserId != userId ||
            DateTimeOffset.UtcNow - pending.IssuedAt > ConnectLifetime ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pending.State), Encoding.UTF8.GetBytes(state)))
            return ConnectFailed(storeId, "This AQUA Pay connection was not started here, or took too long. Press Connect AQUA Pay again.");
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
            return ConnectFailed(storeId, "AQUA Pay was not connected.");

        var current = GetConfig(store);
        await CheckApiUrl(pending.ApiUrl, current);
        if (!ModelState.IsValid)
            return ConnectFailed(storeId, "Only a server admin can change the AQUA Pay URL.");

        AquaPayConnectToken token;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            token = await _client.ExchangeConnectCode(pending.ApiUrl, code, CallbackUrl(store.Id), cts.Token);
        }
        catch (AquaPayException ex)
        {
            return ConnectFailed(storeId, $"AQUA Pay did not give a key. {ex.Message}");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            return ConnectFailed(storeId, "AQUA Pay could not be reached from this server.");
        }

        // From here on, the same as a pasted key.
        var config = new AquaPayConfig { ApiUrl = pending.ApiUrl, SecretKey = token.SecretKey, OnlyWhenChosen = pending.OnlyWhenChosen };
        if (!config.SecretKey!.StartsWith("ak_live_", StringComparison.Ordinal))
            return ConnectFailed(storeId, "AQUA Pay returned a key this plugin cannot use.");
        await CheckKey(config);
        if (!ModelState.IsValid)
            return ConnectFailed(storeId, "AQUA Pay gave a key that does not work for payments. Check the store's plan in AQUA Pay.");

        var on = await Save(store, config, rail => pending.IsOn(rail));
        _cache.Remove(StatusCacheKey(store.Id));
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = $"Connected to AQUA Pay{(string.IsNullOrEmpty(token.StoreName) ? "" : $" store {token.StoreName}")}." +
                      (on.Count > 0 ? $" Buyers can now pay with {string.Join(", ", on)}." : " Every method is off.")
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    private IActionResult ConnectFailed(string storeId, string message)
    {
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Error,
            Message = message
        });
        return RedirectToAction(nameof(Settings), new { storeId });
    }

    private string CallbackPath(string storeId) => $"{Request.PathBase}/stores/{storeId}/plugins/aquapay/connect/callback";
    private string CallbackUrl(string storeId) => $"{Request.Scheme}://{Request.Host}{CallbackPath(storeId)}";

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private class PendingConnect
    {
        public string State { get; set; } = "";
        public string StoreId { get; set; } = "";
        public string UserId { get; set; } = "";
        public string ApiUrl { get; set; } = AquaPayConfig.DefaultApiUrl;
        public DateTimeOffset IssuedAt { get; set; }
        public bool Usdt { get; set; }
        public bool Lightning { get; set; }
        public bool Bitcoin { get; set; }
        public bool OnlyWhenChosen { get; set; } = true;

        public bool IsOn(AquaPayRail rail) =>
            rail == AquaPayRail.Usdt ? Usdt : rail == AquaPayRail.Lightning ? Lightning : Bitcoin;
    }

    // ── Shared by a pasted key and a connected one ───────────────────────────────────────

    private static string NormalizeUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ? AquaPayConfig.DefaultApiUrl : url.Trim().TrimEnd('/');

    private async Task CheckApiUrl(string apiUrl, AquaPayConfig? current)
    {
        if (!AquaPayClient.IsAllowedApiUrl(apiUrl, out _))
            ModelState.AddModelError(nameof(AquaPaySettingsViewModel.ApiUrl), "The AQUA Pay URL must start with https://");
        // The server calls this URL: only an admin may point it anywhere but AQUA Pay.
        else if (!AquaPayPaymentMethodHandler.IsDefaultUrl(apiUrl) && apiUrl != current?.ApiUrl &&
            !(await _authorizationService.AuthorizeAsync(User, null,
                new BTCPayServer.Security.PolicyRequirement(Policies.CanModifyServerSettings))).Succeeded)
            ModelState.AddModelError(nameof(AquaPaySettingsViewModel.ApiUrl), "Only a server admin can change the AQUA Pay URL.");
    }

    private async Task CheckKey(AquaPayConfig config)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _client.CheckKey(config, cts.Token);
        }
        catch (AquaPayException ex)
        {
            ModelState.AddModelError(nameof(AquaPaySettingsViewModel.SecretKey), $"AQUA Pay refused this key. {ex.Message}");
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            ModelState.AddModelError(nameof(AquaPaySettingsViewModel.ApiUrl), "AQUA Pay could not be reached from this server.");
        }
    }

    private async Task<IActionResult> Back(StoreData store, AquaPaySettingsViewModel vm, string apiUrl)
    {
        var back = ToViewModel(store);
        back.ApiUrl = apiUrl;
        back.Usdt = vm.Usdt;
        back.Lightning = vm.Lightning;
        back.Bitcoin = vm.Bitcoin;
        back.OnlyWhenChosen = vm.OnlyWhenChosen;
        await AddStatus(store, back);
        return View("/Views/AquaPay/Settings.cshtml", back);
    }

    /// <summary>One key for every rail; each rail is its own payment method, on or off.</summary>
    private async Task<List<string>> Save(StoreData store, AquaPayConfig config, Func<AquaPayRail, bool> isOn)
    {
        var blob = store.GetStoreBlob();
        var on = new List<string>();
        foreach (var rail in AquaPayRail.All)
        {
            var enabled = isOn(rail);
            store.SetPaymentMethodConfig(_handlers.For(rail), config);
            blob.SetExcluded(rail.PaymentMethodId, !enabled);
            if (enabled)
                on.Add(rail.Label);
        }
        store.SetStoreBlob(blob);
        await _storeRepository.UpdateStore(store);
        _cache.Remove(StatusCacheKey(store.Id));
        return on;
    }

    // ── Status panel ─────────────────────────────────────────────────────────────────────

    private static string StatusCacheKey(string storeId) => "aquapay-status:" + storeId;

    private async Task AddStatus(StoreData store, AquaPaySettingsViewModel vm)
    {
        if (GetConfig(store) is not { SecretKey: { Length: > 0 } } config)
            return;
        // Keyed by the key too, so a new key never shows the old store's status.
        var cacheKey = StatusCacheKey(store.Id);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.ApiUrl + "|" + config.SecretKey)));
        if (!_cache.TryGetValue(cacheKey, out StatusResult? result) || result?.Fingerprint != fingerprint)
        {
            result = new StatusResult { Fingerprint = fingerprint };
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                result.Status = await _client.GetStoreStatus(config, cts.Token);
                if (result.Status is null)
                    await _client.CheckKey(config, cts.Token); // no status endpoint: the key working is all we know
                result.KeyWorks = true;
            }
            catch (AquaPayException ex)
            {
                result.Problem = ex.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "AQUA Pay no longer accepts this store's key. Connect AQUA Pay again."
                    : $"AQUA Pay answered with an error ({ex.Message}).";
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
            {
                result.Problem = "AQUA Pay could not be reached from this server.";
            }
            _cache.Set(cacheKey, result, StatusCacheTime);
        }
        vm.KeyWorks = result!.KeyWorks;
        vm.Status = result.Status;
        vm.StatusProblem = result.Problem;
        vm.AquaPayDashboardUrl = config.ApiUrl + "/dashboard";
    }

    private class StatusResult
    {
        public string Fingerprint { get; set; } = "";
        public bool KeyWorks { get; set; }
        public AquaPayStoreStatus? Status { get; set; }
        public string? Problem { get; set; }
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

    // Status panel (filled on GET; not posted).
    public bool KeyWorks { get; set; }
    public AquaPayStoreStatus? Status { get; set; }
    public string? StatusProblem { get; set; }
    public string? AquaPayDashboardUrl { get; set; }

    /// <summary>A method on here but not set up in AQUA Pay (it would fail at checkout).</summary>
    public IEnumerable<string> Missing()
    {
        if (Status is null)
            yield break;
        if (!Status.WalletConnected)
            yield return "Link your AQUA wallet";
        if (Usdt && !Status.Methods.Usdt && Status.WalletConnected)
            yield return "Turn USDT on";
        if (Bitcoin && !Status.Methods.Bitcoin && Status.WalletConnected)
            yield return "Turn Bitcoin on";
        if (Status.RestApiAllowed == false)
            yield return "Payments through the API need AQUA Pay's Business plan";
    }
}
