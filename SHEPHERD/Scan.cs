using System;
using System.Collections.Generic;
using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Game.ModAPI.Ingame;

namespace IngameScript
{
    // Never demand: it doesn't pull an already-placed stack.
    public class Destination : CategoryAcceptor
    {
        public readonly IMyTerminalBlock Block;

        public Destination(IMyTerminalBlock block, IMyInventory inventory, TagInfo tag)
        {
            Block = block;
            Inventory = inventory;
            AcceptedCategories = tag.Categories;
            IsCatchAll = tag.IsCatchAll;
            Priority = tag.Priority;
        }

        public IMyTextSurface Surface; // a stock LCD's
        public override string Name => Block.CustomName;
    }

    // A machine's input as a demand target: a below-target machine pulls its fuel or ore ahead of storage, even out
    // of an accepting container. Self-limiting: at the fill target Accepts goes false and anti-churn resumes, so
    // there is no ping-pong.
    public class MachineFeed : CategoryAcceptor, IRefineryFeed
    {
        // An open feed refills only below this share of its target, then fills it in one transfer: topping up each
        // cycle's burn would cost a move per machine per cycle and hold the loop at the fast cadence. A constrained
        // feed fills at once — it carries a live ingot deficit.
        public const double RefillBelow = 0.75;
        public readonly double Target;
        readonly Func<string, bool> openAccepts;
        readonly LevelFill group;
        // Cobalt and magnesium become no ingots in the deuterium processor, so refining for a shortage never sends them
        // there, and the greedy feed only when the player asks.
        bool deuterium, openCoMg;
        FeedRequest request;            // null = open greedy feed
        double pendingClaim;
        // A failed commit leaves the machine the group's emptiest, so it would refuse its siblings every stack: it sits
        // out until the next build.
        public bool Blocked;
        public bool TakesReserve; // may be fed from a reserve's quota stock

        public MachineFeed(IMyInventory input, long machineId, string machineName, string feedCategory,
            double targetVolume, Func<string, bool> openFilter = null, LevelFill levelFill = null, bool makesDeuterium = false,
            bool feedCoMg = false)
        {
            deuterium = makesDeuterium;
            openCoMg = feedCoMg;
            Inventory = input;
            Id = machineId;
            Label = machineName;
            AcceptedCategories = new[] { feedCategory };
            IsDemand = true;
            Target = targetVolume;
            openAccepts = openFilter;
            group = levelFill;
            levelFill?.Members.Push(this);
        }

        public long Id { get; }
        public bool IsConstrained => request != null;

        // Bypasses the open filter on purpose: compatibility must stay visible for an ore the open feed refuses, since
        // that refusal is what hands an unknown ore to the yield sampler.
        public bool CanTake(string oreKey) => !(deuterium && Roles.IsCoMg(oreKey)) && Fits(ItemKey.ToType(oreKey));
        // A constrained feed outranks open ones in the demand tier, so contested ore reaches the demand-first refinery
        // before backfill. The index was built earlier in the cycle, so the plan tick makes it forget its routes once
        // the feeds are constrained.
        public void Constrain(FeedRequest r)
        {
            request = r;
            Priority = r != null ? 1 : 0;
            if (group != null) group.Gen++;
        }

        // In a group only the emptiest open feed accepts, so the order the route lists the machines in never decides
        // which of them goes short.
        public override bool Accepts(MyItemType type) =>
            Eligible(ItemKey.Of(type), type) && (request != null || group == null || group.Lowest(type) == this);

        public bool Eligible(string key, MyItemType type) => WantsFill && RoutingAllows(key) && Fits(type);

        double Held => (double)(float)Inventory.CurrentVolume;
        public double Fill => Held / Target;
        public bool WantsFill => request != null || Held < RefillBelow * Target;

        // Key-typed so it is offline-testable (a MyItemType needs the game registry). A refinery's open filter takes
        // known-yield ores only: an unknown ore must stay in storage, where the yield sampler can claim a full batch.
        public bool RoutingAllows(string key) =>
            request != null ? request.Allows(key)
          : (openAccepts == null || openAccepts(key)) && (openCoMg || !(deuterium && Roles.IsCoMg(key)));

        // No fuel table: the block's own constraint admits the fuel, so a modded fuel just works. A non-fractional item
        // also needs room for one WHOLE unit, else ClaimTransferAmount floors to 0 and the commit moves nothing.
        bool Fits(MyItemType type)
        {
            var room = Target - Held;
            if (room <= 0.0 || !Inventory.CanItemsBeAdded(1, type)) return false;
            var info = type.GetItemInfo();
            return info.UsesFractions || room >= info.Volume;
        }

        // The fill lands ON the target, not at 100%, and a constrained one at the request's remaining amount (reserved
        // here, confirmed in CompleteTransfer). Computed on the find tick so the commit tick stays bare.
        public override MyFixedPoint? ClaimTransferAmount(MyInventoryItem item)
        {
            var info = item.Type.GetItemInfo();
            var room = Target - Held;
            // At least one unit, so a non-fractional share never floors to a move of nothing.
            if (request == null && group != null)
                room = Math.Min(room, Math.Max(group.Share(this, item.Type, info.Volume * (double)item.Amount), info.Volume));
            var units = Roles.FeedUnits(room, info.Volume, (double)item.Amount, info.UsesFractions);
            if (request != null)
            {
                units = request.Claim(units);
                pendingClaim = units;
            }
            return Roles.Amount(units, item);
        }

        public override void Unclaim()
        {
            request?.Complete(pendingClaim, 0.0);
            pendingClaim = 0.0;
        }

        public override void CompleteTransfer(double amount, bool moved)
        {
            if (group != null)
            {
                group.Gen++;
                if (!moved && request == null) Blocked = true;
            }
            if (request != null && pendingClaim > 0.0)
            {
                request.Complete(pendingClaim, moved ? amount : 0.0);
                pendingClaim = 0.0;
            }
        }
    }

    // One per feed kind per build. Its open feeds share a short supply so they end at one common fill; with enough,
    // each still fills to its target.
    public class LevelFill
    {
        public readonly List<MachineFeed> Members = new List<MachineFeed>();
        // Bumped by every transfer into a member and every constraint: the memoized scan below holds only until a
        // fill changes, or the member it found stops qualifying (a hand top-off moves no transfer through here).
        public int Gen;
        int seenGen = -1;
        string seenKey;
        MachineFeed lowest;
        readonly List<double> fills = new List<double>(), targets = new List<double>();

        public MachineFeed Lowest(MyItemType type)
        {
            var key = ItemKey.Of(type);
            if (key == seenKey && Gen == seenGen && lowest?.Eligible(key, type) == true) return lowest;
            seenKey = key;
            seenGen = Gen;
            lowest = null;
            fills.Empty();
            targets.Empty();
            foreach (var m in Members)
            {
                if (m.IsConstrained || m.Blocked || !m.Eligible(key, type)) continue;
                var f = m.Fill;
                var at = 0;
                while (at < fills.Count && fills[at] <= f) at++;
                fills.Insert(at, f);
                targets.Insert(at, m.Target);
                if (at == 0) lowest = m;
            }
            return lowest;
        }

        // A live claim follows the Accepts that just scanned, so only a new key rescans. The dry pass claims every
        // member in one run with a transfer between each: a rescan or a full level per claim would make that run
        // quadratic in the group's size. Only the lowest computes a level; the others pass 0, which ends at once.
        public double Share(MachineFeed m, MyItemType type, double volume)
        {
            if (ItemKey.Of(type) != seenKey) Lowest(type);
            return Roles.LevelShare(fills, targets, m == lowest ? volume : 0.0, m.Fill, m.Target);
        }
    }

    // A reserve container as a demand target sharing its pool's model. Like MachineFeed it may pull a stack out of a
    // category container, but it self-limits on COUNTS (the pool's per-item deficit), which volume can't bound.
    // ClaimTransferAmount decrements the deficit so the pool doesn't over-pull within a cycle, and Unclaim gives a
    // failed move's claim back: kept, a claim of the whole deficit would refuse the item from every source until the
    // next recount.
    // Its rank comes from the demand tier, not a priority number. Built right before the routing index reads its
    // categories, so the pool's categories are taken as they stand then.
    public class ReserveIntake : CategoryAcceptor
    {
        readonly ReservePool pool;

        public ReserveIntake(IMyInventory inventory, ReservePool reservePool, string blockName)
        {
            Inventory = inventory;
            pool = reservePool;
            Label = blockName;
            AcceptedCategories = reservePool.Categories;
            IsDemand = true;
        }

        public override bool Accepts(MyItemType type)
        {
            var key = ItemKey.Of(type);
            if (!Roles.HasUnit(pool.Deficit(key), type)) return false;
            var fits = Inventory.CanItemsBeAdded(1, type);
            var seen = fits ? pool.Room : pool.NoRoom;
            if (!seen.Contains(key)) seen.Push(key);
            return fits;
        }

        public override MyFixedPoint? ClaimTransferAmount(MyInventoryItem item)
        {
            claimedKey = ItemKey.Of(item.Type);
            claimed = Roles.CapUnits(pool.Deficit(claimedKey), (double)item.Amount, item.Type.GetItemInfo().UsesFractions);
            pool.TookIn(claimedKey, claimed);
            return Roles.Amount(claimed, item);
        }

        string claimedKey;
        double claimed;

        public override void Unclaim()
        {
            if (claimedKey != null) pool.TookOut(claimedKey, claimed);
            claimedKey = null;
        }
    }

    // No categories: BottleJob targets the intake directly rather than routing it, so Accepts is the only gate.
    // RefillBottles fills every bottle in the tank at once, so the whole stack moves.
    public class RefillStation : CategoryAcceptor, IBottleTank
    {
        readonly IMyGasTank tank;

        public RefillStation(IMyGasTank gasTank, IMyInventory tankInventory, List<MyInventoryItem> sharedBuffer)
        {
            tank = gasTank;
            Inventory = tankInventory;
            IsDemand = true;
            Contents = new InventorySource(tankInventory, sharedBuffer, DrainMode.All, null, null); // the return trip isn't routed by category
        }

        // A tank that isn't working ignores RefillBottles: its gas is no use, and no gas used proves no bottle full.
        public bool HasGas => tank.IsWorking && tank.FilledRatio > 0.0;
        // Whether gas was consumed, i.e. an empty bottle filled — the sweep cycles a stack through until a refill fills
        // nothing. RefillBottles is synchronous, so FilledRatio reflects it at once.
        public bool Refill(bool dry)
        {
            var before = tank.FilledRatio;
            // Auto-Refill refills inside every lift into the tank, a second engine call in the transfer's run, and the
            // sweep's drain leaves no bottle in a tank for it to keep full.
            if (!dry) { if (tank.AutoRefillBottles) tank.AutoRefillBottles = false; tank.RefillBottles(); }
            return tank.FilledRatio < before;
        }
        public ISortSource Contents { get; }
        public CategoryAcceptor Intake => this;

        public override string Name => tank.CustomName;
        public override bool Accepts(MyItemType type) => HasGas && Category.IsBottle(type.TypeId) && Inventory.CanItemsBeAdded(1, type);
    }

    // Pool "" = the default pool. DualRole: the block also carried a [SHEPHERD:...] tag, ignored (reserve wins) and
    // logged. A struct so the per-scan rebuild allocates no per-container object.
    public struct ReserveContainer
    {
        public IMyTerminalBlock Block;
        public IMyInventory Inventory;
        public string Pool;
        public bool DualRole;
        public bool Docked;
        public IMyTextSurface Surface; // a levels LCD's
        public int Page, Screen; // a levels LCD's; page 0 = the whole list
    }

    public class ScanResult
    {
        public IMyTextSurface StatusLcd, DebugLcd, LogLcd;
        public readonly List<string> Notes = new List<string>(); // setup problems for the status panel
        public readonly List<Destination> Destinations = new List<Destination>();
        public readonly List<ManagedBlock> Managed = new List<ManagedBlock>();
        public readonly List<ReserveContainer> Reserves = new List<ReserveContainer>();
        public readonly List<ReserveContainer> ReserveLcds = new List<ReserveContainer>(); // levels LCDs, no inventory
        public readonly List<Destination> StockLcds = new List<Destination>(); // [SHEPHERD:...] LCDs, no inventory
        public readonly List<IMyLightingBlock> Lights = new List<IMyLightingBlock>(); // [SHEPHERD] / [SHEPHERD-LIGHT] lights
        public readonly List<IMyTextSurface> LightScreens = new List<IMyTextSurface>(); // [SHEPHERD-LIGHT] screens
        public readonly List<IMyGasTank> Tanks = new List<IMyGasTank>(); // bottle refill stations
    }

    // A classify pass spread across ticks, so a scan run can't grow past the peak bar with grid size. Indexed, not
    // foreach, because the pass resumes mid-list.
    public partial class ClassifyCursor : CapYield
    {
        public ScanResult Result = new ScanResult();
        IList<IMyTerminalBlock> blocks;
        ManagedScope scope;
        int index;

        // A new result, not reused: renders between classify steps still read the previous one until finalize hands
        // over the fully built set.
        public void Begin(IList<IMyTerminalBlock> source, ManagedScope managedScope)
        {
            Result = new ScanResult();
            blocks = source;
            scope = managedScope;
            index = 0;
        }

        // After a mid-classify crash or stand-down, so a partial pass can't leak into the next cycle. The result being
        // rendered is untouched: finalize never ran for this pass.
        public void Reset() => Begin(null, null);

        // budget <= 0 = no cap. True while blocks remain; false once Result is final.
        public bool Step(int budget)
        {
            if (blocks == null) return false;
            for (var processed = 0; index < blocks.Count; processed++)
            {
                if (budget > 0 && processed >= budget || Full()) return true;
                Scan.ClassifyOne(blocks[index++], scope, Result);
            }
            return false;
        }
    }

    public static partial class Scan
    {
        // A screen the block lacks is reported, and that panel goes to the next block tagged for it.
        static IMyTextSurface ScreenOf(IMyTerminalBlock block, int screen, ScanResult result)
        {
            var surface = (screen > 0 ? null : block as IMyTextSurface) ?? (block as IMyTextSurfaceProvider)?.GetSurface(screen);
            if (surface == null && screen > 0) result.Notes.Push(block.CustomName + ": no screen " + screen);
            return surface;
        }

        // Surfaces are captured before the exclude and inventory checks, since a display has no inventory. Every
        // [SHEPHERD] light is a status light, so one listed first can't take the panel. A docked grid is resupply, not
        // storage: its destination tags are inert (else docking siphons the base's stock into the ship), while its
        // reserve containers still fill to quota.
        public static void ClassifyOne(IMyTerminalBlock block, ManagedScope scope, ScanResult result)
        {
            if (block == null) return;
            var at = scope.IndexOf(block.CubeGrid);
            if (at < 0 || !scope.Owns(block)) return;
            var home = at == 0;

            var tag = Tags.Parse(block.CustomName);

            // A docked ship's panels belong to its own SHEPHERD, standing by while docked.
            if (home)
            {
                if (tag.IsStatusLcd || tag.IsLight)
                {
                    var light = block as IMyLightingBlock;
                    if (light != null) result.Lights.Push(light);
                    else
                    {
                        if (tag.IsStatusLcd) result.StatusLcd = result.StatusLcd ?? ScreenOf(block, tag.StatusScreen, result);
                        var screen = tag.IsLight ? ScreenOf(block, tag.LightScreen, result) : null;
                        if (screen != null) result.LightScreens.Push(screen);
                    }
                }
                if (tag.IsDebugLcd) result.DebugLcd = result.DebugLcd ?? ScreenOf(block, tag.DebugScreen, result);
                if (tag.IsLogLcd) result.LogLcd = result.LogLcd ?? ScreenOf(block, tag.LogScreen, result);
            }

            if (tag.IsOff) return;
            var pool = tag.ReservePool ?? "";
            if (!block.HasInventory)
            {
                if (tag.IsReserve)
                    foreach (var l in tag.Levels)
                        result.ReserveLcds.Push(new ReserveContainer { Block = block, Pool = l.Pool, Docked = !home, Page = l.Page, Surface = ScreenOf(block, l.Screen, result) });
                else if (tag.IsDestination && home) result.StockLcds.Push(new Destination(block, null, tag) { Surface = ScreenOf(block, tag.Screen, result) });
                return;
            }

            var inv = block.GetInventory(0);
            if (inv == null) return;

            // A gun pulls its own ammo, a parachute hatch its canvas and a welder its components, so draining any of
            // them only ping-pongs the item at a transfer each way. WeaponCore builds many guns on conveyor sorters,
            // which aren't guns to the game, and a plain sorter only passes items through.
            if (block is IMyUserControllableGun || block is IMyParachute || block is IMyShipWelder || block is IMyConveyorSorter) return;

            // A gas tank holds bottles being refilled: a refill station, never drained by the sort.
            if (block is IMyGasTank) { if (home) result.Tanks.Push((IMyGasTank)block); return; }

            var role = Roles.Of(block);
            // On a fed machine a number is its fill target, not a category to store there.
            var stores = tag.IsDestination && (tag.Fill == null || Roles.FeedKindOf(block) == FeedKind.None);
            // A docked ship's fuel and production stay the pilot's unless a setting opts in: whatever SHEPHERD drained,
            // fed or switched would leave with the ship. Its cargo too, until an unload: its reserves still fill.
            if (!home && (role == Role.Consumer && !scope.DockedFuel || role == Role.Processor && !scope.DockedProduction
                || role < Role.Consumer && !tag.IsReserve && scope.KeepsCargo(at))) return;
            result.Managed.Push(new ManagedBlock
            {
                Block = block, Role = role, Input = inv, Output = role == Role.Processor ? block.GetInventory(1) : null, ReservePool = tag.IsReserve ? pool : null, Construct = at,
                CatchAll = tag.IsCatchAll && home && !tag.IsReserve, Mark = tag.IsMain ? AssemblerMark.Main : tag.IsCoop ? AssemblerMark.Coop : AssemblerMark.None,
                Fill = tag.Fill
            });
            if (tag.IsReserve)
                result.Reserves.Push(new ReserveContainer
                    { Block = block, Inventory = inv, Pool = pool, DualRole = stores, Docked = !home });
            else if (stores && home)
                result.Destinations.Push(new Destination(block, inv, tag));
        }
    }
}
