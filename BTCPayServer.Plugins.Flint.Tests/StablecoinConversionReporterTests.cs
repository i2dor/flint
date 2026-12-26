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
        IHttpClientFactory httpClientFactory,
        TimeProvider? time = null,
        IStablecoinAlertState? alertState = null,
        IStablecoinLateQuoteLog? lateQuotes = null) =>
        new(
            _ => Task.FromResult(settings),
            httpClientFactory,
            invoices,
            quotes,
            alertState ?? new InMemoryStablecoinAlertState { AlertsSince = DateTimeOffset.MinValue },
            time ?? TimeProvider.System,
            NullLogger<StablecoinConversionReporter>.Instance,
            lateQuotes);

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

    /// <summary>
    /// Answers nothing for the first <see cref="StallFirst"/> calls, until the client gives up on them as a slow
    /// collector makes it; then 200. Counts every call and keeps every body.
    /// </summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int StallFirst { get; init; }
        public System.Collections.Generic.List<string> Bodies { get; } = [];
        public string? LastBody => Bodies.LastOrDefault();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = ++Calls;
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            if (n <= StallFirst)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>A client over <paramref name="handler"/> that times out as the plugin's does, only sooner.</summary>
    private static IHttpClientFactory HttpWith(HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddHttpClient(StablecoinConversionReporter.HttpClientName, c => c.Timeout = TimeSpan.FromMilliseconds(200))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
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
    public async Task A_collector_that_times_out_at_first_sends_on_a_later_poll_without_a_duplicate_log()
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
        var handler = new CountingHandler { StallFirst = 1 };
        var reporter = Reporter(quotes, invoices, settings, HttpWith(handler));

        // Poll 1: the invoice log is written, the collector POST times out - which HttpClient reports as a
        // cancellation nobody asked for - and LastSentStatus stays unset. Nothing is thrown at the settlement path.
        await reporter.ObserveAsync(StoreId, quote, Conversion(SparkConversionStatus.Failed));
        // Poll 2: a fresh read of the quote (as the settlement path does each poll); the collector now answers 2xx.
        var afterFirst = (await quotes.ListForInvoiceAsync("inv1")).Single();
        await reporter.ObserveAsync(StoreId, afterFirst, Conversion(SparkConversionStatus.Failed));

        Assert.Equal(2, handler.Calls);   // the send was retried on the second poll
        Assert.Single(invoices.Logs);     // the invoice log was written once, not duplicated by the retry
        var settled = (await quotes.ListForInvoiceAsync("inv1")).Single();
        Assert.Equal("Failed", settled.LastSentStatus);   // advanced only once the collector acknowledged
    }

    private static readonly SparkServerSettings AlertSettings = new()
    {
        SecurityCollectorUrl = "http://collector.invalid",
        SecurityEventSecret = new string('a', 64)
    };

    private static async Task SettleAsync(InMemoryStablecoinQuoteStore quotes, StablecoinQuote quote, DateTimeOffset at)
    {
        await quotes.AddAsync(quote);
        await quotes.TrySettleAsync(quote.Id, new StablecoinSettlement($"pay-{quote.Id}", null, null, null, null, null, at));
    }

    /// <summary>A settled quote for its own open invoice, as the alert pass finds one still waiting.</summary>
    private static async Task<StablecoinQuote> WaitingAsync(
        InMemoryStablecoinQuoteStore quotes, FakeStablecoinInvoiceGateway invoices, string id, string invoiceId, DateTimeOffset settledAt)
    {
        var quote = NewQuote(id);
        quote.InvoiceId = invoiceId;
        invoices.Add(invoiceId, StoreId, 10m);
        await SettleAsync(quotes, quote, settledAt);
        return quote;
    }

    private static StubTimeProvider Noon() => new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

    private static StablecoinLateQuoteEntry Late(DateTimeOffset at, string rule, bool open, decimal delivered, decimal arrival) => new()
    {
        SettledAt = at,
        StoreId = "4JtNnB6pX2yQwR8sL1mK9vC3zF7hD5aE0gU",
        Asset = "USDC",
        Rule = rule,
        InvoiceOpen = open,
        MinutesAfterQuote = 8.5m,
        DeliveredPercent = delivered,
        ArrivalUsdPerBtc = arrival,
        InvoiceUsdPerBtc = 100_000m,
        QuoteUsdPerBtc = 99_800m
    };

    [Fact]
    public async Task The_late_payments_of_a_day_are_summarised_once_the_next_day_with_no_id_and_no_message_for_an_empty_day()
    {
        var time = new StubTimeProvider(new DateTimeOffset(2026, 12, 27, 0, 5, 0, TimeSpan.Zero));
        var log = new InMemoryStablecoinLateQuoteLog();
        var storeId = Late(time.GetUtcNow(), "", false, 0m, 0m).StoreId;
        await log.AppendAsync(Late(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), StablecoinLateQuoteRule.Middle, true, 99.31m, 97_000m));
        await log.AppendAsync(Late(new DateTimeOffset(2026, 12, 26, 23, 0, 0, TimeSpan.Zero), StablecoinLateQuoteRule.Value, false, 100m, 100_120m));
        var settings = new SparkServerSettings
        {
            SecurityCollectorUrl = AlertSettings.SecurityCollectorUrl,
            SecurityEventSecret = AlertSettings.SecurityEventSecret,
            SecuritySiteMap = new() { [storeId] = "btcfactura" }
        };
        var handler = new CountingHandler();
        var reporter = Reporter(new InMemoryStablecoinQuoteStore(), new FakeStablecoinInvoiceGateway(), settings,
            HttpWith(handler), time, lateQuotes: log);

        Assert.True(await reporter.ReportLateQuoteDailyAsync());
        Assert.False(await reporter.ReportLateQuoteDailyAsync());

        Assert.Equal(1, handler.Calls);
        using var sent = System.Text.Json.JsonDocument.Parse(handler.LastBody!);
        Assert.Equal(StablecoinConversionAlert.TypeLateQuoteDaily, sent.RootElement.GetProperty("type").GetString());
        Assert.Equal("info", sent.RootElement.GetProperty("severity").GetString());
        var detail = sent.RootElement.GetProperty("detail");
        Assert.Equal("2026-12-26", detail.GetProperty("day").GetString());
        Assert.Equal("2", detail.GetProperty("late").GetString());
        Assert.Equal("1", detail.GetProperty("middle").GetString());
        Assert.Equal("1", detail.GetProperty("value").GetString());
        Assert.Equal("1", detail.GetProperty("after_invoice_expiry").GetString());
        Assert.Equal("-3.00,+0.12", detail.GetProperty("btc_move_pct").GetString());
        Assert.Equal("99.31,100.00", detail.GetProperty("delivered_pct").GetString());
        Assert.Equal("btcfactura:2", detail.GetProperty("by_store").GetString());
        Assert.DoesNotContain(storeId, handler.LastBody);

        // The next day had none: nothing is sent, and the day is recorded as done.
        time.Advance(TimeSpan.FromDays(1));
        Assert.False(await reporter.ReportLateQuoteDailyAsync());
        Assert.Equal(1, handler.Calls);
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero), log.LastSummaryDay);
    }

    [Fact]
    public async Task A_daily_summary_the_collector_did_not_take_is_sent_on_a_later_pass()
    {
        var time = new StubTimeProvider(new DateTimeOffset(2026, 12, 27, 0, 5, 0, TimeSpan.Zero));
        var log = new InMemoryStablecoinLateQuoteLog();
        await log.AppendAsync(Late(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero), StablecoinLateQuoteRule.Middle, true, 100m, 99_000m));
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();

        Assert.False(await Reporter(quotes, invoices, AlertSettings, ThrowingHttp(), time, lateQuotes: log).ReportLateQuoteDailyAsync());
        Assert.Null(log.LastSummaryDay);

        var handler = new CountingHandler();
        Assert.True(await Reporter(quotes, invoices, AlertSettings, HttpWith(handler), time, lateQuotes: log).ReportLateQuoteDailyAsync());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_payment_left_uncredited_is_alerted_once_even_after_a_restart_and_its_late_credit_closes_the_alert()
    {
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var quote = await WaitingAsync(quotes, invoices, "3f9c2a7e5b1d4c8e9a0b6d2f7e1c4a5b", "7Hq2LmXk9PzR4tYv1NcB3w", time.GetUtcNow());
        var handler = new CountingHandler();
        var http = HttpWith(handler);

        time.Advance(StablecoinPaymentService.UncreditedNoticeAfter - TimeSpan.FromMinutes(1));
        await Reporter(quotes, invoices, AlertSettings, http, time).ReportUncreditedPaymentsAsync();
        Assert.Equal(0, handler.Calls);

        time.Advance(TimeSpan.FromMinutes(2));
        var reporter = Reporter(quotes, invoices, AlertSettings, http, time);
        await reporter.ReportUncreditedPaymentsAsync();
        await reporter.ReportUncreditedPaymentsAsync();
        // A restarted server: a new reporter over the same database.
        await Reporter(quotes, invoices, AlertSettings, http, time).ReportUncreditedPaymentsAsync();

        Assert.Equal(1, handler.Calls);
        var alert = handler.LastBody!;
        Assert.Contains("\"type\":\"stablecoin_payment_uncredited\"", alert);
        Assert.Contains("\"severity\":\"critical\"", alert);
        Assert.Contains("\"store\":\"store-1\"", alert);
        Assert.Contains("\"ref\":\"7Hq2...cB3w\"", alert);
        Assert.Contains("\"amount\":\"10 USDT\"", alert);
        Assert.Contains("\"age_min\":\"16\"", alert);
        Assert.DoesNotContain(quote.InvoiceId, alert);
        Assert.DoesNotContain(quote.Id, alert);
        Assert.DoesNotContain(quote.DepositAddress, alert);

        time.Advance(TimeSpan.FromMinutes(14));
        await quotes.TryMarkCreditedAsync(quote.Id, time.GetUtcNow());
        await reporter.ReportUncreditedPaymentsAsync();
        await reporter.ReportUncreditedPaymentsAsync();

        Assert.Equal(2, handler.Calls);
        var closing = handler.LastBody!;
        Assert.Contains("\"type\":\"stablecoin_payment_uncredited_closed\"", closing);
        Assert.Contains("\"severity\":\"warning\"", closing);
        Assert.Contains("\"closed\":\"credited\"", closing);
        Assert.Contains("\"ref\":\"7Hq2...cB3w\"", closing);
        Assert.Contains("\"age_min\":\"30\"", closing);
        Assert.DoesNotContain(quote.InvoiceId, closing);
        Assert.DoesNotContain(quote.Id, closing);
    }

    [Fact]
    public async Task An_open_alert_closes_once_when_a_person_settles_the_invoice_or_the_retry_gives_up()
    {
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        await WaitingAsync(quotes, invoices, "q-settled", "inv-settled", time.GetUtcNow());
        await WaitingAsync(quotes, invoices, "q-open", "inv-open", time.GetUtcNow());
        var handler = new CountingHandler();
        var reporter = Reporter(quotes, invoices, AlertSettings, HttpWith(handler), time);
        time.Advance(StablecoinPaymentService.UncreditedNoticeAfter + TimeSpan.FromMinutes(1));
        Assert.Equal(2, await reporter.ReportUncreditedPaymentsAsync());

        // Recorded by hand in BTCPay: the payment is still on no invoice, but nobody is waiting on it any more.
        invoices.Invoices["inv-settled"].Settled = true;
        Assert.Equal(1, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Contains("\"closed\":\"invoice_settled\"", handler.LastBody!);
        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());

        // The other one is never credited: the retry stops at its horizon, and so does the alert.
        time.Advance(StablecoinPaymentService.CreditRetryHorizon);
        Assert.Equal(1, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Contains("\"type\":\"stablecoin_payment_uncredited_closed\"", handler.LastBody!);
        Assert.Contains("\"closed\":\"retry_stopped\"", handler.LastBody!);
        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task The_first_pass_counts_the_payments_already_waiting_in_one_message_instead_of_alerting_each()
    {
        // Installing the alerts on a server with old uncredited payments must not page a burst of critical alerts.
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        await WaitingAsync(quotes, invoices, "q-hour", "inv-hour", time.GetUtcNow().AddHours(-1));
        await WaitingAsync(quotes, invoices, "q-days", "inv-days", time.GetUtcNow().AddDays(-6));
        await WaitingAsync(quotes, invoices, "q-past", "inv-past", time.GetUtcNow().AddDays(-8));
        var state = new InMemoryStablecoinAlertState();
        var handler = new CountingHandler { StallFirst = 1 };
        var http = HttpWith(handler);

        // The collector does not answer: nothing is recorded, so the count is tried again.
        Assert.Equal(0, await Reporter(quotes, invoices, AlertSettings, http, time, state).ReportUncreditedPaymentsAsync());
        Assert.Null(state.AlertsSince);

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await Reporter(quotes, invoices, AlertSettings, http, time, state).ReportUncreditedPaymentsAsync());
        var started = handler.LastBody!;
        Assert.Contains("\"type\":\"stablecoin_payment_alerts_started\"", started);
        Assert.Contains("\"waiting\":\"2\"", started);   // the one past the retry horizon is not waiting
        Assert.Contains("\"by_store\":\"store-1:2\"", started);
        Assert.Equal(time.GetUtcNow(), state.AlertsSince);

        // After a restart: no second count, and none of the counted payments is alerted on its own.
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, await Reporter(quotes, invoices, AlertSettings, http, time, state).ReportUncreditedPaymentsAsync());

        // A payment arriving after the start is alerted as usual.
        await WaitingAsync(quotes, invoices, "q-new", "inv-new", time.GetUtcNow());
        time.Advance(StablecoinPaymentService.UncreditedNoticeAfter + TimeSpan.FromMinutes(1));
        Assert.Equal(1, await Reporter(quotes, invoices, AlertSettings, http, time, state).ReportUncreditedPaymentsAsync());
        Assert.Contains("\"type\":\"stablecoin_payment_uncredited\"", handler.LastBody!);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task A_collector_that_times_out_costs_one_attempt_per_pass_throws_nothing_and_every_alert_still_goes_out()
    {
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        await WaitingAsync(quotes, invoices, "q1", "inv-1", time.GetUtcNow());
        await WaitingAsync(quotes, invoices, "q2", "inv-2", time.GetUtcNow());
        time.Advance(StablecoinPaymentService.UncreditedNoticeAfter + TimeSpan.FromMinutes(1));
        var handler = new CountingHandler { StallFirst = 1 };
        var reporter = Reporter(quotes, invoices, AlertSettings, HttpWith(handler), time);

        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(1, handler.Calls);
        Assert.Equal(2, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task One_pass_sends_at_most_its_limit_and_the_rest_go_on_the_next()
    {
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var waiting = StablecoinConversionReporter.MaxAlertsPerPass + 2;
        for (var i = 0; i < waiting; i++)
            await WaitingAsync(quotes, invoices, $"q{i}", $"inv-{i}", time.GetUtcNow());
        time.Advance(StablecoinPaymentService.UncreditedNoticeAfter + TimeSpan.FromMinutes(1));
        var handler = new CountingHandler();
        var reporter = Reporter(quotes, invoices, AlertSettings, HttpWith(handler), time);

        Assert.Equal(StablecoinConversionReporter.MaxAlertsPerPass, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(2, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(waiting, handler.Calls);
    }

    [Fact]
    public async Task A_part_paid_credit_is_alerted_once_as_critical_with_its_share_and_no_identifiers()
    {
        var time = Noon();
        var quotes = new InMemoryStablecoinQuoteStore();
        var invoices = new FakeStablecoinInvoiceGateway();
        var quote = await WaitingAsync(quotes, invoices, "3f9c2a7e5b1d4c8e9a0b6d2f7e1c4a5b", "7Hq2LmXk9PzR4tYv1NcB3w", time.GetUtcNow());
        time.Advance(TimeSpan.FromMinutes(3));
        // What the credit path leaves behind when it records a valued payment as a part-payment.
        await quotes.TryMarkCreditedAsync(quote.Id, time.GetUtcNow());
        await quotes.MarkConversionSentAsync(quote.Id, StablecoinConversionAlert.PartialDuePrefix + "9712");
        var handler = new CountingHandler();
        var reporter = Reporter(quotes, invoices, AlertSettings, HttpWith(handler), time);

        Assert.Equal(1, await reporter.ReportUncreditedPaymentsAsync());
        Assert.Equal(0, await reporter.ReportUncreditedPaymentsAsync());

        var alert = Assert.Single(handler.Bodies);
        Assert.Contains("\"type\":\"stablecoin_payment_credited_partially\"", alert);
        Assert.Contains("\"severity\":\"critical\"", alert);
        Assert.Contains("\"store\":\"store-1\"", alert);
        Assert.Contains("\"credited_pct\":\"97.12\"", alert);
        Assert.Contains("\"amount\":\"10 USDT\"", alert);
        Assert.Contains("\"age_min\":\"3\"", alert);
        Assert.Contains("\"ref\":\"7Hq2...cB3w\"", alert);
        Assert.DoesNotContain(quote.InvoiceId, alert);
        Assert.DoesNotContain(quote.Id, alert);
        Assert.DoesNotContain(quote.DepositAddress, alert);
    }
}
