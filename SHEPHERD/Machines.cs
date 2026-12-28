using System;
using System.Collections.Generic;
using Sandbox.ModAPI.Ingame;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI.Ingame;

namespace IngameScript
{
    public enum Role
    {
        Storage,
        Collector,
        Consumer,
        Processor
    }

    // Output is a Processor's GetInventory(1), else null. ReservePool: "" = the default pool, null = not a reserve.
    // A struct: the always-rescan rebuilds this list every cycle, and value semantics keep that from allocating per block.
    public struct ManagedBlock
    {
        public IMyTerminalBlock Block;
        public Role Role;
        public IMyInventory Input;
        public IMyInventory Output;
        public string ReservePool;
        public int Construct;
        public bool CatchAll;
        public AssemblerMark Mark;
        public double? Fill;

        public bool IsReserve => ReservePool != null;
        public bool Docked => Construct > 0;
    }

    public enum FeedKind { None, Reactor, GasGen, Refinery }

    // EvictForeign drains only what the block's own constraint rejects. KeepAll drains nothing (an unconfigured
    // reserve, so tagging it never empties it). KeepQuota drains a quota item's over-target excess and every non-quota
    // item. FeedQuota is KeepQuota whose fuel also goes to the reactors and gas generators, below its target too.
    // ToDemand drains a stack only into a demand target (a machine feed or a reserve deficit).
    public enum DrainMode { All, EvictForeign, KeepAll, KeepQuota, FeedQuota, ToDemand }

    public static class Roles
    {
        // A disassembling assembler runs its inventories in reverse: the output holds the items being taken apart
        // (it pulls them itself — never scatter them) and the input holds the produced materials.
        public static DrainMode InputDrainFor(Role role, bool disassembling) =>
            !disassembling && (role == Role.Consumer || role == Role.Processor) ? DrainMode.EvictForeign : DrainMode.All;

        public static DrainMode OutputDrainFor(bool disassembling) =>
            disassembling ? DrainMode.KeepAll : DrainMode.All;

        // Power is deliberately left out: a brownout passes on its own, and work moved elsewhere meanwhile would then
        // be done twice.
        public static bool IsOperational(IMyTerminalBlock block) =>
            block.IsFunctional && (block as IMyFunctionalBlock)?.Enabled != false;

        // A script can't read a refinery's recipes. The TDU Deuterium Processor's input admits cobalt and magnesium ore
        // because it turns them into deuterium ore (400:1, 200:1), never into their ingots.
        public static bool MakesDeuterium(IMyTerminalBlock block) => block.BlockDefinition.SubtypeName == "DeuteriumProcessor";

        public static bool IsCoMg(string oreKey) => oreKey == "Ore/Cobalt" || oreKey == "Ore/Magnesium";

        public static bool IsDisassembling(IMyTerminalBlock block) =>
            (block as IMyAssembler)?.Mode == MyAssemblerMode.Disassembly;

        // Keyed on ingame interfaces, so a modded machine subtyping a vanilla one needs no setup; an untyped one falls
        // back to Storage. The ice-fed Irrigation System is an IMyGasGenerator.
        public static Role Of(IMyTerminalBlock block) =>
            block is IMyRefinery || block is IMyAssembler ? Role.Processor
            : block is IMyReactor || block is IMyGasGenerator ? Role.Consumer
            : block is IMyShipDrill || block is IMyShipGrinder || block is IMyCollector ? Role.Collector
            : Role.Storage;

        // Assemblers return None: they pull their own ingredients.
        public static FeedKind FeedKindOf(IMyTerminalBlock block) =>
            block is IMyReactor ? FeedKind.Reactor
            : block is IMyGasGenerator ? FeedKind.GasGen
            : block is IMyRefinery ? FeedKind.Refinery
            : FeedKind.None;

        // The block's own constraint picks the fuel within the category, so modded fuels need no table.
        public static string FeedCategoryFor(FeedKind kind) =>
            kind == FeedKind.Reactor ? Categories.Ingots : kind == FeedKind.None ? null : Categories.Ores;

        // A fed machine's conveyor auto-pull would refill past the fill target and fight the feed. Write-on-change: a
        // terminal-property set is network-replicated.
        public static void DisableConveyorSystem(IMyTerminalBlock block)
        {
            var reactor = block as IMyReactor;
            if (reactor?.UseConveyorSystem == true) reactor.UseConveyorSystem = false;
            var gen = block as IMyGasGenerator;
            if (gen?.UseConveyorSystem == true) gen.UseConveyorSystem = false;
            var refinery = block as IMyRefinery;
            if (refinery?.UseConveyorSystem == true) refinery.UseConveyorSystem = false;
        }

        // An uncapped TransferItemTo fills the machine to max, so the move is capped to land the fill on its target.
        public static double FeedUnits(double roomVol, double perUnitVol, double stackUnits, bool usesFractions) =>
            roomVol <= 0 || perUnitVol <= 0 ? 0 : CapUnits(roomVol / perUnitVol, stackUnits, usesFractions);

        // A member whose share of a split would be under this fraction of its target drops out of the split, so a
        // small stack goes whole to the emptiest machines rather than costing a transfer per machine.
        public const double MinShare = 0.1;

        // Water-fill: pouring a stack into machines raises the emptiest to one common fill (a fraction of each one's
        // target), so a short supply leaves none empty while another sits full. Pouring in parts reaches the level
        // pouring the total would, so each placement needs only the stack in hand. fills ascend, paired with targets.
        public static double LevelShare(List<double> fills, List<double> targets, double volume, double fill, double target)
        {
            var n = fills.Count;
            if (n == 0) return 0;
            double sumT = 0, sumFT = 0, level = 0;
            var k = 0;
            for (; ; k++)
            {
                sumT += targets[k];
                sumFT += fills[k] * targets[k];
                level = (volume + sumFT) / sumT;
                if (k == n - 1 || level <= fills[k + 1]) break;
            }
            level = Math.Min(level, 1);
            while (k > 0 && level - fills[k] < MinShare)
            {
                sumT -= targets[k];
                sumFT -= fills[k] * targets[k];
                k--;
                level = Math.Min((volume + sumFT) / sumT, 1);
            }
            return Math.Max(0, level - fill) * target;
        }

        public static double CapUnits(double want, double stackUnits, bool usesFractions)
        {
            var units = want < stackUnits ? want : stackUnits;
            if (!usesFractions) units = Math.Floor(units);
            return units < 0 ? 0 : units;
        }

        // A remnant under this many units is useless and shows as a ~0 stack, so a capped move takes it along.
        public const double Dust = 0.01;

        public static bool LeavesDust(double units, double stackUnits) => stackUnits - units < Dust;

        // A whole-unit item's claim floors, so a gap under one unit claims nothing, and the game reports a transfer of
        // nothing as done. A count a fraction short (399.96 of 400 small tubes) would otherwise "move" forever.
        public static bool HasUnit(double units, MyItemType type) => units >= 1.0 || units > 0.0 && type.GetItemInfo().UsesFractions;

        // Through double, never float: MyFixedPoint's float operator scales in float, landing micro-units off on a
        // large or many-digit amount — a whole-stack move then strands a ~0 remnant.
        public static MyFixedPoint Amount(double units, MyInventoryItem item) =>
            LeavesDust(units, (double)item.Amount) ? item.Amount : (MyFixedPoint)units;

        // CanItemsBeAdded's "no" means a constraint rejection or no room for a unit, so it counts as foreign only when
        // a whole unit would fit on volume — honoring a manual over-fill at any level.
        public static bool IsForeign(double freeVol, double perUnitVol, bool canAddOne) =>
            !(freeVol < perUnitVol) && !canAddOne;
    }

    // The instances share one queue buffer, safe because the ledger walk reads one assembler at a time.
    public class AssemblerState : IAssemblerState
    {
        const string BlueprintPrefix = "MyObjectBuilder_BlueprintDefinition/";

        public IMyAssembler Assembler;
        public List<MyProductionItem> QueueBuffer;
        public List<MyInventoryItem> ItemBuffer;
        public Dictionary<string, float> Upgrades;

        public long Id => Assembler.EntityId;
        public string Name => Assembler.CustomName;
        public string Model => Assembler.BlockDefinition.SubtypeName;
        public int Construct { get; set; }
        public AssemblerMark Mark { get; set; }
        public bool IsReceiver { get; set; }

        // Survival kits have no cooperative mode and ignore the switch. Known by model rather than by setting it and
        // reading it back: every set is network-replicated, and one the game ignores would be retried on every build.
        public bool HasSwitch => !Model.Contains("SurvivalKit");
        bool? cooperates;
        // A specialised assembler (food, crystals, Prototech) shares no blueprint with a Main, so it could never help
        // one; that it can't build a steel plate tells it apart without a list of models. Asked once per scan.
        public bool CanCooperate => (bool)(cooperates ?? (cooperates = HasSwitch && CanUse("SteelPlate")));
        public bool Cooperative => Assembler.CooperativeMode;
        public void SetCooperative(bool on, bool dry)
        {
            if (!dry) Assembler.CooperativeMode = on;
        }

        // The game divides a blueprint's build time by the world speed multiplier times (the model's base speed +
        // its Productivity upgrades), so relative to other assemblers the multiplier cancels out. A PB can't read a
        // definition's base speed, hence the per-model values; an unlisted model counts as a vanilla assembler.
        public double Speed
        {
            get
            {
                Upgrades.Empty();
                (Assembler as IMyUpgradableBlock)?.FillUpgradesDictionary(Upgrades);
                float productivity;
                Upgrades.Get("Productivity", out productivity);
                var m = Model;
                return Math.Max(0.1, productivity + (m == "SX_Wade2" ? 5 : m == "BasicAssembler" ? 0.7
                    : m.Contains("SurvivalKit") ? 0.3 : 1));
            }
        }
        public bool IsWorking => Assembler.IsWorking;
        public bool IsOperational => Roles.IsOperational(Assembler);

        public bool IsDisassembling => Assembler.Mode == MyAssemblerMode.Disassembly;

        public void QueueInto(List<QueueEntry> into)
        {
            into.Empty();
            QueueBuffer.Empty();
            Assembler.GetQueue(QueueBuffer);
            foreach (var item in QueueBuffer)
                into.Push(new QueueEntry { Blueprint = item.BlueprintId.SubtypeName, Amount = (double)item.Amount });
        }

        public void OutputInto(Dictionary<string, double> into)
        {
            into.Empty();
            ItemBuffer.Empty();
            Assembler.GetInventory(1).GetItems(ItemBuffer);
            foreach (var item in ItemBuffer)
            {
                var key = ItemKey.Of(item.Type);
                double amount;
                into.Get(key, out amount);
                into[key] = amount + (double)item.Amount;
            }
        }

        // Parse can throw on a malformed id and CanUseBlueprint on an unknown one — either way the candidate is
        // not a usable blueprint, which is exactly what false means here.
        public bool CanUse(string blueprint)
        {
            try { return Assembler.CanUseBlueprint(MyDefinitionId.Parse(BlueprintPrefix + blueprint)); }
            catch (Exception) { return false; }
        }

        // No try/catch: the planner only appends CanUse-verified blueprints, so a throw here is a genuine fault
        // the scheduler's crash breaker should surface, not swallow. The game adds the units to the entry at `at`
        // when it holds the same blueprint; -1 appends, merging only with a matching last entry.
        public void Append(string blueprint, double amount, int at, bool dry)
        {
            if (!dry) Assembler.InsertQueueItem(at, MyDefinitionId.Parse(BlueprintPrefix + blueprint), amount);
        }

        public void ClearQueue(bool dry)
        {
            if (!dry) Assembler.ClearQueue();
        }

        // One removal per call, from the newest entry of the blueprint and never the unit in production, whose
        // progress would be lost — the planner sized the amount by the same rule, but the queue may have moved since.
        public double Trim(string blueprint, double amount, bool dry)
        {
            QueueBuffer.Empty();
            Assembler.GetQueue(QueueBuffer);
            for (var i = QueueBuffer.Count - 1; i >= 0; i--)
            {
                if (QueueBuffer[i].BlueprintId.SubtypeName != blueprint) continue;
                amount = Math.Min(amount, (double)QueueBuffer[i].Amount - (i == 0 ? 1 : 0));
                if (amount < 1) return 0;
                if (!dry) Assembler.RemoveQueueItem(i, amount);
                return amount;
            }
            return 0;
        }

        // Write-on-change: a mode set is network-replicated, so an already-matching mode writes nothing.
        public void SetDisassembling(bool on, bool dry)
        {
            var mode = on ? MyAssemblerMode.Disassembly : MyAssemblerMode.Assembly;
            if (!dry && Assembler.Mode != mode) Assembler.Mode = mode;
        }
    }
}
