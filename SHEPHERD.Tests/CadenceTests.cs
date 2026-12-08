using System.Collections.Generic;
using Sandbox.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // Update1 is for a backlog only: moves at a backlog's rate, or a sort pass its cap cut short of a lap. A cycle whose
    // pass finished its lap, and a bottle sweep, leave the cadence at Update10.
    public class CadenceTests
    {
        static readonly MyItemType BottleType = new MyItemType(typeof(Sandbox.Common.ObjectBuilders.Definitions.MyObjectBuilder_OxygenContainerObject), VRage.Utils.MyStringHash.GetOrCompute("OxygenBottle"));

        static bool Fast(ProgramHarness h) => (h.Frequency & UpdateFrequency.Update1) != 0;

        static MyInventoryItem[] Ore(int stacks)
        {
            var items = new MyInventoryItem[stacks];
            for (var i = 0; i < stacks; i++) items[i] = new MyInventoryItem(MyItemType.MakeOre("Iron"), (uint)(i + 1), 10);
            return items;
        }

        // Warmed up and settled at Update10, with somewhere for ore to go.
        static ProgramHarness Settled(string settings = "")
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Settings]\nstartupSeconds=0\n" + settings);
            h.AddCargo("Ores [SHEPHERD:Ores]", 0, 10, true);
            h.Tick(600);
            h.TickUntil(() => !Fast(h));
            return h;
        }

        [Fact]
        public void ABacklogWakesAtUpdate1AndAFinishedLapReturnsToUpdate10()
        {
            var h = Settled();
            var held = h.AddMovingStock("Dump", Ore(30));
            h.TickUntil(() => Fast(h) || held.Count == 0);
            Assert.True(Fast(h), "a backlog's moves wake Update1");
            // The cycle that made the last move may end on that move's tick.
            var cycles = h.Program.Cycles;
            h.TickUntil(() => { if (held.Count > 0) cycles = h.Program.Cycles; return held.Count == 0; });
            h.TickUntil(() => h.Program.Cycles > cycles);
            Assert.False(Fast(h), "the lap finished, so the next cycle runs at Update10");
        }

        [Fact]
        public void AFewMovesStayAtUpdate10()
        {
            var h = Settled();
            var held = h.AddMovingStock("Dump", Ore(5));
            var fast = false;
            h.TickUntil(() => { fast |= Fast(h); return held.Count == 0; });
            Assert.False(fast);
        }

        // Too few moves for the rate, yet the cap cut the pass short of its lap.
        [Fact]
        public void APassCutShortByItsCapKeepsUpdate1()
        {
            var h = Settled("sortPassSeconds=1\n");
            var held = h.AddMovingStock("Dump", Ore(200));
            h.TickUntil(() => h.EngineWrites > 0);
            var cycles = h.Program.Cycles;
            h.TickUntil(() => h.Program.Cycles > cycles);
            Assert.True(held.Count > 0);
            Assert.True(Fast(h));
        }

        [Fact]
        public void ABottleSweepRunsAtUpdate10()
        {
            var h = Settled("bottleSweepMinutes=1\n");
            h.AddTank("Tank", true);
            h.AddStock("Bottles", new MyInventoryItem(BottleType, 1, 1));
            h.TickUntil(() => h.Refills > 0);
            var refills = h.Refills;
            var fast = false;
            h.TickUntil(() => { fast |= Fast(h); return h.Refills > refills; });
            Assert.False(fast);
        }
    }
}
