using BTCPayServer.Plugins.Flint.Data;

namespace BTCPayServer.Plugins.Flint.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IInvoiceRecordStore"/> whose transitions match the EF implementation's, so the
/// client's behaviour can be tested without Postgres. <see cref="InvoiceRecordStoreContractTests"/> holds the
/// two to the same contract.
/// </summary>
/// <remarks>
/// <para>
/// Every method runs under one lock, so each compare-and-set is atomic as the EF store's conditional UPDATE is.
/// The startup reconciliation pass and the SDK event path settle and credit the same row concurrently by
/// design; unlocked, both could pass the same guard and both report that they made the change.
/// </para>
/// <para>
/// One deliberate difference: reads hand out the <em>live</em> stored rows, where EF returns detached copies,
/// so a record a caller holds changes under it when a later call settles or stamps that row. Tests rely on
/// this to edit a stored row in place (see <see cref="Records"/>). It is acceptable because no caller treats a
/// record it holds as the outcome of a transition — each acts on what the compare-and-set returns — and a
/// concurrent double credit is stopped by BTCPay's <c>Payments</c> primary key, which the credit gateway's
/// insert collides on, not by the record's fields.
/// </para>
/// </remarks>
public sealed class InMemoryInvoiceRecordStore : IInvoiceRecordStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, InvoiceRecord> _records = [];

    /// <summary>Thrown by <see cref="AddAsync"/> when set, to exercise the persistence-failure path.</summary>
    public Exception? FailAddWith { get; set; }

    /// <summary>
    /// Payment hashes whose <see cref="SettleAsync"/> throws, to exercise the per-invoice failure path.
    /// </summary>
    /// <remarks>
    /// A store-level hook rather than an SDK-level one, deliberately. <c>FindReceiveAsync</c> catches everything
    /// the SDK throws by design, so a failure injected there never reaches the reconciler's per-invoice
    /// <c>try/catch</c> — a test aimed at that catch has to fail somewhere the reconciler does not already
    /// swallow.
    /// </remarks>
    public HashSet<string> FailSettleFor { get; } = [];

    /// <summary>What a settle in <see cref="FailSettleFor"/> throws; an <see cref="InvalidOperationException"/> when unset.</summary>
    public Exception? FailSettleWith { get; set; }

    /// <summary>
    /// Thrown by <see cref="ListForReconciliationAsync"/> when set, to exercise the reconciler's isolation of
    /// the two walks.
    /// </summary>
    /// <remarks>
    /// The settlement walk and the credit walk read different queries of the same table, and the credit of money
    /// already received must not depend on the other query succeeding — a property that only a test which breaks
    /// one of them can pin.
    /// </remarks>
    public Exception? FailReconciliationListWith { get; set; }

    /// <summary>
    /// The cursors each <see cref="ListForReconciliationAsync"/> call received, in call order — so a test can
    /// see what resume position the pass actually handed to the next page.
    /// </summary>
    public List<InvoiceSettlementCursor?> ReconciliationCursors { get; } = [];

    /// <summary>A snapshot of the table, holding the live rows: a test that edits one edits the stored row.</summary>
    public IReadOnlyDictionary<string, InvoiceRecord> Records
    {
        get { lock (_gate) return new Dictionary<string, InvoiceRecord>(_records); }
    }

    public Task AddAsync(InvoiceRecord record, CancellationToken cancellationToken = default)
    {
        if (FailAddWith is not null)
            throw FailAddWith;
        lock (_gate)
        {
            if (!_records.TryAdd(record.PaymentHash, record))
                throw new InvalidOperationException($"Duplicate payment hash {record.PaymentHash}");
        }
        return Task.CompletedTask;
    }

    public Task<InvoiceRecord?> GetAsync(
        string storeId,
        string paymentHash,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            return Task.FromResult(record?.StoreId == storeId ? record : null);
        }
    }

    public Task<IReadOnlyList<InvoiceRecord>> ListAsync(
        string storeId,
        bool pendingOnly,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            IEnumerable<InvoiceRecord> query = _records.Values.Where(r => r.StoreId == storeId);
            if (pendingOnly)
                query = query.Where(r => r.Status is InvoiceRecordStatus.Unpaid && r.ExpiresAt > now);
            return Task.FromResult<IReadOnlyList<InvoiceRecord>>(
                query.OrderByDescending(r => r.CreatedAt).Skip(offset).Take(limit).ToList());
        }
    }

    public Task<IReadOnlyList<InvoiceRecord>> ListForReconciliationAsync(
        string storeId,
        DateTimeOffset settleableFrom,
        InvoiceSettlementCursor? after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ReconciliationCursors.Add(after);
            if (FailReconciliationListWith is not null)
                throw FailReconciliationListWith;

            IEnumerable<InvoiceRecord> query = _records.Values
                .Where(r => r.StoreId == storeId
                            && r.Status is not InvoiceRecordStatus.Paid
                            && r.ExpiresAt > settleableFrom);

            if (after is not null)
            {
                query = query.Where(r => r.ExpiresAt > after.ExpiresAt
                                         || (r.ExpiresAt == after.ExpiresAt
                                             && string.Compare(r.PaymentHash, after.PaymentHash,
                                                 StringComparison.Ordinal) > 0));
            }

            return Task.FromResult<IReadOnlyList<InvoiceRecord>>(query
                .OrderBy(r => r.ExpiresAt)
                .ThenBy(r => r.PaymentHash, StringComparer.Ordinal)
                .Take(limit)
                .ToList());
        }
    }

    public Task<bool> TryRecordSdkPaymentIdAsync(
        string storeId,
        string paymentHash,
        string sdkPaymentId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            if (record is null || record.StoreId != storeId ||
                record.Status is InvoiceRecordStatus.Paid || record.SdkPaymentId is not null)
            {
                return Task.FromResult(false);
            }

            record.SdkPaymentId = sdkPaymentId;
            return Task.FromResult(true);
        }
    }

    public Task<InvoiceSettlementResult> SettleAsync(
        string storeId,
        string paymentHash,
        string sdkPaymentId,
        long amountReceivedMsat,
        string? preimage,
        DateTimeOffset settledAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sdkPaymentId);
        ArgumentOutOfRangeException.ThrowIfNegative(amountReceivedMsat);
        if (FailSettleFor.Contains(paymentHash))
            throw FailSettleWith ?? new InvalidOperationException($"settle failure injected for {paymentHash}");

        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            if (record is null || record.StoreId != storeId)
                return Task.FromResult(new InvoiceSettlementResult(InvoiceSettlementOutcome.NotFound, null));

            if (record.Status is InvoiceRecordStatus.Paid)
            {
                // A replay: backfill only what is missing. The amount and the settlement time belong to
                // whoever settled it first, because that is what BTCPay has already been told.
                record.SdkPaymentId ??= sdkPaymentId;
                record.Preimage ??= preimage;
                return Task.FromResult(
                    new InvoiceSettlementResult(InvoiceSettlementOutcome.AlreadySettled, record));
            }

            // Unpaid or cancelled alike: a cancelled invoice is still payable on Spark.
            record.Status = InvoiceRecordStatus.Paid;
            record.SdkPaymentId = sdkPaymentId;
            record.AmountReceivedMsat = amountReceivedMsat;
            record.Preimage = preimage ?? record.Preimage;
            record.SettledAt = settledAt;
            return Task.FromResult(new InvoiceSettlementResult(InvoiceSettlementOutcome.Settled, record));
        }
    }

    public Task<bool> MarkCreditedAsync(
        string storeId,
        string paymentHash,
        DateTimeOffset creditedAt,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            if (record is null || record.StoreId != storeId ||
                record.Status is not InvoiceRecordStatus.Paid || record.CreditedAt is not null)
            {
                return Task.FromResult(false);
            }

            record.CreditedAt = creditedAt;
            return Task.FromResult(true);
        }
    }

    public Task<bool> MarkCreditAbandonedAsync(
        string storeId,
        string paymentHash,
        DateTimeOffset abandonedAt,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            if (record is null || record.StoreId != storeId || record.Status is not InvoiceRecordStatus.Paid ||
                record.CreditedAt is not null || record.CreditAbandonedAt is not null)
            {
                return Task.FromResult(false);
            }

            record.CreditAbandonedAt = abandonedAt;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<string>> ListStoreIdsAwaitingCreditAsync(
        DateTimeOffset settledFrom,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<string>>(_records.Values
                .Where(r => AwaitingCredit(r, settledFrom))
                .Select(r => r.StoreId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(storeId => storeId, StringComparer.Ordinal)
                .Take(limit)
                .ToList());
        }
    }

    public Task<IReadOnlyList<InvoiceRecord>> ListUncreditedAsync(
        string storeId,
        DateTimeOffset settledFrom,
        InvoiceReconciliationCursor? after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IEnumerable<InvoiceRecord> query = _records.Values
                .Where(r => r.StoreId == storeId && AwaitingCredit(r, settledFrom));

            if (after is not null)
            {
                query = query.Where(r => r.CreatedAt > after.CreatedAt
                                         || (r.CreatedAt == after.CreatedAt
                                             && string.Compare(r.PaymentHash, after.PaymentHash,
                                                 StringComparison.Ordinal) > 0));
            }

            return Task.FromResult<IReadOnlyList<InvoiceRecord>>(query
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.PaymentHash, StringComparer.Ordinal)
                .Take(limit)
                .ToList());
        }
    }

    public Task<bool> CancelAsync(string storeId, string paymentHash, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var record = _records.GetValueOrDefault(paymentHash);
            if (record is null || record.StoreId != storeId || record.Status is not InvoiceRecordStatus.Unpaid)
                return Task.FromResult(false);

            record.Status = InvoiceRecordStatus.Expired;
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// The uncredited predicate, shared by both listings so they cannot drift apart the way the EF store's two
    /// <c>Where</c> clauses could not.
    /// </summary>
    private static bool AwaitingCredit(InvoiceRecord record, DateTimeOffset settledFrom) =>
        record.Status is InvoiceRecordStatus.Paid
        && record.CreditedAt is null
        && record.CreditAbandonedAt is null
        && record.SettledAt > settledFrom;

    public void Seed(InvoiceRecord record)
    {
        lock (_gate)
            _records[record.PaymentHash] = record;
    }
}
