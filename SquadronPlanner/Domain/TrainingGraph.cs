using System;
using System.Collections.Generic;

namespace SquadronPlanner.Domain;

/// <summary>Every training pool reachable from the current one, each with a shortest regimen sequence that reaches it.</summary>
public sealed class TrainingGraph
{
    public sealed record Node(Stats Pool, IReadOnlyList<Regimen> Path)
    {
        public int Distance => Path.Count;
    }

    private const int Step = 20;

    private TrainingGraph(IReadOnlyList<Node> nodes) => Nodes = nodes;

    public IReadOnlyList<Node> Nodes { get; }

    public static TrainingGraph Build(Stats start, int cap, IReadOnlyList<Regimen> regimens)
    {
        var nodes = new List<Node> { new(start, []) };
        var seen = new HashSet<Stats> { start };
        for (var i = 0; i < nodes.Count; i++)
        {
            var from = nodes[i];
            foreach (var regimen in regimens)
            {
                if (Apply(from.Pool, regimen.Gain, cap) is not { } next || !seen.Add(next)) continue;
                nodes.Add(new Node(next, [.. from.Path, regimen]));
            }
        }

        return new TrainingGraph(nodes);
    }

    /// <summary>
    /// One training session. Below the cap the gain is simply added. Whatever would push the sum past the cap is
    /// paid by the stats the regimen does not raise, 20 at a time in turn, so a stat with nothing left passes its
    /// share to the other one: at 0 mental, a physical regimen costs tactical 40. That shortfall rule is what
    /// ffxivsquadron.com and cycleapple's calculator both do; the game itself has not been checked.
    /// Returns null when the pool cannot pay or a stat leaves [0, cap].
    /// </summary>
    public static Stats? Apply(Stats pool, Stats gain, int cap)
    {
        Span<int> next = [pool.Physical + gain.Physical, pool.Mental + gain.Mental, pool.Tactical + gain.Tactical];
        var owed = next[0] + next[1] + next[2] - cap;
        while (owed > 0)
        {
            var paid = false;
            for (var i = 0; i < Stats.Count && owed > 0; i++)
            {
                var step = Math.Min(Step, owed);
                if (gain[i] != 0 || next[i] < step) continue;
                next[i] -= step;
                owed -= step;
                paid = true;
            }

            if (!paid) return null;
        }

        foreach (var value in next)
        {
            if (value < 0 || value > cap) return null;
        }

        return new Stats(next[0], next[1], next[2]);
    }
}
