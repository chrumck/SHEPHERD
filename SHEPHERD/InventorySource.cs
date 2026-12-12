using System.Collections.Generic;
using VRage;
using VRage.Game.ModAPI.Ingame;

namespace IngameScript
{
    // All instances share one item buffer, so only one source may be walked at a time: a Refresh silently overwrites
    // the previous walker's snapshot. Program's own reads borrow it only on ticks where no job walks a source. As an
    // acceptor it is the bottle sweep's return target: never in the routing index, so room for one unit is its only
    // gate.
    public class InventorySource : CategoryAcceptor, ISortSource
    {
        readonly List<MyInventoryItem> buffer;
        readonly CategoryOverrides overrides;    // stable for the PB's lifetime, so not rebound
        DrainMode mode;
        ReservePool pool;
        MyInventoryItem pendingItem;
        IMyInventory pendingTarget;
        CategoryAcceptor pendingAcceptor;
        MyFixedPoint? pendingAmount;             // null = whole stack
        bool pendingToFront;

        public InventorySource(IMyInventory inventory, List<MyInventoryItem> sharedBuffer, DrainMode drainMode, ReservePool reservePool, CategoryOverrides categoryOverrides)
        {
            buffer = sharedBuffer;
            overrides = categoryOverrides;
            Rebind(inventory, drainMode, reservePool);
        }

        public void Rebind(IMyInventory inventory, DrainMode drainMode, ReservePool reservePool)
        {
            Inventory = inventory;
            mode = drainMode;
            pool = reservePool;
        }

        public void Refresh()
        {
            buffer.Empty();
            Inventory.GetItems(buffer);
        }

        public int Count => buffer.Count;

        public string CategoryAt(int index) => Category.ForKey(KeyAt(index), overrides);

        public string KeyAt(int index) => ItemKey.Of(buffer[index].Type);

        public double AmountAt(int index) => (double)buffer[index].Amount;

        // Eviction is a rare safety net: SE input constraints reject foreign items on every insertion path, so it only
        // bites if a mod or game update drops a type already inside from the constraint. SortJob limits where a
        // ToDemand stack may go (DemandOnly).
        public bool ShouldDrain(int index)
        {
            if (mode == DrainMode.KeepAll) return false;
            if (mode == DrainMode.All || mode == DrainMode.ToDemand) return true;
            var type = buffer[index].Type;
            if (mode == DrainMode.KeepQuota)
            {
                if (pool == null) return true;
                var key = ItemKey.Of(type);
                Quota q;
                return !pool.Quotas.Get(key, out q) || Roles.HasUnit(pool.Excess(key), type);
            }
            var freeVol = (double)(float)Inventory.MaxVolume - (double)(float)Inventory.CurrentVolume;
            return Roles.IsForeign(freeVol, type.GetItemInfo().Volume, Inventory.CanItemsBeAdded(1, type));
        }

        public bool DemandOnly => mode == DrainMode.ToDemand;

        public bool IsSameAs(CategoryAcceptor acceptor) => acceptor.Inventory == Inventory;

        // Room for one unit, not the whole stack, so a near-full higher-priority target still qualifies: Commit tops it
        // off and the rest spills on. A Min quota's stock stays on reserve duty, so its surplus may go only to another
        // pool's intake. A refill tank only borrows a bottle.
        public bool CanPlaceAt(int index, CategoryAcceptor target)
        {
            Quota q;
            return (target is ReserveIntake || target is RefillStation || pool == null || !pool.Quotas.Get(KeyAt(index), out q) || q.Mode != QuotaMode.Min)
                && target.Accepts(buffer[index].Type);
        }

        // Captures the item by value so Commit can move it by id. A refill tank's lift skips the source cap and pool
        // count: the sweep returns the bottles here before any other job runs, and capped to the excess, a reserve's
        // bottles at or under target would never be refilled. The target is offered only the excess: it books what it
        // claims, and a reserve booked for a whole stack it never got would refuse that item from every other source
        // until the next recount.
        public void Prepare(int index, CategoryAcceptor target)
        {
            pendingItem = buffer[index];
            pendingTarget = target.Inventory;
            pendingAcceptor = target;
            var key = KeyAt(index);
            Quota q;
            var capped = !(target is RefillStation) && mode == DrainMode.KeepQuota && pool != null && pool.Quotas.Get(key, out q);
            var offer = capped
                ? new MyInventoryItem(pendingItem.Type, pendingItem.ItemId, Roles.Amount(Roles.CapUnits(pool.Excess(key), (double)pendingItem.Amount, pendingItem.Type.GetItemInfo().UsesFractions), pendingItem))
                : pendingItem;
            pendingAmount = target.ClaimTransferAmount(offer) ?? (capped ? offer.Amount : (MyFixedPoint?)null);
            // Decremented here so a sibling container sees the reduced excess this cycle; a short commit only
            // under-drains until the next recount.
            if (capped) pool.TookOut(key, (double)pendingAmount.Value);
            // A machine consumes its input front-first and greedy top-ups merge into the front stack, so a demand
            // delivery behind one would never be processed while its in-flight cover suppresses re-requesting.
            var feed = target as MachineFeed;
            pendingToFront = feed != null && feed.IsConstrained;
        }

        // The one conveyor-bound call, alone on its tick so the headroom under the bar absorbs a coincident GC pause.
        // Moving by item id makes the cross-tick split safe: a stack that shifted or vanished since Prepare moves nothing.
        public CommitResult Commit(bool dry)
        {
            if (pendingTarget == null) return CommitResult.ItemGone;
            // The game reports a transfer of nothing as done, and a "move" that moves nothing would be retried as
            // progress instead of trying the next target.
            var moved = !(pendingAmount <= 0) && (pendingToFront
                ? CommitToFront(dry)
                : !dry && Inventory.TransferItemTo(pendingTarget, pendingItem, pendingAmount));
            // Undone before the failure is classified: a claim that took the target's whole deficit would make a
            // refused move read as a full target, and the "can't reach" warning would never show.
            if (!moved) pendingAcceptor.Unclaim();
            var result = moved ? CommitResult.Moved : ClassifyFailure();
            pendingAcceptor.CompleteTransfer((double)(pendingAmount ?? pendingItem.Amount), moved);
            pendingAcceptor = null;
            return result;
        }

        // Only after a failed move, so a successful commit tick stays bare. One local re-read tells a stack taken or a
        // target filled meanwhile from a genuine refusal — only the last deserves "can't reach".
        CommitResult ClassifyFailure()
        {
            Refresh();
            foreach (var item in buffer)
                if (item.ItemId == pendingItem.ItemId)
                    return pendingAcceptor.Accepts(pendingItem.Type) ? CommitResult.Refused : CommitResult.TargetFull;
            return CommitResult.ItemGone;
        }

        // Only the index overload names a target slot, so the prepared item is re-located by id in a fresh local read.
        // stackIfPossible=false keeps the arrival its own front stack rather than trusting merge semantics near an index.
        bool CommitToFront(bool dry)
        {
            Refresh();
            for (var i = 0; i < buffer.Count; i++)
                if (buffer[i].ItemId == pendingItem.ItemId)
                    return !dry && Inventory.TransferItemTo(pendingTarget, i, 0, false, pendingAmount);
            return false;
        }
    }
}
