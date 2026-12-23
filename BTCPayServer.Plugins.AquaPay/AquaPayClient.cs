using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.AquaPay;

public class AquaPayException : Exception
{
    public AquaPayException(string message, HttpStatusCode? status = null, string? code = null) : base(message)
    {
        Status = status;
        Code = code;
    }

    public HttpStatusCode? Status { get; }
    public string? Code { get; }
}

/// <summary>
/// The few AQUA Pay REST calls the plugin makes, with the store's secret key.
/// </summary>
public class AquaPayClient
{
    public const string HttpClientName = "AquaPay";
    private readonly IHttpClientFactory _httpClientFactory;
    // Keep dates as the strings AQUA Pay sent; never reformat them.
    private static readonly JsonSerializerSettings ReadSettings = new() { DateParseHandling = DateParseHandling.None };

    public AquaPayClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// An AQUA Pay URL is https, or http only to a loopback host (local development).
    /// </summary>
    public static bool IsAllowedApiUrl(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u))
            return false;
        if (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback))
        {
            uri = u;
            return string.IsNullOrEmpty(u.Query) && string.IsNullOrEmpty(u.Fragment) && string.IsNullOrEmpty(u.UserInfo);
        }
        return false;
    }

    public Task<AquaPayPayment> CreatePayment(AquaPayConfig config, decimal amountUsd, string reference,
        string? description, JObject metadata, string idempotencyKey, CancellationToken cancellationToken)
    {
        var body = new JObject
        {
            ["amount"] = amountUsd.ToString("0.00", CultureInfo.InvariantCulture),
            ["currency"] = "USD",
            ["reference"] = reference,
            ["metadata"] = metadata
        };
        if (!string.IsNullOrWhiteSpace(description))
            body["description"] = description;
        return Send<AquaPayPayment>(config, HttpMethod.Post, "payments", body, idempotencyKey, cancellationToken);
    }

    public Task<AquaPayPayment> GetPayment(AquaPayConfig config, string paymentId, CancellationToken cancellationToken)
        => Send<AquaPayPayment>(config, HttpMethod.Get, "payments/" + Uri.EscapeDataString(paymentId), null, null, cancellationToken);

    /// <summary>Gives the payment its Bitcoin address (AQUA Pay allocates one only when it will be shown).</summary>
    public Task<AquaPayBitcoinAllocation> AllocateBitcoin(AquaPayConfig config, string paymentId, CancellationToken cancellationToken)
        => Send<AquaPayBitcoinAllocation>(config, HttpMethod.Post, "payments/" + Uri.EscapeDataString(paymentId) + "/bitcoin",
            new JObject(), null, cancellationToken);

    /// <summary>
    /// What the store has set up in AQUA Pay (wallet linked, methods on). Null when this AQUA Pay
    /// has no status endpoint yet (404); the caller then only knows the key works.
    /// </summary>
    public async Task<AquaPayStoreStatus?> GetStoreStatus(AquaPayConfig config, CancellationToken cancellationToken)
    {
        try
        {
            return await Send<AquaPayStoreStatus>(config, HttpMethod.Get, "store/status", null, null, cancellationToken);
        }
        catch (AquaPayException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Swaps the one-time code AQUA Pay sent back with the merchant for a secret key. Called
    /// server to server, with the same callback URL the code was approved for.
    /// </summary>
    public async Task<AquaPayConnectToken> ExchangeConnectCode(string apiUrl, string code, string redirect,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedApiUrl(apiUrl, out var baseUri) || baseUri is null)
            throw new AquaPayException("The AQUA Pay URL must be https.");
        var url = new Uri(baseUri, baseUri.AbsolutePath.TrimEnd('/') + "/api/v1/connect/btcpay/token");
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(new JObject { ["code"] = code, ["redirect"] = redirect }.ToString(Formatting.None),
            Encoding.UTF8, "application/json");
        var token = await Read<AquaPayConnectToken>(request, cancellationToken);
        if (string.IsNullOrEmpty(token.SecretKey))
            throw new AquaPayException("AQUA Pay did not return a key.");
        return token;
    }

    /// <summary>Checks the key works with the payments API (read only; creates nothing).</summary>
    public Task CheckKey(AquaPayConfig config, CancellationToken cancellationToken)
        => Send<JToken>(config, HttpMethod.Get, "payments/list?limit=1", null, null, cancellationToken);

    private async Task<T> Send<T>(AquaPayConfig config, HttpMethod method, string path, JObject? body,
        string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(config.SecretKey))
            throw new AquaPayException("No AQUA Pay secret key is set for this store.");
        if (!IsAllowedApiUrl(config.ApiUrl, out var baseUri) || baseUri is null)
            throw new AquaPayException("The AQUA Pay URL must be https.");

        var url = new Uri(baseUri, baseUri.AbsolutePath.TrimEnd('/') + "/api/v1/" + path);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.SecretKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null)
            request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        return await Read<T>(request, cancellationToken);
    }

    private async Task<T> Read<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null, message = null;
            try
            {
                var err = JsonConvert.DeserializeObject<JObject>(text, ReadSettings) ?? new JObject();
                code = err["error"]?.Type == JTokenType.String ? err["error"]!.Value<string>() : null;
                message = err["message"]?.Value<string>();
            }
            catch (JsonException)
            {
            }
            throw new AquaPayException(
                $"AQUA Pay returned {(int)response.StatusCode}{(code is null ? "" : $" {code}")}{(message is null ? "" : $": {message}")}",
                response.StatusCode, code);
        }
        try
        {
            return JsonConvert.DeserializeObject<T>(text, ReadSettings) ?? throw new AquaPayException("AQUA Pay returned an empty response.");
        }
        catch (JsonException)
        {
            throw new AquaPayException("AQUA Pay returned a response this plugin cannot read.");
        }
    }
}
