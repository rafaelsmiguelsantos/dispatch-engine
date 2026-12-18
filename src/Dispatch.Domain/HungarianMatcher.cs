namespace Dispatch.Domain;

/// <summary>
/// Hungarian algorithm (shortest augmenting paths with potentials), O(r² · c) where r is the
/// smaller side. It decides the whole round at once: first it serves as many orders as possible,
/// then, among those solutions, it picks the one with the lowest total cost.
/// </summary>
/// <remarks>
/// Allocates nothing: the caller owns every buffer. "Rows" are the smaller side of the matrix and
/// "columns" the larger one, so leftovers (orders or couriers) are always unmatched columns.
/// Index 0 of rows and columns is a virtual entry, which removes special cases from the search.
/// </remarks>
public static class HungarianMatcher
{
    /// <summary>Required length of the <c>long</c> scratch buffer.</summary>
    public static int LongScratchLength(int orders, int couriers) =>
        checked(Math.Min(orders, couriers) + 1 + (2 * (Math.Max(orders, couriers) + 1)));

    /// <summary>Required length of the <c>int</c> scratch buffer.</summary>
    public static int IntScratchLength(int orders, int couriers) =>
        checked(3 * (Math.Max(orders, couriers) + 1));

    public static void Solve(
        ReadOnlySpan<int> cost,
        int couriers,
        Span<int> courierByOrder,
        Span<long> longScratch,
        Span<int> intScratch)
    {
        int orders = courierByOrder.Length;
        CostMatrix.EnsureShape(cost.Length, orders, couriers);
        courierByOrder.Fill(Assignment.None);
        if (cost.IsEmpty)
        {
            return;
        }

        bool ordersAreRows = orders <= couriers;
        int rows = Math.Min(orders, couriers);
        int columns = Math.Max(orders, couriers);
        int rowStride = ordersAreRows ? couriers : 1;
        int columnStride = ordersAreRows ? 1 : couriers;

        // Scratch arrives dirty from the pool. Only what the algorithm reads first is cleared.
        Span<long> rowPotential = longScratch[..(rows + 1)];
        Span<long> columnPotential = longScratch.Slice(rows + 1, columns + 1);
        Span<long> slack = longScratch.Slice(rows + columns + 2, columns + 1);
        Span<int> rowByColumn = intScratch[..(columns + 1)];
        Span<int> previousColumn = intScratch.Slice(columns + 1, columns + 1);
        Span<int> visited = intScratch.Slice(2 * (columns + 1), columns + 1);
        rowPotential.Clear();
        columnPotential.Clear();
        rowByColumn.Clear();

        long infeasiblePenalty = InfeasiblePenalty(cost, rows);

        for (int row = 1; row <= rows; row++)
        {
            slack.Fill(long.MaxValue);
            visited.Clear();
            rowByColumn[0] = row;
            int column = 0;

            // Grow a shortest-path tree from this row until it reaches a free column.
            do
            {
                visited[column] = 1;
                int treeRow = rowByColumn[column];
                int rowStart = (treeRow - 1) * rowStride;
                long treeRowPotential = rowPotential[treeRow];
                long delta = long.MaxValue;
                int next = 0;

                for (int candidate = 1; candidate <= columns; candidate++)
                {
                    if (visited[candidate] != 0)
                    {
                        continue;
                    }

                    int cell = cost[rowStart + ((candidate - 1) * columnStride)];
                    long value = cell == CostMatrix.Infeasible ? infeasiblePenalty : cell;
                    long reduced = value - treeRowPotential - columnPotential[candidate];

                    if (reduced < slack[candidate])
                    {
                        slack[candidate] = reduced;
                        previousColumn[candidate] = column;
                    }

                    if (slack[candidate] < delta)
                    {
                        delta = slack[candidate];
                        next = candidate;
                    }
                }

                for (int j = 0; j <= columns; j++)
                {
                    if (visited[j] != 0)
                    {
                        rowPotential[rowByColumn[j]] += delta;
                        columnPotential[j] -= delta;
                    }
                    else
                    {
                        slack[j] -= delta;
                    }
                }

                column = next;
            }
            while (rowByColumn[column] != 0);

            // Walk back along the path, shifting each match by one to make room for the new row.
            while (column != 0)
            {
                int previous = previousColumn[column];
                rowByColumn[column] = rowByColumn[previous];
                column = previous;
            }
        }

        for (int column = 1; column <= columns; column++)
        {
            int row = rowByColumn[column];
            if (row == 0)
            {
                continue;
            }

            int order = ordersAreRows ? row - 1 : column - 1;
            int courier = ordersAreRows ? column - 1 : row - 1;

            // The search may be forced through an infeasible pair; it never leaves the matcher.
            if (cost[(order * couriers) + courier] != CostMatrix.Infeasible)
            {
                courierByOrder[order] = courier;
            }
        }
    }

    /// <summary>
    /// A finite stand-in for infinity (real infinity would break the subtractions above). It is
    /// larger than any fully feasible total, so one infeasible pair always loses to any number
    /// of feasible ones.
    /// </summary>
    private static long InfeasiblePenalty(ReadOnlySpan<int> cost, int rows)
    {
        long highest = 0;
        foreach (int cell in cost)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(cell, nameof(cost));
            if (cell != CostMatrix.Infeasible && cell > highest)
            {
                highest = cell;
            }
        }

        return (highest * rows) + 1;
    }
}
