using System.Collections.Concurrent;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Tests.Shared;

internal sealed class RecordingListener : IRoundListener
{
    public ConcurrentQueue<Exception> Failures { get; } = new();

    public int Offered { get; private set; }

    public RoundReport Last { get; private set; }

    public void RoundDecided(in RoundReport report)
    {
        Offered += report.Offered;
        Last = report;
    }

    public void RoundFailed(Exception exception) => Failures.Enqueue(exception);
}

/// <summary>Breaks a real store on demand, before or after the operation takes effect.</summary>
internal sealed class FlakyStore(IOfferStore inner) : IOfferStore
{
    /// <summary>The next call fails and nothing is saved.</summary>
    public bool FailBefore { get; set; }

    /// <summary>The next call saves and then fails, like a connection lost while the answer travels.</summary>
    public bool FailAfter { get; set; }

    /// <summary>Runs when the offers are saved but whoever asked for it does not know yet.</summary>
    public Func<Task>? OnCreated { get; set; }

    public Func<Task>? BeforeSavingOrder { get; set; }

    public ValueTask<SavedOrder> AddOrderAsync(Order order, CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            await (BeforeSavingOrder?.Invoke() ?? Task.CompletedTask);
            return await inner.AddOrderAsync(order, cancellationToken);
        });

    public ValueTask<CourierOffer?> FindByCourierAsync(CourierId courier, CancellationToken cancellationToken) =>
        RunAsync(() => inner.FindByCourierAsync(courier, cancellationToken));

    public ValueTask<ActiveCommitments> LoadActiveAsync(CancellationToken cancellationToken) =>
        RunAsync(() => inner.LoadActiveAsync(cancellationToken));

    public ValueTask<ActiveCommitments> LookUpAsync(
        IReadOnlyCollection<OrderId> orders, IReadOnlyCollection<CourierId> couriers, CancellationToken cancellationToken) =>
        RunAsync(() => inner.LookUpAsync(orders, couriers, cancellationToken));

    public ValueTask<CancelResult> CancelOrderAsync(
        OrderId id, string owner, DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(() => inner.CancelOrderAsync(id, owner, now, cancellationToken));

    public ValueTask<IReadOnlySet<OfferId>> CreateAsync(
        ReadOnlyMemory<Offer> offers, DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(async () =>
        {
            IReadOnlySet<OfferId> created = await inner.CreateAsync(offers, now, cancellationToken);
            await (OnCreated?.Invoke() ?? Task.CompletedTask);
            return created;
        });

    public ValueTask<OfferResult> ChangeAsync(
        OfferId id, Func<Offer, OfferResult> change, DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(() => inner.ChangeAsync(id, change, now, cancellationToken));

    public ValueTask<IReadOnlyList<Offer>> ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        RunAsync(() => inner.ExpireAsync(now, cancellationToken));

    private async ValueTask<T> RunAsync<T>(Func<ValueTask<T>> operation)
    {
        if (FailBefore)
        {
            FailBefore = false;
            throw new InvalidOperationException("Store unavailable.");
        }

        T result = await operation();
        if (FailAfter)
        {
            FailAfter = false;
            throw new InvalidOperationException("Answer lost.");
        }

        return result;
    }
}
