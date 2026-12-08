using System.Collections.Generic;
using Sandbox.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame;

namespace IngameScript
{
    public sealed partial class CategoryOverrides
    {
        public int Count => Entries.Count;
    }

    public partial class Program
    {
        public int Cycles => cycleCount;
        public RunStats Stats => stats;
    }

    public sealed partial class ConfigStore
    {
        public bool DirtySince(string signature) => Signature() != signature;
    }

    public sealed partial class SortJob
    {
        public SortJob(List<ISortSource> sources, RoutingIndex routing, int examineBudgetPerStep)
            : this(sources, routing, examineBudgetPerStep, 0, new List<string>(), new List<UnreachableRoute>()) { }
    }

    public sealed partial class ClassifyCursor
    {
        public bool HasMore => blocks != null && index < blocks.Count;
    }

    public sealed partial class Pacer
    {
        public void SetBars(double peakMs, double parkBelowSim, double resumeAboveSim, double backoffBelowSim)
        {
            BreachMs = peakMs;
            ParkSim = parkBelowSim;
            ResumeSim = resumeAboveSim;
            BackoffSim = backoffBelowSim;
        }

        public void SetSpike(double overMs, double windowSeconds)
        {
            SpikeMs = overMs;
            SpikeWindowSec = windowSeconds;
        }

        public void SetSim(double instant, double average)
        {
            simInstant = instant;
            simGameAvg = average;
            simWallAvg = 1;
        }
    }

    public sealed partial class RunStats
    {
        public int Runs(RunKind kind) => RunCounts[(int)kind];
        public double MaxMs(RunKind kind) => Maxes[(int)kind];
        public double AvgMs(RunKind kind) { var n = RunCounts[(int)kind]; return n > 0 ? Sums[(int)kind] / n : 0.0; }
        public int Over(RunKind kind) => Overs[(int)kind];
    }

    public sealed partial class MessageLog
    {
        public int Count => lines.Count;
    }

    public sealed partial class ReservePool
    {
        public void SetCount(string key, double count) => counts[key] = count;
    }

    public static partial class Scan
    {
        public static ScanResult Classify(IEnumerable<IMyTerminalBlock> blocks, ManagedScope scope)
        {
            var result = new ScanResult();
            if (blocks != null)
                foreach (var block in blocks)
                    ClassifyOne(block, scope, result);
            return result;
        }
    }

    public sealed partial class ManagedScope
    {
        public static ManagedScope Home(IMyCubeGrid home, long owner = 0)
        {
            var scope = new ManagedScope();
            scope.Build(new List<IMyShipConnector>(), home, owner, false, false, false, false);
            return scope;
        }
    }
}
