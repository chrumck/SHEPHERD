using System;
using System.Collections.Generic;
using IngameScript;
using Moq;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // [Settings] feedConsumersFromReserve: reactors and gas generators fed from what a quota holds, everything else
    // about the reserve unchanged. The wiring runs through the real Program, the booking off the live InventorySource.
    public class ReserveFeedTests
    {
        const string Ice = "Ore/Ice";
        static readonly MyItemType IceType = MyItemType.MakeOre("Ice");
        static readonly MyItemType UraniumType = MyItemType.MakeIngot("Uranium");
        static readonly MyItemType IronOreType = MyItemType.MakeOre("Iron");
        static readonly MyItemType PlateType = MyItemType.MakeComponent("SteelPlate");

        static ProgramHarness Base(bool on, string quotas, string settings = "")
        {
            ItemDefinitions.Register(IceType, UraniumType, IronOreType, PlateType);
            return new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB",
                "[Settings]\nfeedConsumersFromReserve=" + on + "\n" + settings + "[Reserve]\n" + quotas + "\n");
        }

        // The default fills: a gas generator to 50 % and a reactor to 15 % of its 1 m3.
        [Theory]
        [InlineData("Ore/Ice=2000", true)]
        [InlineData("Ore/Ice=2000M", true)]
        [InlineData("Ore/Ice=2000L", true)]
        [InlineData("Ore/Ice=All", true)]
        [InlineData("Ore/Ice=5000", true)]
        [InlineData("Ore/Ice=2000", false)]
        [InlineData("Ore/Ice=2000M", false)]
        [InlineData("Ore/Ice=All", false)]
        public void AGasGeneratorIsFedFromTheQuotaStockOnlyWhenAsked(string quota, bool on)
        {
            var h = Base(on, quota);
            var reserve = h.AddStack("Ice [SHEPHERD-RESERVE]", IceType, 2000);
            var generator = h.AddTaker<IMyGasGenerator>("Generator", IceType);
            h.Tick(1500);
            Assert.Equal(on ? 0.5 : 0, h.VolumeOf(generator), 3);
            Assert.Equal(on ? 1.5 : 2, h.VolumeOf(reserve), 3);
        }

        [Fact]
        public void AReactorIsFedFromTheQuotaStock()
        {
            var h = Base(true, "Ingot/Uranium=1000");
            var reserve = h.AddStack("Fuel [SHEPHERD-RESERVE]", UraniumType, 1000);
            var reactor = h.AddTaker<IMyReactor>("Reactor", UraniumType);
            h.Tick(1500);
            Assert.Equal(0.15, h.VolumeOf(reactor), 3);
            Assert.Equal(0.85, h.VolumeOf(reserve), 3);
        }

        [Fact]
        public void ARefineryIsNotFedFromTheQuotaStock()
        {
            var h = Base(true, "Ore/Iron=2000");
            var reserve = h.AddStack("Ore [SHEPHERD-RESERVE]", IronOreType, 2000);
            var refinery = h.AddTaker<IMyRefinery>("Refinery", IronOreType);
            h.Tick(1500);
            Assert.Equal(0, h.VolumeOf(refinery));
            Assert.Equal(2, h.VolumeOf(reserve));
        }

        [Fact]
        public void TheRestOfTheStockStaysOutOfStorage()
        {
            var h = Base(true, "Ore/Ice=2000\nComponent/SteelPlate=100");
            var ice = h.AddStack("Ice [SHEPHERD-RESERVE]", IceType, 2000);
            var plates = h.AddStack("Plates [SHEPHERD-RESERVE]", PlateType, 100);
            var storage = h.AddTaker<IMyCargoContainer>("Storage [SHEPHERD:*]", null);
            h.Tick(1500);
            Assert.Equal(2, h.VolumeOf(ice), 3);
            Assert.Equal(0.1, h.VolumeOf(plates), 3);
            Assert.Equal(0, h.VolumeOf(storage));
        }

        [Fact]
        public void ADockedShipsReserveNeverFeedsTheBase()
        {
            var h = Base(true, "Ore/Ice=2000");
            var ship = ProgramHarness.Grid("Ship", false, true);
            h.Dock(h.Home, ship);
            var reserve = h.AddStack("Ice [SHEPHERD-RESERVE]", IceType, 2000, ship);
            var generator = h.AddTaker<IMyGasGenerator>("Generator", IceType);
            h.Tick(1500);
            Assert.Equal(0, h.VolumeOf(generator));
            Assert.Equal(2, h.VolumeOf(reserve));
        }

        [Fact]
        public void TheBasesReserveFeedsADockedShipWithDockedFuel()
        {
            var h = Base(true, "Ore/Ice=2000", "dockedFuel=true\n");
            var ship = ProgramHarness.Grid("Ship", false, true);
            h.Dock(h.Home, ship);
            h.AddStack("Ice [SHEPHERD-RESERVE]", IceType, 2000);
            var generator = h.AddTaker<IMyGasGenerator>("Generator", IceType, ship);
            h.Tick(1500);
            Assert.Equal(0.5, h.VolumeOf(generator), 3);
        }

        [Fact]
        public void AReserveWithoutQuotasIsLeftAlone()
        {
            var h = Base(true, "Ore/Iron=1");
            var reserve = h.AddStack("Ice [SHEPHERD-RESERVE:Other]", IceType, 2000);
            h.AddTaker<IMyGasGenerator>("Generator", IceType);
            h.Tick(1500);
            Assert.Equal(2, h.VolumeOf(reserve));
        }

        static InventorySource Reserve(ReservePool pool, bool moves)
        {
            ItemDefinitions.Register(IceType);
            var inv = new Mock<IMyInventory>();
            inv.Setup(i => i.GetItems(It.IsAny<List<MyInventoryItem>>(), It.IsAny<Func<MyInventoryItem, bool>>()))
                .Callback<List<MyInventoryItem>, Func<MyInventoryItem, bool>>((list, keep) => list.Add(new MyInventoryItem(IceType, 1, 2000)));
            inv.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<MyInventoryItem>(), It.IsAny<MyFixedPoint?>())).Returns(moves);
            var src = new InventorySource(inv.Object, new List<MyInventoryItem>(), DrainMode.FeedQuota, pool, null);
            src.Refresh();
            return src;
        }

        static ReservePool PoolOf(string name, string quota, double count)
        {
            var pool = new ReservePool(name);
            Quota q;
            Assert.True(Quota.TryParse(quota, out q));
            pool.SetQuota(Ice, q);
            pool.SetCount(Ice, count);
            return pool;
        }

        // A move of nothing is refused in the end, but planning one costs a stalled run per stack per pass.
        [Theory]
        [InlineData("2000")]
        [InlineData("2000L")]
        [InlineData("2000M")]
        [InlineData("All")]
        public void HeldStockIsOfferedToNothingButAMachine(string quota)
        {
            var src = Reserve(PoolOf("", quota, 2000), true);
            var takesAll = new Mock<IMyInventory>();
            takesAll.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(true);
            Assert.False(src.CanPlaceAt(0, new Destination(null, takesAll.Object, Tags.Parse("[SHEPHERD:Ores]"))));
            Assert.False(src.CanPlaceAt(0, new ReserveIntake(takesAll.Object, PoolOf("Short", "100", 0), "Short")));
            Assert.False(src.CanPlaceAt(0, new MachineFeed(takesAll.Object, 1, "Refinery", Categories.Ores, 0.5)));
            Assert.True(src.CanPlaceAt(0, new MachineFeed(takesAll.Object, 1, "Generator", Categories.Ores, 0.5) { TakesReserve = true }));
        }

        // Booked out, the pool falls short and its intake refills it from storage; an unreachable machine must not start
        // that, or the same ice would go in and be trimmed out every cycle.
        [Theory]
        [InlineData(true, 1500)]
        [InlineData(false, 2000)]
        public void ThePoolIsChargedOnlyForFuelThatLeft(bool moves, double left)
        {
            var pool = PoolOf("", "2000", 2000);
            var input = new Mock<IMyInventory>();
            input.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(true);
            var src = Reserve(pool, moves);
            var feed = new MachineFeed(input.Object, 1, "Generator", Categories.Ores, 0.5) { TakesReserve = true };
            Assert.True(src.CanPlaceAt(0, feed));
            src.Prepare(0, feed);
            Assert.Equal(1500, pool.Count(Ice), 1);
            Assert.Equal(moves ? CommitResult.Moved : CommitResult.Refused, src.Commit(false));
            Assert.Equal(left, pool.Count(Ice), 1);
        }
    }
}
