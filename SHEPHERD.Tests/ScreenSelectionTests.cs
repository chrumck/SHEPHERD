using System;
using System.Collections.Generic;
using Xunit;

namespace SHEPHERD.Tests
{
    // A trailing .N on a panel tag picks screen N of a block with several, so one block can carry several panels.
    public class ScreenSelectionTests
    {
        static ProgramHarness Base()
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "");
            h.AddCargo("Ore Cargo [SHEPHERD:Ores,Ingots]", 4, 10);
            return h;
        }

        static bool ShowsStatus(List<string> frames) =>
            frames.Count > 0 && frames[frames.Count - 1].Split('\n')[0].Trim().EndsWith("· idle", StringComparison.Ordinal);

        [Fact]
        public void EachPanelIsDrawnOnTheScreenItsTagNames()
        {
            var h = Base();
            var screens = h.AddScreens("Console [SHEPHERD.1] [SHEPHERD-LOG.0] [SHEPHERD-DEBUG.2]", 3);
            h.TickUntil(() => ShowsStatus(screens[1]) && screens[0].Count > 0 && screens[2].Count > 0);
            Assert.All(screens[0], text => Assert.DoesNotContain("· idle", text.Split('\n')[0]));
            Assert.All(screens[2], text => Assert.Contains("SHEPHERD", text));
        }

        [Fact]
        public void AScreenTheBlockLacksIsAStatusLine()
        {
            var h = Base();
            var status = h.AddPanel("Status [SHEPHERD]");
            var screens = h.AddScreens("Pad [SHEPHERD-LOG.4]", 4);
            h.TickUntil(() => ShowsStatus(status) && status[status.Count - 1].Contains("Pad [SHEPHERD-LOG.4]: no screen 4"));
            Assert.All(screens, frames => Assert.Empty(frames));
        }
    }
}
