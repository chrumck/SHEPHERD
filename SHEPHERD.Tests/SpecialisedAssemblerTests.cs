using System.Linq;
using Xunit;

namespace SHEPHERD.Tests
{
    // An assembler that can't make what a Main makes can never help it, so tagged Coop it takes orders of its own.
    public class SpecialisedAssemblerTests
    {
        const string Main = "Assembler [SHEPHERD-Main]", Crystalizer = "Crystalizator [SHEPHERD-Coop]", Helper = "Helper [SHEPHERD-Coop]";

        static ProgramHarness Base(string quotas) =>
            new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Reserve:Make]\n" + quotas);

        [Fact]
        public void ACrystalQuotaIsQueuedOnTheCrystalizer()
        {
            var h = Base("Ore/CaisiriumCrystals=24000A\n");
            var status = h.AddPanel("Status [SHEPHERD]");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            var onMain = h.AddAssembler(Main, "LargeAssembler", "SteelPlate");
            var onHelper = h.AddAssembler(Helper, "LargeAssembler", "SteelPlate");
            var onCrystalizer = h.AddAssembler(Crystalizer, "OPC_CaisiriumCrystalisator", "CaisiriumRawCrystal", "CaisiriumSyntheticCrystal");
            h.TickUntil(() => onCrystalizer.Count > 0 && status.Any(s => s.Contains("crafting Ore/CaisiriumCrystals +24000")));

            Assert.Equal("CaisiriumRawCrystal 2400", onCrystalizer[0]);
            Assert.Empty(onMain);
            Assert.Empty(onHelper);
            Assert.True(h.IsCooperative(Helper));
            Assert.True(h.IsCooperative(Crystalizer));
            Assert.DoesNotContain(log, s => s.Contains("inert"));
        }

        [Fact]
        public void AnOreNoRecipeMakesStillSaysAIsInert()
        {
            var h = Base("Ore/Iron=100A\n");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.TickUntil(() => log.Any(s => s.Contains("A inert on Ore/Iron")));
        }

        [Fact]
        public void ARecipeLineLetsAnotherOreBeMade()
        {
            var h = Base("Ore/Modium=50A\n[Recipes]\nOre/Modium=ModiumCrystal:5\n");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.AddAssembler(Main, "LargeAssembler", "SteelPlate");
            var queued = h.AddAssembler("Grower [SHEPHERD-Coop]", "Grower", "ModiumCrystal");
            h.TickUntil(() => queued.Count > 0);
            Assert.Equal("ModiumCrystal 10", queued[0]);
            Assert.DoesNotContain(log, s => s.Contains("inert"));
        }
    }
}
