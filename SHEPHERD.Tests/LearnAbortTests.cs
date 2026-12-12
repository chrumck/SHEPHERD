using System.Collections.Generic;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // A player who sees learn mode about to teach something unintended needs a way out that saves nothing.
    public class LearnAbortTests
    {
        static ProgramHarness Base(out List<string> status)
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Settings]\nstartupSeconds=0\n");
            var panel = status = h.AddPanel("Status [SHEPHERD]");
            h.AddStock("Ice box [SHEPHERD:Ice]", new MyInventoryItem(MyItemType.MakeOre("Ice"), 1, 100));
            h.TickUntil(() => Last(panel).Contains("idle") || Last(panel).Contains("working"));
            h.Command("learn");
            h.TickUntil(() => Last(panel).Contains("Ore/Ice"));
            return h;
        }

        static string Last(List<string> frames) => frames.Count == 0 ? "" : frames[frames.Count - 1];

        [Fact]
        public void SavingLearnModeRecordsTheCategory()
        {
            List<string> status;
            var h = Base(out status);
            h.Command("learn");
            h.TickUntil(() => h.CustomData.Contains("Ice=Ice"));
        }

        [Fact]
        public void AbortedLearnModeSavesNothingAndResumes()
        {
            List<string> status;
            var h = Base(out status);
            h.Command("abortLearn");
            Assert.Contains("learn aborted - nothing saved", h.Echo);
            h.TickUntil(() => !Last(status).Contains("learning") && !Last(status).Contains("Ore/Ice"));
            h.Tick(1200);
            Assert.DoesNotContain("Ice=Ice", h.CustomData);
            h.Command("abortLearn");
            Assert.Contains("not learning", h.Echo);
        }
    }
}
