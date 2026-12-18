using Dispatch.Application;

namespace Dispatch.Simulator;

/// <summary>What is under test. The scenario is the world; this is how the engine acts in it.</summary>
/// <param name="Policy">How pairs are chosen.</param>
/// <param name="HoldMinutes">An order enters the rounds when its food is this close to ready.</param>
internal sealed record Rules(DispatchPolicy Policy, int HoldMinutes = 8);
