using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Emails.Services;
using BTCPayServer.Plugins.Flint.Data;
using BTCPayServer.Plugins.Flint.Sdk;
using BTCPayServer.Services.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// Background service that monitors settled-uncredited stablecoin quotes, unattributed receives,
/// and ledger balance reconciliation, sending alert emails when anomalies persist.
/// </summary>
public sealed class StablecoinAlertService : BackgroundService
{
    // How often the main scan loop runs.
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);

    // How long a quote must be settled-but-uncredited before tier-0 alert fires.
    private static readonly TimeSpan UncreditedGrace = TimeSpan.FromMinutes(5);

    // How long past quote expiry before an orphan (tier-1) escalation fires.
    private static readonly TimeSpan MatchWindow = TimeSpan.FromHours(48);

    // Minimum interval between balance-reconciliation checks.
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(15);

    // Required consecutive out-of-tolerance checks before a balance alert fires.
    private const int ConsecutiveFailuresRequired = 2;

    // Minimum interval between balance alert re-sends for the same store.
    private static readonly TimeSpan BalanceReAlertInterval = TimeSpan.FromHours(1);

    private readonly SparkPluginDbContextFactory _db;
    private readonly EmailSenderFactory _emailSenderFactory;
    private readonly ISparkStoreSource _storeSource;
    private readonly ISparkStoreRuntime _runtime;
    private readonly StoreRepository _storeRepository;
    private readonly ISparkLedgerStore _ledger;
    private readonly TimeProvider _time;
    private readonly ILogger<StablecoinAlertService> _logger;

    // Per-store in-memory state for balance reconciliation.
    private sealed class ReconciliationState
    {
        public DateTimeOffset LastCheckAt;
        public int ConsecutiveFailures;
        public DateTimeOffset LastAlertSentAt;
    }

    private readonly Dictionary<string, ReconciliationState> _reconState = new();

    public StablecoinAlertService(
        SparkPluginDbContextFactory db,
        EmailSenderFactory emailSenderFactory,
        ISparkStoreSource storeSource,
        ISparkStoreRuntime runtime,
        StoreRepository storeRepository,
        ISparkLedgerStore ledger,
        TimeProvider time,
        ILogger<StablecoinAlertService> logger)
    {
        _db = db;
        _emailSenderFactory = emailSenderFactory;
        _storeSource = storeSource;
        _runtime = runtime;
        _storeRepository = storeRepository;
        _ledger = ledger;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAllStoresAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "StablecoinAlertService scan failed");
            }

            try
            {
                await Task.Delay(ScanInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ScanAllStoresAsync(CancellationToken cancellationToken)
    {
        var stores = await _storeSource.GetStoresAsync(cancellationToken).ConfigureAwait(false);
        foreach (var store in stores)
        {
            try
            {
                await ScanStoreAsync(store.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "StablecoinAlertService scan failed for store {StoreId}", store.Id);
            }
        }
    }

    private async Task ScanStoreAsync(string storeId, CancellationToken cancellationToken)
    {
        var settings = await _storeRepository
            .GetSettingAsync<SparkSettings>(storeId, Constants.StoreSettingsKey)
            .ConfigureAwait(false);

        if (settings?.Alerts is not { Enabled: true } alertSettings)
            return;

        var smtpReady = await _emailSenderFactory.IsComplete(storeId).ConfigureAwait(false);
        if (!smtpReady)
        {
            _logger.LogWarning(
                "Store {StoreId}: alerts enabled but email not configured; alerts cannot be sent", storeId);
            return;
        }

        var email = alertSettings.AlertEmail;
        if (string.IsNullOrWhiteSpace(email))
            return;

        var alertAddress = new MailboxAddress(email, email);
        var now = _time.GetUtcNow();

        await ScanUncreditedQuotesAsync(storeId, alertAddress, now, cancellationToken).ConfigureAwait(false);
        await ScanUnattributedReceivesAsync(storeId, alertAddress, now, cancellationToken).ConfigureAwait(false);
        await MaybeRunReconciliationAsync(storeId, alertSettings, alertAddress, now, cancellationToken).ConfigureAwait(false);
    }

    // ---- Tier-0 and Tier-1 quote-based alerts ----

    private async Task ScanUncreditedQuotesAsync(
        string storeId,
        MailboxAddress alertAddress,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var ctx = _db.CreateContext();

        // Tier-0: settled but not credited for more than the grace period, and no alert sent yet.
        var tier0Cutoff = now - UncreditedGrace;
        var tier0Quotes = await ctx.StablecoinQuotes
            .Where(q => q.StoreId == storeId
                && q.SdkPaymentId != null
                && q.CreditedAt == null
                && q.SettledAt != null
                && q.SettledAt < tier0Cutoff
                && q.AlertSentAt == null)
            .Take(10)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var quote in tier0Quotes)
        {
            await SendQuoteAlertAsync(storeId, quote, 0, alertAddress, cancellationToken).ConfigureAwait(false);
            quote.AlertSentAt = now;
            quote.AlertTierSent = 0;
        }

        // Tier-1: orphan quotes past the MatchWindow, still uncredited, and not yet escalated.
        var tier1Cutoff = now - MatchWindow;
        var tier1Quotes = await ctx.StablecoinQuotes
            .Where(q => q.StoreId == storeId
                && q.SdkPaymentId != null
                && q.CreditedAt == null
                && q.ExpiresAt < tier1Cutoff
                && (q.AlertTierSent == null || q.AlertTierSent < 1))
            .Take(10)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var quote in tier1Quotes)
        {
            await SendQuoteAlertAsync(storeId, quote, 1, alertAddress, cancellationToken).ConfigureAwait(false);
            quote.AlertSentAt = now;
            quote.AlertTierSent = 1;
        }

        if (tier0Quotes.Count > 0 || tier1Quotes.Count > 0)
            await ctx.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SendQuoteAlertAsync(
        string storeId,
        StablecoinQuote quote,
        int tier,
        MailboxAddress alertAddress,
        CancellationToken cancellationToken)
    {
        var subject = tier == 0
            ? $"[Flint] Stablecoin payment settled but not credited - invoice {quote.InvoiceId}"
            : $"[Flint] Stablecoin orphan payment past match window - invoice {quote.InvoiceId}";

        var body = tier == 0
            ? $"Stablecoin payment {quote.SdkPaymentId} was received for store {storeId} and settled more than "
              + $"{(int)UncreditedGrace.TotalMinutes} minutes ago, but has not been credited to invoice {quote.InvoiceId}.\n\n"
              + $"Manual review may be required."
            : $"Stablecoin payment {quote.SdkPaymentId} for store {storeId} is past the {(int)MatchWindow.TotalHours}-hour "
              + $"match window and has not been credited to invoice {quote.InvoiceId}.\n\n"
              + $"Manual review is required.";

        var sender = await _emailSenderFactory.GetEmailSender(storeId).ConfigureAwait(false);
        sender.SendEmail(alertAddress, subject, body);
        _logger.LogInformation(
            "Store {StoreId}: sent tier-{Tier} alert for quote {QuoteId} (payment {SdkPaymentId})",
            storeId, tier, quote.Id, quote.SdkPaymentId);
    }

    // ---- Unattributed receive alerts ----

    private async Task ScanUnattributedReceivesAsync(
        string storeId,
        MailboxAddress alertAddress,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var ctx = _db.CreateContext();

        // AlertSentAt == default(DateTimeOffset) means the alert has not been sent yet.
        var pending = await ctx.StablecoinUnattributedAlerts
            .Where(a => a.StoreId == storeId && a.AlertSentAt == default)
            .Take(10)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var record in pending)
        {
            // Check if the payment has since been attributed to a quote.
            var attributed = await ctx.StablecoinQuotes
                .AnyAsync(q => q.SdkPaymentId == record.SdkPaymentId, cancellationToken)
                .ConfigureAwait(false);
            if (attributed)
            {
                // Payment was eventually attributed - clean up the pending record.
                ctx.StablecoinUnattributedAlerts.Remove(record);
                continue;
            }

            await SendUnattributedAlertAsync(storeId, record, alertAddress, cancellationToken).ConfigureAwait(false);
            record.AlertSentAt = now;
        }

        await ctx.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SendUnattributedAlertAsync(
        string storeId,
        StablecoinUnattributedAlert record,
        MailboxAddress alertAddress,
        CancellationToken cancellationToken)
    {
        var subject = $"[Flint] Unattributed stablecoin receive - store {storeId}";
        var body = $"Spark payment {record.SdkPaymentId} was received in the wallet of store {storeId} "
                 + $"but could not be matched to any open invoice.\n\n"
                 + $"The funds are in the Spark wallet. Manual review is required to attribute this payment.";

        var sender = await _emailSenderFactory.GetEmailSender(storeId).ConfigureAwait(false);
        sender.SendEmail(alertAddress, subject, body);
        _logger.LogInformation(
            "Store {StoreId}: sent unattributed receive alert for payment {SdkPaymentId}",
            storeId, record.SdkPaymentId);
    }

    // ---- Balance reconciliation ----

    private async Task MaybeRunReconciliationAsync(
        string storeId,
        StablecoinAlertSettings alertSettings,
        MailboxAddress alertAddress,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!_reconState.TryGetValue(storeId, out var state))
        {
            state = new ReconciliationState { LastCheckAt = DateTimeOffset.MinValue };
            _reconState[storeId] = state;
        }

        if (now - state.LastCheckAt < ReconciliationInterval)
            return;

        state.LastCheckAt = now;

        var sdk = await _runtime.GetSdkClientAsync(storeId).ConfigureAwait(false);
        if (sdk is null)
        {
            // Wallet not running; skip reconciliation but don't reset the consecutive counter.
            return;
        }

        SparkNodeInfo info;
        try
        {
            info = await sdk.GetInfoAsync(ensureSynced: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Store {StoreId}: could not get SDK balance for reconciliation", storeId);
            return;
        }

        var sum = await _ledger.SumAsync(storeId, cancellationToken).ConfigureAwait(false);
        var baseline = alertSettings.ReconciliationBaselineSats;
        var ledgerBalanceSats = sum.BalanceSats + baseline;
        var sdkBalanceSats = info.BalanceSats;
        var discrepancySats = sdkBalanceSats - ledgerBalanceSats;

        if (discrepancySats == 0)
        {
            state.ConsecutiveFailures = 0;
            return;
        }

        state.ConsecutiveFailures++;
        _logger.LogWarning(
            "Store {StoreId}: balance discrepancy {Discrepancy} sats (SDK={Sdk}, ledger={Ledger}, baseline={Baseline}), "
            + "consecutive failures: {Count}",
            storeId, discrepancySats, sdkBalanceSats, sum.BalanceSats, baseline, state.ConsecutiveFailures);

        if (state.ConsecutiveFailures < ConsecutiveFailuresRequired)
            return;

        // Fire alert if re-alert interval has elapsed.
        if (now - state.LastAlertSentAt < BalanceReAlertInterval)
            return;

        state.LastAlertSentAt = now;
        await SendBalanceAlertAsync(storeId, alertAddress, discrepancySats, sdkBalanceSats, ledgerBalanceSats, baseline, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task SendBalanceAlertAsync(
        string storeId,
        MailboxAddress alertAddress,
        long discrepancySats,
        long sdkSats,
        long ledgerSats,
        long baseline,
        CancellationToken cancellationToken)
    {
        var subject = $"[Flint] Balance discrepancy detected - store {storeId}";
        var body = $"The Spark wallet balance for store {storeId} does not match the ledger.\n\n"
                 + $"SDK balance:    {sdkSats} sats\n"
                 + $"Ledger balance: {ledgerSats} sats"
                 + (baseline != 0 ? $" (including baseline {baseline} sats)" : string.Empty)
                 + $"\nDiscrepancy:    {discrepancySats:+#;-#;0} sats\n\n"
                 + $"This discrepancy has persisted for at least {(int)(ReconciliationInterval * ConsecutiveFailuresRequired).TotalMinutes} minutes. "
                 + $"Manual investigation is required.";

        var sender = await _emailSenderFactory.GetEmailSender(storeId).ConfigureAwait(false);
        sender.SendEmail(alertAddress, subject, body);
        _logger.LogWarning(
            "Store {StoreId}: sent balance reconciliation alert, discrepancy {Discrepancy} sats",
            storeId, discrepancySats);
    }
}
