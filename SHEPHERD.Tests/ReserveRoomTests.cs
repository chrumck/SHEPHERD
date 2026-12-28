using IngameScript;
using Moq;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game.ModAPI.Ingame;
using Xunit;

namespace SHEPHERD.Tests
{
    // A short pool whose containers can't take one more unit leaves the stock waiting elsewhere, and nothing is
    // crafted for it either, so the status panel has to say so.
    public class ReserveRoomTests
    {
        const string Plate = "Component/SteelPlate";
        static readonly MyItemType PlateType = MyItemType.MakeComponent("SteelPlate");

        static ReservePool Pool(string quota, double count)
        {
            var pool = new ReservePool("P");
            Quota q;
            Assert.True(Quota.TryParse(quota, out q));
            pool.SetQuota(Plate, q);
            pool.SetCount(Plate, count);
            return pool;
        }

        static ReserveIntake Intake(ReservePool pool, bool room)
        {
            var inv = new Mock<IMyInventory>();
            inv.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(room);
            return new ReserveIntake(inv.Object, pool, "Box");
        }

        [Fact]
        public void AFullContainerOfAShortPoolRecordsNoRoom()
        {
            var pool = Pool("100", 15);
            Assert.False(Intake(pool, false).Accepts(PlateType));
            Assert.Equal(new[] { Plate }, pool.NoRoom);
            Assert.Empty(pool.Room);
        }

        [Fact]
        public void ASiblingWithRoomRecordsRoom()
        {
            var pool = Pool("100", 15);
            Intake(pool, false).Accepts(PlateType);
            Assert.True(Intake(pool, true).Accepts(PlateType));
            Assert.Equal(new[] { Plate }, pool.Room);
        }

        [Fact]
        public void APoolAtTargetRecordsNothing()
        {
            var pool = Pool("100", 100);
            Assert.False(Intake(pool, false).Accepts(PlateType));
            Assert.Empty(pool.NoRoom);
        }

        [Fact]
        public void TheStatusPanelNamesTheFullPool()
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Reserve:P]\n" + Plate + "=100\n");
            var status = h.AddPanel("Status [SHEPHERD]");
            h.AddCargo("Box [SHEPHERD-RESERVE:P]", 10, 10);
            h.AddStock("Spare", new MyInventoryItem(PlateType, 1, (MyFixedPoint)42));
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.TickUntil(() => status.Count > 0 && status[status.Count - 1].Contains("reserve P full - no room for")
                && log[log.Count - 1].Contains("reserve P full - no room for " + Plate));
        }

        [Theory]
        [InlineData(false, "no conveyor path")]
        [InlineData(true, "sorter or small tube in the way")]
        public void ARefusedMoveNamesItsItemSourceAndCause(bool hasPath, string cause)
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "");
            h.StockHasPath = hasPath;
            var status = h.AddPanel("Status [SHEPHERD]");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.AddCargo("Box [SHEPHERD:Components]", 0, 10, true);   // a reserve's claim needs the game's item registry
            h.AddStock("Spare", new MyInventoryItem(PlateType, 1, (MyFixedPoint)42));
            h.TickUntil(() => status.Count > 0 && status[status.Count - 1].Contains("can't move " + Plate)
                && log[log.Count - 1].Contains("can't move " + Plate + " from Spare on Base to Box [SHEPHERD:Components] - " + cause));
        }

        [Fact]
        public void NoWarningWhileTheContainerHasRoom()
        {
            var h = new ProgramHarness(ProgramHarness.Grid("Base", true, true), "Base PB", "[Reserve:P]\n" + Plate + "=100\n");
            var log = h.AddPanel("Log [SHEPHERD-LOG]");
            h.AddCargo("Box [SHEPHERD-RESERVE:P]", 0, 10, true);
            h.AddStock("Spare", new MyInventoryItem(PlateType, 1, (MyFixedPoint)42));
            h.Tick(3000);
            Assert.DoesNotContain(log, frame => frame.Contains("no room"));
        }
    }
}
