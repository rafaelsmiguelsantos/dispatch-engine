using Dispatch.Domain;

namespace Dispatch.Simulator;

/// <summary>
/// A synthetic evening. The same values always produce the same orders, couriers and answers, so a
/// scenario is all it takes to repeat a run.
/// </summary>
internal sealed record Scenario
{
    public int Seed { get; init; } = 1;

    public int Couriers { get; init; } = 300;

    public int Stores { get; init; } = 60;

    public int OrdersPerHour { get; init; } = 700;

    /// <summary>For how long orders arrive. The run goes on until they are delivered.</summary>
    public int Minutes { get; init; } = 60;

    /// <summary>Side of the square city.</summary>
    public double CityKm { get; init; } = 8;

    /// <summary>Farthest customer from the store.</summary>
    public double MaxDeliveryKm { get; init; } = 3;

    public int MinPrepMinutes { get; init; } = 8;

    public int MaxPrepMinutes { get; init; } = 25;

    /// <summary>Offers accepted and declined, in percent. The rest is ignored until it expires.</summary>
    public int AcceptPercent { get; init; } = 85;

    public int DeclinePercent { get; init; } = 10;

    public void Validate()
    {
        Require(Couriers is > 0 and <= 10_000, "couriers must be between 1 and 10,000");
        Require(Stores > 0 && OrdersPerHour > 0 && Minutes > 0, "stores, orders and minutes must be positive");
        Require((long)OrdersPerHour * Minutes / 60 <= 20_000, "a scenario has at most 20,000 orders");
        Require(CityKm is > 0 and <= 100 && MaxDeliveryKm is > 0 and <= 100, "distances must be between 0 and 100 km");
        Require(MinPrepMinutes >= 0 && MaxPrepMinutes >= MinPrepMinutes, "preparation times are inverted");
        Require(AcceptPercent >= 0 && DeclinePercent >= 0 && AcceptPercent + DeclinePercent <= 100, "answers must add up to 100%");

        static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new ArgumentException($"Invalid scenario: {message}.");
            }
        }
    }
}

/// <summary>An order as the simulation knows it: the engine never hears about the customer.</summary>
internal readonly record struct SimulatedOrder(Order Order, DateTimeOffset PlacedAt, GeoPoint Customer);

/// <summary>Everything that does not depend on the policy, drawn before the run starts.</summary>
internal sealed class City
{
    public static readonly DateTimeOffset Opening = new(2026, 1, 1, 18, 0, 0, TimeSpan.Zero);

    private const double KmPerDegree = 111.2;
    private static readonly GeoPoint Center = new(-23.55, -46.63);

    private readonly Scenario _scenario;

    public City(Scenario scenario)
    {
        scenario.Validate();
        _scenario = scenario;
        var random = new Random(scenario.Seed);
        GeoPoint[] stores = [.. Enumerable.Range(0, scenario.Stores).Select(_ => RandomPoint(random))];
        Couriers = [.. Enumerable.Range(0, scenario.Couriers).Select(_ => RandomPoint(random))];

        List<SimulatedOrder> orders = [];
        double second = 0;
        while (true)
        {
            // Exponential gaps: orders arrive independently of each other, at a constant average rate.
            second += -Math.Log(1 - random.NextDouble()) * 3600 / scenario.OrdersPerHour;
            if (second >= scenario.Minutes * 60)
            {
                break;
            }

            DateTimeOffset placedAt = Opening.AddSeconds((int)second);
            int prepSeconds = random.Next(scenario.MinPrepMinutes * 60, (scenario.MaxPrepMinutes * 60) + 1);
            GeoPoint store = stores[random.Next(stores.Length)];
            var order = new Order(new OrderId(orders.Count + 1), store, placedAt.AddSeconds(prepSeconds));
            orders.Add(new SimulatedOrder(order, placedAt, RandomCustomer(random, store)));
        }

        Orders = orders;
    }

    /// <summary>Where each courier starts.</summary>
    public IReadOnlyList<GeoPoint> Couriers { get; }

    /// <summary>In arrival order, numbered from 1.</summary>
    public IReadOnlyList<SimulatedOrder> Orders { get; }

    /// <summary>
    /// What this courier says about this order, and after how long. It depends only on the pair, not
    /// on when the question comes: otherwise each policy would face different people.
    /// </summary>
    public (CourierAnswer Answer, TimeSpan Delay) AnswerOf(CourierId courier, OrderId order)
    {
        ulong hash = Mix(Mix(Mix((ulong)_scenario.Seed) ^ (ulong)courier.Value) ^ (ulong)order.Value);
        int percent = (int)(hash % 100);
        var delay = TimeSpan.FromSeconds(3 + (int)((hash >> 32) % 13)); // 3 to 15 seconds
        return percent < _scenario.AcceptPercent ? (CourierAnswer.Accept, delay)
            : percent < _scenario.AcceptPercent + _scenario.DeclinePercent ? (CourierAnswer.Decline, delay)
            : (CourierAnswer.Ignore, delay);
    }

    /// <summary>SplitMix64: spreads consecutive ids evenly. string.GetHashCode changes at every run.</summary>
    private static ulong Mix(ulong value)
    {
        value += 0x9E3779B97F4A7C15;
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
        return value ^ (value >> 31);
    }

    private static GeoPoint Offset(GeoPoint from, double eastKm, double northKm) => new(
        from.Latitude + (northKm / KmPerDegree),
        from.Longitude + (eastKm / (KmPerDegree * Math.Cos(from.Latitude * Math.PI / 180))));

    private GeoPoint RandomPoint(Random random) => Offset(
        Center, (random.NextDouble() - 0.5) * _scenario.CityKm, (random.NextDouble() - 0.5) * _scenario.CityKm);

    private GeoPoint RandomCustomer(Random random, GeoPoint store)
    {
        // The square root spreads the points evenly over the circle instead of crowding the center.
        double km = Math.Sqrt(random.NextDouble()) * _scenario.MaxDeliveryKm;
        double angle = random.NextDouble() * 2 * Math.PI;
        return Offset(store, km * Math.Cos(angle), km * Math.Sin(angle));
    }
}

internal enum CourierAnswer
{
    Accept,
    Decline,
    Ignore,
}
