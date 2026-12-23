using System.Diagnostics;

namespace SirenBox.Inn;

/// <summary>
/// 数字推盘（N×N 滑块拼图）求解器。盘面按行排，0 是空格，目标是 1..N²-1 依次排好、空格在右下角。
/// 先用 IDA*（曼哈顿距离 + 线性冲突）在时限内找最短解；时限内找不到就加大启发权重，
/// 换一个不保证最短、但快得多的解。
/// </summary>
public static class PuzzleSolver
{
    /// <summary>求解结果。</summary>
    /// <param name="Clicks">依次要点的格子下标（点它就是把那块推进空格）。</param>
    /// <param name="Optimal">是否保证最短。</param>
    public sealed record Result(int[] Clicks, bool Optimal);

    private static readonly float[] Weights = [1f, 1.25f, 1.6f, 2.5f, 5f];

    public static bool IsSolved(ReadOnlySpan<int> board)
    {
        for (var i = 0; i < board.Length - 1; i++)
        {
            if (board[i] != i + 1)
                return false;
        }

        return board[^1] == 0;
    }

    /// <summary>是否是 0..N²-1 的一个排列。</summary>
    public static bool IsPermutation(ReadOnlySpan<int> board)
    {
        Span<bool> seen = stackalloc bool[board.Length];
        foreach (var tile in board)
        {
            if (tile < 0 || tile >= board.Length || seen[tile])
                return false;

            seen[tile] = true;
        }

        return true;
    }

    /// <summary>按逆序数判断能不能解。游戏自己打乱的盘面应当总是能解的。</summary>
    public static bool IsSolvable(ReadOnlySpan<int> board, int size)
    {
        var inversions = 0;
        for (var i = 0; i < board.Length; i++)
        {
            if (board[i] == 0)
                continue;

            for (var j = i + 1; j < board.Length; j++)
            {
                if (board[j] != 0 && board[j] < board[i])
                    inversions++;
            }
        }

        if (size % 2 == 1)
            return inversions % 2 == 0;

        var blankRowFromBottom = size - board.IndexOf(0) / size;
        return (inversions + blankRowFromBottom) % 2 == 1;
    }

    /// <summary>
    /// 求解。在后台线程调用。
    /// </summary>
    /// <param name="exactBudget">找最短解最多花的时间；超时后改用加权搜索。</param>
    /// <returns>无解或被取消时返回 null。</returns>
    public static Result? Solve(int[] board, int size, TimeSpan exactBudget, CancellationToken token)
    {
        if (board.Length != size * size || !IsPermutation(board) || !IsSolvable(board, size))
            return null;

        if (IsSolved(board))
            return new Result([], true);

        foreach (var weight in Weights)
        {
            // 第一轮（不加权）给足预算，后面每轮都很快，给一个固定的小预算。
            var budget = weight == 1f ? exactBudget : TimeSpan.FromMilliseconds(800);
            var search = new Search(board, size, weight, budget, token);
            var path = search.Run();
            token.ThrowIfCancellationRequested();
            if (path is not null)
                return new Result(path, weight == 1f);
        }

        return null;
    }

    /// <summary>从 board 出发依次点 clicks 里的格子，返回每一步之后的盘面（不含起点）。</summary>
    public static int[][] Replay(int[] board, int size, IReadOnlyList<int> clicks)
    {
        var states = new int[clicks.Count][];
        var current = (int[])board.Clone();
        for (var i = 0; i < clicks.Count; i++)
        {
            var blank = Array.IndexOf(current, 0);
            current[blank] = current[clicks[i]];
            current[clicks[i]] = 0;
            states[i] = (int[])current.Clone();
        }

        return states;
    }

    /// <summary>格子 cell 能不能直接推进空格（和空格上下左右相邻）。</summary>
    public static bool IsAdjacent(int cell, int blank, int size)
    {
        var dr = Math.Abs(cell / size - blank / size);
        var dc = Math.Abs(cell % size - blank % size);
        return dr + dc == 1;
    }

    private sealed class Search
    {
        private const int Found = -1;
        private const int Aborted = int.MaxValue;

        private readonly int size;
        private readonly int cells;
        private readonly float weight;
        private readonly byte[] tiles;
        private readonly int[] goalRow;
        private readonly int[] goalCol;
        private readonly int[][] neighbours;
        private readonly List<int> path = [];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly TimeSpan budget;
        private readonly CancellationToken token;
        private long nodes;

        public Search(int[] board, int size, float weight, TimeSpan budget, CancellationToken token)
        {
            this.size = size;
            cells = size * size;
            this.weight = weight;
            this.budget = budget;
            this.token = token;
            tiles = board.Select(static tile => (byte)tile).ToArray();

            goalRow = new int[cells];
            goalCol = new int[cells];
            for (var tile = 1; tile < cells; tile++)
            {
                goalRow[tile] = (tile - 1) / size;
                goalCol[tile] = (tile - 1) % size;
            }

            neighbours = new int[cells][];
            for (var cell = 0; cell < cells; cell++)
            {
                var list = new List<int>(4);
                var row = cell / size;
                var col = cell % size;
                if (row > 0) list.Add(cell - size);
                if (row < size - 1) list.Add(cell + size);
                if (col > 0) list.Add(cell - 1);
                if (col < size - 1) list.Add(cell + 1);
                neighbours[cell] = [.. list];
            }
        }

        public int[]? Run()
        {
            var blank = Array.IndexOf(tiles, (byte)0);
            var bound = Estimate();
            while (true)
            {
                var next = Dive(blank, -1, 0, bound);
                if (next == Found)
                    return [.. path];

                if (next == Aborted)
                    return null;

                bound = next;
            }
        }

        /// <summary>深度优先，超过 bound 的分支剪掉，返回下一轮的 bound。</summary>
        private int Dive(int blank, int previous, int depth, int bound)
        {
            var f = depth + (int)MathF.Ceiling(weight * Heuristic());
            if (f > bound)
                return f;

            if (IsGoal())
                return Found;

            if ((++nodes & 0x3FFF) == 0 && (token.IsCancellationRequested || clock.Elapsed > budget))
                return Aborted;

            var minimum = int.MaxValue - 1;
            foreach (var cell in neighbours[blank])
            {
                // 不要马上推回去。
                if (cell == previous)
                    continue;

                tiles[blank] = tiles[cell];
                tiles[cell] = 0;
                path.Add(cell);

                var result = Dive(cell, blank, depth + 1, bound);
                if (result == Found)
                    return Found;

                path.RemoveAt(path.Count - 1);
                tiles[cell] = tiles[blank];
                tiles[blank] = 0;

                if (result == Aborted)
                    return Aborted;

                minimum = Math.Min(minimum, result);
            }

            return minimum;
        }

        private int Estimate() => (int)MathF.Ceiling(weight * Heuristic());

        private bool IsGoal()
        {
            for (var i = 0; i < cells - 1; i++)
            {
                if (tiles[i] != i + 1)
                    return false;
            }

            return true;
        }

        /// <summary>曼哈顿距离 + 线性冲突（每行每列：不在相对正确顺序上的块至少各多走两步）。</summary>
        private int Heuristic()
        {
            var total = 0;
            for (var cell = 0; cell < cells; cell++)
            {
                var tile = tiles[cell];
                if (tile != 0)
                    total += Math.Abs(cell / size - goalRow[tile]) + Math.Abs(cell % size - goalCol[tile]);
            }

            Span<int> line = stackalloc int[size];
            for (var row = 0; row < size; row++)
            {
                var count = 0;
                for (var col = 0; col < size; col++)
                {
                    var tile = tiles[row * size + col];
                    if (tile != 0 && goalRow[tile] == row)
                        line[count++] = goalCol[tile];
                }

                total += 2 * (count - LongestIncreasing(line[..count]));
            }

            for (var col = 0; col < size; col++)
            {
                var count = 0;
                for (var row = 0; row < size; row++)
                {
                    var tile = tiles[row * size + col];
                    if (tile != 0 && goalCol[tile] == col)
                        line[count++] = goalRow[tile];
                }

                total += 2 * (count - LongestIncreasing(line[..count]));
            }

            return total;
        }

        /// <summary>最长严格上升子序列的长度。一行最多 N 个数，直接 O(N²)。</summary>
        private static int LongestIncreasing(ReadOnlySpan<int> values)
        {
            if (values.Length <= 1)
                return values.Length;

            Span<int> best = stackalloc int[values.Length];
            var longest = 1;
            for (var i = 0; i < values.Length; i++)
            {
                best[i] = 1;
                for (var j = 0; j < i; j++)
                {
                    if (values[j] < values[i] && best[j] + 1 > best[i])
                        best[i] = best[j] + 1;
                }

                longest = Math.Max(longest, best[i]);
            }

            return longest;
        }
    }
}
