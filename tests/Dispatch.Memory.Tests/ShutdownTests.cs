using System.Runtime.CompilerServices;
using Dispatch.Adapters.Telemetry;
using Dispatch.Application;
using Dispatch.Domain;
using Dispatch.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Dispatch.Memory.Tests;

/// <summary>Memory tests no. 5 (disposed services are collected) and 7 (clean shutdown), on the real host.</summary>
public sealed class ShutdownTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Services_are_collected_after_the_host_is_disposed()
    {
        (string Name, WeakReference Service)[] services = await RunAndDisposeAsync();

        // Finalizers may hold an object for one more collection.
        for (int i = 0; i < 10 && services.Any(item => item.Service.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(20, Token);
        }

        Assert.Empty(services.Where(item => item.Service.IsAlive).Select(item => item.Name));
    }

    [Fact]
    public async Task Stopping_disposes_every_timer_and_leaves_no_task_behind()
    {
        var clock = new CountingClock();
        Task[] loops;
        await using (var engine = new Engine(clock))
        {
            await engine.StartAsync();
            await engine.WorkAsync();
            loops = [.. engine.Services.GetServices<IHostedService>().OfType<BackgroundService>().Select(worker => worker.ExecuteTask!)];
            Assert.Equal(4, loops.Length);
            Assert.DoesNotContain(loops, loop => loop.IsCompleted);
            Assert.InRange(clock.Active, 3, 10); // one per periodic loop, plus the budget of a round in progress
        }

        Assert.All(loops, loop => Assert.True(loop.IsCompleted));
        Assert.DoesNotContain(loops, loop => loop.IsFaulted);
        Assert.True(clock.Created > 3, "no round created a budget");
        Assert.Equal(0, clock.Active);
    }

    // Not inlined: a local variable of the test itself would keep the host alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(string, WeakReference)[]> RunAndDisposeAsync()
    {
        await using var engine = new Engine(TimeProvider.System);
        await engine.StartAsync();
        await engine.WorkAsync();
        return
        [
            Track<RoundScheduler>(),
            Track<OfferService>(),
            Track<PendingOrders>(),
            Track<IPositionStore>(),
            Track<PositionIngestion>(),
            Track<IOfferStore>(),
            Track<EngineMetrics>(),
        ];

        (string, WeakReference) Track<T>()
            where T : class => (typeof(T).Name, new WeakReference(engine.Services.GetRequiredService<T>()));
    }

    /// <summary>Started as in production. WebApplicationFactory would keep references of its own.</summary>
    private sealed class Engine(TimeProvider clock) : IAsyncDisposable
    {
        private readonly WebApplication _app = EngineHost.Create(
            [
                "--Kestrel:Endpoints:Http:Url=http://127.0.0.1:0",
                "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
                "--Logging:LogLevel:Default=Warning",
            ],
            services =>
            {
                services.AddSingleton(clock);
                services.AddSingleton(new RoundOptions { Interval = TimeSpan.FromMilliseconds(20) });
            });

        public IServiceProvider Services => _app.Services;

        public Task StartAsync() => _app.StartAsync(Token);

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync(Token);
            await _app.DisposeAsync();
        }

        /// <summary>Lives long enough to send an offer, so that every loop has really run.</summary>
        public async Task WorkAsync()
        {
            var store = new GeoPoint(-23.55, -46.63);
            DateTimeOffset now = clock.GetUtcNow();
            await Services.GetRequiredService<OrderIntake>().PlaceAsync(new Order(new OrderId(1), store, now), Token);
            await Services.GetRequiredService<PositionIngestion>()
                .EnqueueAsync(new PositionUpdate(new CourierId(1), 1, 1, store, now), Token);
            OfferService offers = Services.GetRequiredService<OfferService>();
            while (await offers.FindCurrentAsync(new CourierId(1), Token) is null)
            {
                await Task.Delay(5, Token);
            }
        }
    }

    /// <summary>Real time, but it knows how many timers nobody has disposed yet.</summary>
    private sealed class CountingClock : TimeProvider
    {
        private int _active;
        private int _created;

        public int Active => Volatile.Read(ref _active);

        public int Created => Volatile.Read(ref _created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _created);
            Interlocked.Increment(ref _active);
            return new CountedTimer(this, base.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class CountedTimer(CountingClock owner, ITimer inner) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                Release();
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Release();
                return inner.DisposeAsync();
            }

            private void Release()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._active);
                }
            }
        }
    }
}
