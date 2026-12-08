using System.Text;

namespace IngameScript
{
    public static class Profiler
    {
        // THROTTLED U10 is either a breach back-off or the sim park's wary stage, so both are shown, as engagements and
        // share of sim-time, to tell which holds the cadence.
        public static void Render(StringBuilder sb, string version, string blockName, string state, string cadence, int cycles,
                                  int managed, int dest, Pacer pacer, RunStats stats)
        {
            // The sim line is the instant estimate (the park trigger), then the average (the resume trigger).
            sb.Empty().Put("SHEPHERD ").Put(version).Put(" · ").Put(state).Put(" · ").Line(cadence)
              .Line(blockName)
              .Put("cycles ").Put(Count(cycles)).Put(" · uptime ").Line(Dur(stats.WindowSec))
              .Put("managed ").Put(Count(managed)).Put(" · dest ").Put(Count(dest)).Line()
              .Put("peak ").Put(Ms(stats.PeakMs)).Put(" ms · avg50 ").Put(Ms(stats.SlidingAvgMs)).Line(" ms")
              .Put("thr x").Put(Count(pacer.Backoffs)).Put(" ").Put(Share(pacer.BackoffTime, stats.WindowSec))
              .Put(" · wary x").Put(Count(pacer.Waries)).Put(" ").Line(Share(pacer.WaryTime, stats.WindowSec))
              .Put("sim ").Put(pacer.SimInstant.ToString("0.00")).Put("/").Put(pacer.SimAvg.ToString("0.00")).Line()
              .Put("U1 ").Put(Share(stats.RateSec[0], stats.WindowSec))
              .Put(" · U10 ").Put(Share(stats.RateSec[1], stats.WindowSec))
              .Put(" · U100 ").Line(Share(stats.RateSec[2], stats.WindowSec));
            // One row per RunKind in enum order, Other (0) last.
            for (var i = 1; i < 10; i++)
            {
                var k = i % 9;
                var n = stats.RunCounts[k];
                sb.Put(Tags[k]).Put(" x").Put(Count(n))
                  .Put(" max ").Put(Ms(stats.Maxes[k]))
                  .Put(" avg ").Put(Ms(n > 0 ? stats.Sums[k] / n : 0))
                  .Put(" over ").Line(Count(stats.Overs[k]));
            }
        }

        // Indexed by RunKind, so the order follows the enum. Also names the run in the throttle log line.
        static readonly string[] Tags = { "othr", "ftch", "scan", "bld", "xfer", "fill", "plan", "save", "cmd" };

        public static string Tag(RunKind kind) => Tags[(int)kind];

        static string Ms(double ms) => ms.ToString("0.000");

        static string Share(double sec, double window) => (window > 0 ? (int)(sec * 100.0 / window + 0.5) : 0) + "%";

        static string Dur(double sec) { var s = (int)sec; return s >= 60 ? (s / 60) + "m" + (s % 60) + "s" : s + "s"; }

        // k/M/G-suffixed, so a long-running tally stays legible.
        static string Count(int n)
        {
            if (n < 10000) return n.ToString();
            var scale = n < 1000000 ? 1e3 : n < 1000000000 ? 1e6 : 1e9;
            var v = n / scale;
            return v.ToString(v < 10.0 ? "0.###" : v < 100.0 ? "0.##" : "0.#") + (scale < 1e4 ? "k" : scale < 1e7 ? "M" : "G");
        }
    }
}
