using System.Globalization;
using Dispatch.Application;

namespace Dispatch.Simulator;

/// <summary>Options in the form "--name value". Whatever is left unread is a typo, and an error.</summary>
internal sealed class Arguments
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public Arguments(ReadOnlySpan<string> args)
    {
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 == args.Length || !_values.TryAdd(args[i], args[i + 1]))
            {
                throw new ArgumentException($"Opção inválida: {args[i]}");
            }
        }
    }

    public int Number(string name, int byDefault) => Numbers(name, byDefault)[0];

    public int[] Numbers(string name, params int[] byDefault)
    {
        if (!_values.Remove(name, out string? text))
        {
            return byDefault;
        }

        return [.. text.Split(',').Select(part =>
            int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                ? number
                : throw new ArgumentException($"{name} espera números inteiros, não \"{part}\""))];
    }

    public DispatchPolicy Policy(string name, DispatchPolicy byDefault) =>
        !_values.Remove(name, out string? text) ? byDefault
            : text switch
            {
                "greedy" => DispatchPolicy.Greedy,
                "matching" => DispatchPolicy.Matching,
                _ => throw new ArgumentException($"{name} espera greedy ou matching, não \"{text}\""),
            };

    public void EnsureAllRead()
    {
        if (_values.Count > 0)
        {
            throw new ArgumentException($"Opção desconhecida: {_values.Keys.First()}");
        }
    }
}
