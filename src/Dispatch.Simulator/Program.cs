using System.Text;
using Dispatch.Simulator;

Console.OutputEncoding = Encoding.UTF8;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    stop.Cancel();
};

try
{
    return await Commands.RunAsync(args, Console.Out, Console.Error, stop.Token);
}
catch (OperationCanceledException)
{
    return 130; // the usual code for Ctrl+C
}
