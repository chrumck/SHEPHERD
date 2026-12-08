using System.Collections.Generic;
using Sandbox.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // Panel writes are capped in game time, so a fast wake rate no longer means a panel write on nearly every run.
    public class RenderCapTests
    {
        static readonly MyItemType BottleType = new MyItemType(typeof(Sandbox.Common.ObjectBuilders.Definitions.MyObjectBuilder_OxygenContainerObject), VRage.Utils.MyStringHash.GetOrCompute("OxygenBottle"));

        sealed class Window
        {
            public int StatusFrames, FastTicks, FastFrames;
            public double Seconds, FastSeconds;
        }

        // Three panels, and learn mode for the Update1 stretches; the tank and bottles bring the bottle sweeps.
        static Window Measure()
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Settings]\nstartupSeconds=0\n");
            var status = h.AddPanel("Status [SHEPHERD]");
            var debug = h.AddPanel("Debug [SHEPHERD-DEBUG]");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.AddTank("Tank", true);
            h.AddStock("Bottles", new MyInventoryItem(BottleType, 1, 1), new MyInventoryItem(BottleType, 2, 1));
            h.Tick(600);
            h.Command("learn");
            var w = new Window();
            var statusBefore = status.Count;
            while (w.Seconds < 400.0)
            {
                var f = h.Frequency;
                var fast = (f & UpdateFrequency.Update1) != 0;
                var frames = status.Count + debug.Count + log.Count;
                w.Seconds += fast ? 1 / 60.0 : (f & UpdateFrequency.Update10) != 0 ? 10 / 60.0 : 100 / 60.0;
                h.Tick();
                if (!fast) continue;
                w.FastTicks++;
                w.FastSeconds += 1 / 60.0;
                w.FastFrames += status.Count + debug.Count + log.Count - frames;
            }
            w.StatusFrames = status.Count - statusBefore;
            return w;
        }

        [Fact]
        public void PanelsRedrawAboutOnceASecondWhateverTheWakeRate()
        {
            var w = Measure();
            // Learn mode wakes at Update1: three panels may draw three times a second there.
            Assert.True(w.FastTicks > 60, w.FastTicks + " Update1 ticks");
            Assert.True(w.FastFrames <= w.FastSeconds * 3 + 6, w.FastFrames + " frames in " + w.FastTicks + " Update1 ticks");
        }

        [Fact]
        public void TheStatusPanelStillRedrawsEverySecondOrTwo()
        {
            var w = Measure();
            Assert.True(w.StatusFrames >= w.Seconds / 2, w.StatusFrames + " status frames in " + w.Seconds + " s");
        }

        // A stand-down throttles for 30 s at Update10, where an unthrottled turn would redraw each panel every second.
        [Fact]
        public void WhileThrottledEachPanelRedrawsAboutEveryFiveSeconds()
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Settings]\nstartupSeconds=0\n");
            var panels = new[] { h.AddPanel("Status [SHEPHERD]"), h.AddPanel("Debug [SHEPHERD-DEBUG]"), h.AddPanel("Log [SHEPHERD-LOG]") };
            h.Tick(600);
            h.Command("GracefulShutDown::-1");
            int Frames() => panels[0].Count + panels[1].Count + panels[2].Count;
            var before = Frames();
            var seconds = 0.0;
            while (seconds < 25.0)
            {
                var f = h.Frequency;
                Assert.True((f & UpdateFrequency.Update10) != 0, "stand-down wakes at Update10");
                seconds += 10 / 60.0;
                h.Tick();
            }
            var throttled = Frames() - before;
            Assert.True(throttled >= 3 && throttled <= 25 / 5.0 * 3 + 3, throttled + " frames in 25 s throttled");

            h.Tick(2000);
            before = Frames();
            for (var i = 0; i < 60; i++) h.Tick();
            Assert.True(Frames() - before >= 6, "redraws resume once the stand-down ends");
        }
    }
}
