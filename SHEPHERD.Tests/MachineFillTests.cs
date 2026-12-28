using IngameScript;
using Sandbox.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // [SHEPHERD:N] on a fed machine: its own fill target in place of the kind's [Settings] one, through the real Program.
    public class MachineFillTests
    {
        static readonly MyItemType IceType = MyItemType.MakeOre("Ice");
        static readonly MyItemType UraniumType = MyItemType.MakeIngot("Uranium");
        static readonly MyItemType IronOreType = MyItemType.MakeOre("Iron");

        static ProgramHarness Base(string settings = "")
        {
            ItemDefinitions.Register(IceType, UraniumType, IronOreType);
            return new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Settings]\n" + settings);
        }

        [Theory]
        [InlineData("Generator", 0.5)]
        [InlineData("Generator [SHEPHERD:1.2]", 0.012)]
        [InlineData("Generator [shepherd: 1.2% ]", 0.012)]
        [InlineData("Generator [SHEPHERD:1,2]", 0.012)]
        [InlineData("Generator [SHEPHERD:80]", 0.8)]
        [InlineData("Generator [SHEPHERD:250]", 1)]
        [InlineData("Generator [SHEPHERD:0]", 0)]
        [InlineData("Generator [SHEPHERD:-3]", 0)]
        [InlineData("Generator [SHEPHERD:20] [SHEPHERD-Off]", 0)]
        public void AGasGeneratorIsFilledToItsOwnTag(string name, double fill)
        {
            var h = Base();
            h.AddStack("Ice", IceType, 2000);
            var generator = h.AddTaker<IMyGasGenerator>(name, IceType);
            h.Tick(1500);
            Assert.Equal(fill, h.VolumeOf(generator), 3);
        }

        [Fact]
        public void EveryFedKindTakesTheTag()
        {
            var h = Base();
            h.AddStack("Fuel", UraniumType, 1000);
            h.AddStack("Ore", IronOreType, 1000);
            var reactor = h.AddTaker<IMyReactor>("Reactor [SHEPHERD:2.5]", UraniumType);
            var refinery = h.AddTaker<IMyRefinery>("Refinery [SHEPHERD:4]", IronOreType);
            h.Tick(1500);
            Assert.Equal(0.025, h.VolumeOf(reactor), 3);
            Assert.Equal(0.04, h.VolumeOf(refinery), 3);
        }

        [Fact]
        public void MachinesOfOneKindEachKeepTheirOwnTarget()
        {
            var h = Base("gasGenFillPct=90\n");
            h.AddStack("Ice", IceType, 2000);
            var tagged = h.AddTaker<IMyGasGenerator>("Caisirium [SHEPHERD:2.4]", IceType);
            var plain = h.AddTaker<IMyGasGenerator>("O2/H2", IceType);
            h.Tick(1500);
            Assert.Equal(0.024, h.VolumeOf(tagged), 3);
            Assert.Equal(0.9, h.VolumeOf(plain), 3);
        }

        [Fact]
        public void TheTagFeedsAMachineOfAKindSwitchedOff()
        {
            var h = Base("gasGenFillPct=0\n");
            h.AddStack("Ice", IceType, 2000);
            var tagged = h.AddTaker<IMyGasGenerator>("A [SHEPHERD:10]", IceType);
            var plain = h.AddTaker<IMyGasGenerator>("B", IceType);
            h.Tick(1500);
            Assert.Equal(0.1, h.VolumeOf(tagged), 3);
            Assert.Equal(0, h.VolumeOf(plain));
        }

        [Theory]
        [InlineData(true, 0.05)]
        [InlineData(false, 0)]
        public void ADockedShipsTagHoldsWhereDockedFuelFeedsIt(bool dockedFuel, double fill)
        {
            var h = Base("dockedFuel=" + dockedFuel + "\n");
            var ship = ProgramHarness.Grid("Ship", false, true);
            h.Dock(h.Home, ship);
            h.AddStack("Ice", IceType, 2000);
            var generator = h.AddTaker<IMyGasGenerator>("Generator [SHEPHERD:5]", IceType, ship);
            h.Tick(1500);
            Assert.Equal(fill, h.VolumeOf(generator), 3);
        }
    }
}
