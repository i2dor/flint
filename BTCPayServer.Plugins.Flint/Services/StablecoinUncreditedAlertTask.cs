using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.HostedServices;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// Alerts the merchant to USDC/USDT payments that reached the wallet but are on no invoice, and closes each alert
/// once the payment is credited (<see cref="IStablecoinConversionReporter.ReportUncreditedPaymentsAsync"/>).
/// </summary>
/// <remarks>
/// Its own periodic task rather than a step of <see cref="StablecoinReconciliationTask"/>: the credit pass never
/// waits on the collector, so a collector that is slow or down cannot hold a credit back. It reads what the credit
/// pass left behind in the quote table and nothing else.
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
            _logger.LogInformation("Sent {Sent} alert(s) about USDC/USDT payments in the wallet but not on their invoice", sent);
    }
}
