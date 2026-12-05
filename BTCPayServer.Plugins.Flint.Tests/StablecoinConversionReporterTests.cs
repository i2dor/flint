using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Flint;
using BTCPayServer.Plugins.Flint.Data;
using BTCPayServer.Plugins.Flint.Sdk;
using BTCPayServer.Plugins.Flint.Services;
using BTCPayServer.Plugins.Flint.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The conversion reporter's two load-bearing behaviours: it alerts once per status transition (via the quote's
/// persisted last-alerted status), and a collector that is down never throws out of it, so the invoice history is
/// still written and - crucially - the caller's settlement is never disturbed.
/// </summary>
public class StablecoinConversionReporterTests
{
    private const string StoreId = "store-1";

    private static StablecoinQuote NewQuote(string id = "q1") => new()
    {
        Id = id,
        StoreId = StoreId,
        InvoiceId = "inv1",
        PaymentMethodId = "USDT-CrossChain",
        Chain = "tron",
        Asset = "USDT",
        DepositAddress = "TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ",
        DepositBaseUnits = "10080000",
        AskedBaseUnits = "10080000",
        PaymentRequest = "tron:TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ",
        RefundAddress = "TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ",
        DueAmount = 10m,
        ExpectedReceivedBaseUnits = "10000",
        DestinationAsset = "BTC",
        ServiceFeeBaseUnits = "0"
    };

    private static SparkConversionState Conversion(SparkConversionStatus status, string? refundTx = null) =>
        new(SparkCrossChainProvider.Orchestra, status, ProviderQuoteId: "orch-1",
            Chain: "tron", Asset: "USDT", ExternalTxHash: "0xpayer", RefundTxHash: refundTx);

    private static StablecoinConversionReporter Reporter(
        InMemoryStablecoinQuoteStore quotes,
        FakeStablecoinInvoiceGateway invoices,
        SparkServerSettings? settings,
        IHttpClientFactory httpClientFactory) =>
        new(
            _ => Task.FromResult(settings),
            httpClientFactory,
            invoices,
            quotes,
            TimeProvider.System,
            NullLogger<StablecoinConversionReporter>.Instance);

    private static IHttpClientFactory UnusedHttp() =>
        new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("collector down");
    }

    private static IHttpClientFactory ThrowingHttp()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(StablecoinConversionReporter.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ThrowingHandler());
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    /// <summary>Returns 500 for the first <see cref="FailFirst"/> calls, then 200, counting every call.</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int FailFirst { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = ++Calls;
            return Task.FromResult(new HttpResponseMessage(n <= FailFirst ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
        }
    }

    private static IHttpClientFactory HttpWith(HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddHttpClient(StablecoinConversionReporter.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    [Fact]
    public async Task It_alerts_once_per_transition_and_the_refund_names_the_tx()
    {
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var quote = NewQuote();
        await quotes.AddAsync(quote);
        // No collector configured: the history line and persisted status still happen; only the Telegram send is skipped.
        var reporter = Reporter(quotes, invoices, new SparkServerSettings(), UnusedHttp());

        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.RefundNeeded));
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.RefundNeeded));

        // The second pass on the same status is a no-op: one line, not two.
        Assert.Single(invoices.Logs);
        Assert.Contains("RefundNeeded", invoices.Logs[0].Message);

        // A normal completion is never alerted.
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Completed));
        Assert.Single(invoices.Logs);

        // The transition to Refunded is the second alert, and it records the return tx (status line + refund note).
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Refunded, refundTx: "0xrefund"));
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Refunded, refundTx: "0xrefund"));
        Assert.Equal(3, invoices.Logs.Count);
        Assert.Contains(invoices.Logs, l => l.Message.Contains("Refunded"));
        Assert.Contains(invoices.Logs, l => l.Message.Contains("0xrefund"));
    }

    [Fact]
    public async Task A_collector_that_throws_never_throws_out_of_observe_and_still_records_history()
    {
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var quote = NewQuote();
        await quotes.AddAsync(quote);
        var settings = new SparkServerSettings
        {
            SecurityCollectorUrl = "http://collector.invalid",
            SecurityEventSecret = new string('a', 64)
        };
        var reporter = Reporter(quotes, invoices, settings, ThrowingHttp());

        // The collector POST throws; ObserveAsync must still complete, and the invoice history must still be written.
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Failed));

        Assert.Single(invoices.Logs);
        Assert.Contains("Failed", invoices.Logs[0].Message);
    }

    [Fact]
    public async Task The_test_alert_is_false_without_a_configured_collector()
    {
        var reporter = Reporter(
            new InMemoryStablecoinQuoteStore(), new FakeStablecoinInvoiceGateway(), new SparkServerSettings(), UnusedHttp());

        Assert.False(await reporter.SendTestAlertAsync(StoreId));
    }

    [Fact]
    public async Task A_collector_down_at_first_sends_on_a_later_poll_without_a_duplicate_log()
    {
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var quote = NewQuote();
        await quotes.AddAsync(quote);
        var settings = new SparkServerSettings
        {
            SecurityCollectorUrl = "http://collector.invalid",
            SecurityEventSecret = new string('a', 64)
        };
        var handler = new CountingHandler { FailFirst = 1 };
        var reporter = Reporter(quotes, invoices, settings, HttpWith(handler));

        // Poll 1: the invoice log is written, the collector POST gets a 500, LastSentStatus stays unset.
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Failed));
        // Poll 2: a fresh read of the quote (as the settlement path does each poll); the collector now answers 2xx.
        var afterFirst = (await quotes.ListForInvoiceAsync("inv1")).Single();
        await reporter.ObserveAsync(StoreId, afterFirst, Conversion(SparkConversionStatus.Failed));

        Assert.Equal(2, handler.Calls);   // the send was retried on the second poll
        Assert.Single(invoices.Logs);     // the invoice log was written once, not duplicated by the retry
        var settled = (await quotes.ListForInvoiceAsync("inv1")).Single();
        Assert.Equal("Failed", settled.LastSentStatus);   // advanced only once the collector acknowledged
    }
}
