namespace Dispatch.Application;

public enum DispatchPolicy
{
    /// <summary>One order at a time to the nearest free courier.</summary>
    Greedy,

    /// <summary>The whole round at once, with the lowest total food wait.</summary>
    Matching,
}
