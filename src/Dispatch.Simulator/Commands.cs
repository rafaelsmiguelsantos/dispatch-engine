using System.Globalization;
using Dispatch.Application;

namespace Dispatch.Simulator;

internal static class Commands
{
    private const string Usage = """
        Uso:
          (sem argumentos)         o cenário do artigo
          compare                  guloso e matching em várias noites
              --loads 800,1200,1600    pedidos por hora de cada carga
              --seeds 10             quantas noites por carga
          record <pasta>           roda uma noite e grava os eventos
              --policy matching      greedy ou matching
              --orders-per-hour 700
          replay <pasta>           repete a gravação, confere evento por evento e testa a outra política

        compare e record também aceitam --seed, --couriers, --stores, --minutes e
        --hold-minutes (quanto antes de ficar pronto o pedido entra nas rodadas; padrão 8).
        """;

    /// <summary>Returns the process exit code: 0 ok, 1 replay that did not match, 2 wrong usage.</summary>
    public static async Task<int> RunAsync(
        string[] args, TextWriter output, TextWriter errors, CancellationToken cancellationToken)
    {
        try
        {
            switch (args)
            {
                case []:
                    await ArticleScenario.WriteAsync(output, cancellationToken).ConfigureAwait(false);
                    return 0;
                case ["compare", .. string[] rest]:
                    await CompareAsync(new Arguments(rest), output, cancellationToken).ConfigureAwait(false);
                    return 0;
                case ["record", string folder, .. string[] rest]:
                    await RecordAsync(folder, new Arguments(rest), output, cancellationToken).ConfigureAwait(false);
                    return 0;
                case ["replay", string folder]:
                    return await ReplayAsync(folder, output, cancellationToken).ConfigureAwait(false);
                default:
                    errors.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException)
        {
            errors.WriteLine(exception.Message);
            return 2;
        }
    }

    private static async Task CompareAsync(Arguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        int[] loads = arguments.Numbers("--loads", 800, 1200, 1600);
        int seeds = arguments.Number("--seeds", 10);
        int hold = ReadHold(arguments);
        Scenario scenario = ReadScenario(arguments);
        arguments.EnsureAllRead();
        if (seeds == 0)
        {
            throw new ArgumentException("--seeds espera pelo menos 1");
        }

        output.WriteLine(Invariant(
            $"{scenario.Couriers} entregadores, {scenario.Stores} lojas, {scenario.Minutes} min de pedidos, antecedência de {hold} min, {seeds} noites por carga. Tempos em minutos."));
        output.WriteLine();
        output.WriteLine(
            "| Pedidos/h | Política | Comida esperando (média) | Comida esperando (p95) | Espera do entregador (média) | Entregues | Noites melhores |");
        output.WriteLine("|---:|---|---:|---:|---:|---:|---:|");
        foreach (int load in loads)
        {
            Pair[] evenings = await Comparison
                .RunAsync(scenario with { OrdersPerHour = load }, hold, seeds, cancellationToken)
                .ConfigureAwait(false);
            int matchingWins = evenings.Count(evening => evening.Matching.MeanFoodWait < evening.Greedy.MeanFoodWait);
            int greedyWins = evenings.Count(evening => evening.Greedy.MeanFoodWait < evening.Matching.MeanFoodWait);
            WriteRow(load, "Guloso", [.. evenings.Select(evening => evening.Greedy)], greedyWins);
            WriteRow(load, "Matching", [.. evenings.Select(evening => evening.Matching)], matchingWins);
        }

        void WriteRow(int load, string name, SimulationReport[] reports, int wins) => output.WriteLine(Invariant(
            $"| {load} | {name} | {reports.Average(report => report.MeanFoodWait) / 60:F2} | {reports.Average(report => report.FoodWaitP95) / 60:F1} | {reports.Average(report => report.MeanCourierWait) / 60:F2} | {reports.Sum(report => report.Delivered)} de {reports.Sum(report => report.Orders)} | {wins} de {reports.Length} |"));
    }

    private static async Task RecordAsync(
        string folder, Arguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var rules = new Rules(arguments.Policy("--policy", DispatchPolicy.Matching), ReadHold(arguments));
        Scenario scenario = ReadScenario(arguments);
        scenario = scenario with { OrdersPerHour = arguments.Number("--orders-per-hour", scenario.OrdersPerHour) };
        arguments.EnsureAllRead();
        WriteReport(output, await Recording.RecordAsync(folder, scenario, rules, cancellationToken).ConfigureAwait(false));
        output.WriteLine($"Gravado em {folder}");
    }

    private static async Task<int> ReplayAsync(string folder, TextWriter output, CancellationToken cancellationToken)
    {
        Replay replay = await Recording.ReplayAsync(folder, cancellationToken).ConfigureAwait(false);
        if (replay.Difference is { } difference)
        {
            output.WriteLine(
                $"A gravação NÃO foi reproduzida. Primeira diferença no evento {difference.Position}:");
            output.WriteLine($"  gravado: {Describe(difference.Expected)}");
            output.WriteLine($"  agora:   {Describe(difference.Actual)}");
            return 1;
        }

        output.WriteLine("Gravação reproduzida, evento por evento. Agora a outra política:");
        Rules other = replay.Rules with
        {
            Policy = replay.Rules.Policy == DispatchPolicy.Greedy ? DispatchPolicy.Matching : DispatchPolicy.Greedy,
        };
        WriteReport(output, replay.Report);
        WriteReport(output, await new Simulation(replay.Scenario, other).RunAsync(cancellationToken).ConfigureAwait(false));
        return 0;

        static string Describe(DispatchEvent? item) => item is not { } known
            ? "nada"
            : Invariant($"{known.OccurredAt:HH:mm:ss} pedido {known.Offer.Order.Value}, entregador {known.Offer.Courier.Value}, {known.Offer.Status}");
    }

    private static int ReadHold(Arguments arguments) => arguments.Number("--hold-minutes", new Rules(default).HoldMinutes);

    private static Scenario ReadScenario(Arguments arguments)
    {
        var standard = new Scenario();
        return standard with
        {
            Seed = arguments.Number("--seed", standard.Seed),
            Couriers = arguments.Number("--couriers", standard.Couriers),
            Stores = arguments.Number("--stores", standard.Stores),
            Minutes = arguments.Number("--minutes", standard.Minutes),
        };
    }

    private static void WriteReport(TextWriter output, SimulationReport report) => output.WriteLine(Invariant(
        $"{report.Policy,-8} | comida esperando: {report.MeanFoodWait / 60:F2} min em média, p95 {report.FoodWaitP95 / 60.0:F1} | espera do entregador: {report.MeanCourierWait / 60:F2} min | {report.Delivered} de {report.Orders} entregues, {report.Offers} ofertas"));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
