namespace IngameScript
{
    // Runs of very different cost are tallied apart. A PB can't read its own in-run time, so each sample is the
    // PREVIOUS run's ms, attributed to that run's kind. Command = a non-tick run (a command or the limiter's signal).
    // Other stays 0, the kind before the first run; the rest are in the profiler's row order.
    public enum RunKind { Other, Fetch, Scan, Build, Transfer, Fill, Plan, Save, Command }

    public partial class RunStats
    {
        // Matches the limiter's average window, so SlidingAvgMs compares directly. We can't see GC, so unlike the
        // limiter this mean keeps GC-coincident runs and reads a touch high.
        const int WindowRuns = 50;

        const int Kinds = 9;
        // Indexed by RunKind.
        public readonly int[] RunCounts = new int[Kinds];
        // Counts GC-coincident runs too, so it over-counts offenses — yet it is the one in-script measure of how often
        // stalls land.
        public readonly int[] Overs = new int[Kinds];
        public readonly double[] Maxes = new double[Kinds];
        public readonly double[] Sums = new double[Kinds];
        readonly double[] window = new double[WindowRuns];
        int windowCount;
        int windowHead;
        double windowSum;

        public double PeakMs;
        public double WindowSec; // sim-time
        public double BarMs = Pacer.DefaultPeakMs;

        public double SlidingAvgMs => windowCount > 0 ? windowSum / windowCount : 0;

        // Sim-time at each wake rate (0 = Update1, 1 = Update10, 2 = Update100); the rate token shows only the current.
        public readonly double[] RateSec = new double[3];

        public void AddElapsed(double dtSeconds, int rate)
        {
            WindowSec += dtSeconds;
            RateSec[rate] += dtSeconds;
        }

        public void Record(double ms, RunKind kind)
        {
            if (ms > PeakMs) PeakMs = ms;

            if (windowCount == WindowRuns) windowSum -= window[windowHead];
            else windowCount++;
            window[windowHead] = ms;
            windowSum += ms;
            windowHead = windowHead + 1 == WindowRuns ? 0 : windowHead + 1;

            var k = (int)kind;
            RunCounts[k]++;
            Sums[k] += ms;
            if (ms > Maxes[k]) Maxes[k] = ms;
            if (ms > BarMs) Overs[k]++;
        }

        // The window needs no clearing: a slot is read only once the count is back at WindowRuns, after every slot
        // has been rewritten.
        public void Reset()
        {
            for (var i = 0; i < Kinds; i++)
            {
                RunCounts[i] = Overs[i] = 0;
                Maxes[i] = Sums[i] = 0;
                if (i < 3) RateSec[i] = 0;
            }
            windowCount = windowHead = 0;
            windowSum = PeakMs = WindowSec = 0;
        }
    }
}
