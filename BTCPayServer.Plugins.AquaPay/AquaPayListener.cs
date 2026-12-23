using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using PaymentStatus = BTCPayServer.Data.PaymentStatus;

namespace BTCPayServer.Plugins.AquaPay;

/// <summary>
/// Polls AQUA Pay for every open invoice that shows an AQUA Pay prompt (USDT, Lightning or
/// Bitcoin) and records what AQUA Pay reports: USDT accepted before its first confirmation, or
/// a Bitcoin transaction seen → Processing; paid → Settled; withdrawn → Unaccounted. Replaces a closed AQUA Pay payment while the invoice is still open,
/// and keeps watching recently expired invoices so a late payment is still credited.
/// </summary>
public class AquaPayListener : BackgroundService
{
    private static readonly TimeSpan OpenInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExpiredInterval = TimeSpan.FromMinutes(2);
    // AQUA Pay reopens and settles an expired payment for 24 hours after it was created (7 days
    // for Bitcoin): see AquaPayRail.LateWindow.
    private static readonly TimeSpan LateWindow = AquaPayRail.All.Max(r => r.LateWindow);
    // Don't open a new AQUA Pay payment for an invoice about to expire.
    private static readonly TimeSpan MinRenewTime = TimeSpan.FromMinutes(2);
    // Swap in a new AQUA Pay payment this long before the shown one closes, so a buyer never
    // gets a link that is about to die. A payment sent to the old one before it closes still counts.
    private static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(90);

    private readonly InvoiceRepository _invoiceRepository;
    private readonly StoreRepository _storeRepository;
    private readonly PaymentService _paymentService;
    private readonly InvoiceActivator _invoiceActivator;
    private readonly EventAggregator _eventAggregator;
    private readonly AquaPayHandlers _handlers;
    private readonly AquaPayClient _client;
    private readonly ILogger<AquaPayListener> _logger;

    public AquaPayListener(InvoiceRepository invoiceRepository, StoreRepository storeRepository,
        PaymentService paymentService, InvoiceActivator invoiceActivator, EventAggregator eventAggregator,
        AquaPayHandlers handlers, AquaPayClient client, ILogger<AquaPayListener> logger)
    {
        _invoiceRepository = invoiceRepository;
        _storeRepository = storeRepository;
        _paymentService = paymentService;
        _invoiceActivator = invoiceActivator;
        _eventAggregator = eventAggregator;
        _handlers = handlers;
        _client = client;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastExpiredSweep = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(OpenInterval);
        do
        {
            try
            {
                var invoices = new List<InvoiceEntity>();
                var seenIds = new HashSet<string>();
                foreach (var rail in AquaPayRail.All)
                    foreach (var i in await _invoiceRepository.GetMonitoredInvoices(rail.PaymentMethodId, stoppingToken))
                        if (seenIds.Add(i.Id))
                            invoices.Add(i);
                if (DateTimeOffset.UtcNow - lastExpiredSweep >= ExpiredInterval)
                {
                    lastExpiredSweep = DateTimeOffset.UtcNow;
                    var expired = await _invoiceRepository.GetInvoices(new InvoiceQuery
                    {
                        Status = new[] { InvoiceStatus.Expired.ToString() },
                        StartDate = DateTimeOffset.UtcNow - LateWindow,
                        Take = 1000
                    }, stoppingToken);
                    var seen = invoices.Select(i => i.Id).ToHashSet();
                    invoices.AddRange(expired.Where(i => !seen.Contains(i.Id)));
                }
                await Check(invoices, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AQUA Pay: error while checking invoices");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task Check(List<InvoiceEntity> invoices, CancellationToken cancellationToken)
    {
        var configs = new Dictionary<(string, AquaPayRail), AquaPayConfig?>();
        foreach (var invoice in invoices)
        foreach (var handler in _handlers.All)
        {
            var rail = handler.Rail;
            var prompt = invoice.GetPaymentPrompt(rail.PaymentMethodId);
            if (prompt is not { Activated: true, Details: { Type: JTokenType.Object } })
                continue;
            if (invoice.GetInvoiceState().Status == InvoiceStatus.Expired &&
                DateTimeOffset.UtcNow - invoice.InvoiceTime > rail.LateWindow)
                continue;
            if (!configs.TryGetValue((invoice.StoreId, rail), out var config))
            {
                var store = await _storeRepository.FindStore(invoice.StoreId);
                var raw = store?.GetPaymentMethodConfig(rail.PaymentMethodId);
                config = raw is null ? null : handler.ParsePaymentMethodConfig(raw);
                configs[(invoice.StoreId, rail)] = config;
            }
            if (config is null || string.IsNullOrEmpty(config.SecretKey))
                continue;
            try
            {
                await CheckInvoice(invoice, handler, prompt, config, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (AquaPayException ex) when (ex.Status == System.Net.HttpStatusCode.TooManyRequests)
            {
                _logger.LogWarning("AQUA Pay: rate limited, checking again on the next round");
                return;
            }
            catch (AquaPayException ex)
            {
                _logger.LogWarning("AQUA Pay: could not check invoice {InvoiceId}: {Message}", invoice.Id, ex.Message);
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning("AQUA Pay: could not reach AQUA Pay for invoice {InvoiceId}: {Message}", invoice.Id, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AQUA Pay: could not check invoice {InvoiceId}", invoice.Id);
            }
        }
    }

    private async Task CheckInvoice(InvoiceEntity invoice, AquaPayPaymentMethodHandler handler, PaymentPrompt prompt,
        AquaPayConfig config, CancellationToken cancellationToken)
    {
        var rail = handler.Rail;
        var details = handler.ParsePaymentPromptDetails(prompt.Details);
        var existing = invoice.GetPayments(false)
            .Where(p => p.PaymentMethodId == rail.PaymentMethodId)
            .ToDictionary(p => p.Id);
        var changed = new List<PaymentEntity>();
        AquaPayPayment? current = null;

        foreach (var entry in details.All())
        {
            if (string.IsNullOrEmpty(entry.PaymentId))
                continue;
            // A settled payment is final; don't ask about it again.
            if (existing.TryGetValue(entry.PaymentId, out var known) && known.Status == PaymentStatus.Settled)
                continue;

            var payment = await _client.GetPayment(config, entry.PaymentId, cancellationToken);
            if (entry.PaymentId == details.PaymentId)
                current = payment;

            var wanted = rail.WantedStatus(payment);
            if (known is null)
            {
                if (wanted is null)
                    continue;
                await AddPayment(invoice, handler, entry, payment, wanted.Value);
            }
            else
            {
                var next = wanted ?? (rail.Withdrawn(payment) ? PaymentStatus.Unaccounted : known.Status);
                if (next == known.Status)
                    continue;
                known.Status = next;
                known.Details = JToken.FromObject(ToPaymentData(payment), handler.Serializer);
                changed.Add(known);
            }
        }

        if (changed.Count > 0)
        {
            await _paymentService.UpdatePayments(changed);
            _eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
        }

        // The shown AQUA Pay payment is closing unpaid while the invoice is still open and unpaid:
        // open a new one (the old one stays watched in Earlier). AQUA Pay keeps saying "pending"
        // after its window closes, so go by the expiry it gave when the payment was made.
        if (current is { Status: "expired" or "pending", Acceptance: not "accepted" } &&
            (current.Status == "expired" || ClosesSoon(details.ExpiresAt)) &&
            invoice.GetInvoiceState().Status == InvoiceStatus.New &&
            existing.Count == 0 &&
            invoice.ExpirationTime - DateTimeOffset.UtcNow > MinRenewTime)
        {
            _logger.LogInformation("AQUA Pay: payment {PaymentId} closed, opening a new one for invoice {InvoiceId}",
                current.PaymentId, invoice.Id);
            await _invoiceActivator.ActivateInvoicePaymentMethod(invoice.Id, rail.PaymentMethodId, true);
        }
    }

    private static bool ClosesSoon(string? expiresAt) =>
        DateTimeOffset.TryParse(expiresAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) &&
        at - DateTimeOffset.UtcNow < RenewBefore;

    private async Task AddPayment(InvoiceEntity invoice, AquaPayPaymentMethodHandler handler, AquaPayEarlierPayment entry,
        AquaPayPayment payment, PaymentStatus status)
    {
        var paymentData = new Data.PaymentData
        {
            Id = entry.PaymentId,
            Created = DateTimeOffset.UtcNow,
            Status = status,
            Currency = handler.Rail.Currency,
            // AQUA Pay asked the buyer for this amount less the Liquid fee it lets the merchant
            // cover; once it says paid, the amount this plugin asked for was paid.
            Amount = entry.RequestedAmount,
            InvoiceDataId = invoice.Id
        };
        // As PaymentData.Set does, but with the address this payment was actually made to
        // (a late payment goes to an earlier AQUA Pay payment's address).
        var prompt = invoice.GetPaymentPrompt(handler.PaymentMethodId)!;
        paymentData.SetBlob(handler.PaymentMethodId, new PaymentBlob
        {
            Destination = entry.Address ?? payment.LiquidAddress ?? prompt.Destination,
            PaymentMethodFee = prompt.PaymentMethodFee,
            Divisibility = prompt.Divisibility
        }.SetDetails(handler, ToPaymentData(payment)));

        var terms = new HashSet<string> { entry.PaymentId };
        if (!string.IsNullOrEmpty(payment.AcceptedTxid))
            terms.Add(payment.AcceptedTxid);
        if (!string.IsNullOrEmpty(payment.BtcTxid))
            terms.Add(payment.BtcTxid);
        var added = await _paymentService.AddPayment(paymentData, terms);
        if (added is null)
            return;
        _logger.LogInformation("AQUA Pay: invoice {InvoiceId} received {Amount} {Currency} ({PaymentId}, {Status})",
            invoice.Id, entry.RequestedAmount, handler.Rail.Currency, entry.PaymentId, status);
        var updated = await _invoiceRepository.GetInvoice(invoice.Id);
        _eventAggregator.Publish(new InvoiceEvent(updated, InvoiceEvent.ReceivedPayment) { Payment = added });
    }

    private static AquaPayPaymentData ToPaymentData(AquaPayPayment payment) => new()
    {
        PaymentId = payment.PaymentId,
        Status = payment.Status,
        Acceptance = payment.Acceptance,
        AcceptedTxid = payment.AcceptedTxid,
        UsdtAmount = payment.UsdtAmount,
        Txid = payment.BtcTxid
    };
}
