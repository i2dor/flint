using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.HostedServices;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// Alerts the merchant to USDC/USDT payments that do not complete their order: on no invoice yet, or recorded as a
/// part-payment (<see cref="IStablecoinConversionReporter.ReportUncreditedPaymentsAsync"/>).
/// </summary>
/// <remarks>
/// Its own periodic task rather than a step of <see cref="StablecoinReconciliationTask"/>: the credit pass does not
/// wait on the collector for these alerts. It reads what the credit pass left behind in the quote table, and the
/// invoice state for an alert still open.
/// </remarks>
public class StablecoinUncreditedAlertTask : IPeriodicTask
{
    private readonly StablecoinPaymentService _service;
    private readonly IStablecoinConversionReporter _reporter;
    private readonly ILogger<StablecoinUncreditedAlertTask> _logger;

    public StablecoinUncreditedAlertTask(
        StablecoinPaymentService service,
        IStablecoinConversionReporter reporter,
        ILogger<StablecoinUncreditedAlertTask> logger)
    {
        _service = service;
        _reporter = reporter;
        _logger = logger;
    }

    public async Task Do(CancellationToken cancellationToken)
    {
        if (!_service.Available)
            return;

        var sent = await _reporter.ReportUncreditedPaymentsAsync(cancellationToken).ConfigureAwait(false);
        if (sent > 0)
            _logger.LogInformation("Sent {Sent} alert(s) about USDC/USDT payments that do not complete their order", sent);

        if (await _reporter.ReportLateQuoteDailyAsync(cancellationToken).ConfigureAwait(false))
            _logger.LogInformation("Sent the daily summary of USDC/USDT payments that settled after their quote");
    }
}
