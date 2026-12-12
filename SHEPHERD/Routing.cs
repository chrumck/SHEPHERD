using System.Collections.Generic;
using VRage;
using VRage.Game.ModAPI.Ingame;

namespace IngameScript
{
    // Routing and transfer share one contract so every indexed acceptor is a usable placement target. The defaults
    // are a plain container's: room for one unit is its only gate, and the whole stack moves.
    public abstract class CategoryAcceptor
    {
        public IMyInventory Inventory;
        public IEnumerable<string> AcceptedCategories;
        public bool IsCatchAll;
        public int Priority;
        // Active demand (a below-target machine): routes ahead of every container, and is the only target allowed to
        // pull a stack already sitting in an accepting container.
        public bool IsDemand;
        public string Label = "";
        // Diagnostics only, never read on the routing hot path.
        public virtual string Name => Label;
        // Constraint + volume in one network-free call: a bare CurrentVolume < MaxVolume test would pass a near-full
        // or type-filtered container.
        public virtual bool Accepts(MyItemType type) => Inventory.CanItemsBeAdded(1, type);
        // A CLAIM, not a query: a demand target may book the amount against its live model, so call it exactly
        // once per prepared placement and never speculatively.
        public virtual MyFixedPoint? ClaimTransferAmount(MyInventoryItem item) => null;
        // Gives back what the last claim booked, for a move that didn't happen.
        public virtual void Unclaim() { }
        public virtual void CompleteTransfer(double amount, bool moved) { }
    }

    // Built once per scan so routing a stack costs O(matching containers), not O(all containers).
    public class RoutingIndex : IComparer<CategoryAcceptor>
    {
        readonly Dictionary<string, List<CategoryAcceptor>> byCategory = new Dictionary<string, List<CategoryAcceptor>>();
        readonly List<CategoryAcceptor> catchAll = new List<CategoryAcceptor>();
        readonly Dictionary<CategoryAcceptor, int> scanIndex = new Dictionary<CategoryAcceptor, int>();
        // Route() is asked per stack examined and a build allocates and sorts three tiers, so each pair is built once.
        // Priorities hold for the index's life except a constrained refinery feed's, which the plan tick raises and
        // then calls Forget().
        readonly Dictionary<string, Dictionary<string, List<CategoryAcceptor>>> routes = new Dictionary<string, Dictionary<string, List<CategoryAcceptor>>>();

        public RoutingIndex(IEnumerable<CategoryAcceptor> acceptorsInScanOrder)
        {
            if (acceptorsInScanOrder == null) return;
            foreach (var acceptor in acceptorsInScanOrder)
            {
                // A repeat adds nothing: its first listing indexed it everywhere already.
                if (acceptor == null || scanIndex.ContainsKey(acceptor)) continue;
                scanIndex[acceptor] = scanIndex.Count;

                var cats = acceptor.AcceptedCategories;
                if (cats != null)
                    foreach (var cat in cats)
                    {
                        if (string.IsNullOrEmpty(cat)) continue;
                        List<CategoryAcceptor> list;
                        if (!byCategory.Get(cat, out list)) byCategory[cat] = list = new List<CategoryAcceptor>();
                        if (!list.Contains(acceptor)) list.Push(acceptor);
                    }

                if (acceptor.IsCatchAll) catchAll.Push(acceptor);
            }
        }

        // A machine registers under its kind's built-in feed category, so an overridden item (Ore/Ice=Ice) borrows the
        // demand acceptors of builtIn — else recategorizing a fuel would starve its machines. Storage is never
        // borrowed. The returned list is shared by every caller: never change it.
        public List<CategoryAcceptor> Route(string category, string builtIn = null)
        {
            Dictionary<string, List<CategoryAcceptor>> byBuiltIn;
            List<CategoryAcceptor> route;
            category = category ?? "";
            builtIn = builtIn ?? "";
            if (!routes.Get(category, out byBuiltIn)) routes[category] = byBuiltIn = new Dictionary<string, List<CategoryAcceptor>>();
            if (!byBuiltIn.Get(builtIn, out route)) byBuiltIn[builtIn] = route = Build(category, builtIn);
            return route;
        }

        public void Forget() => routes.Empty();

        // Nothing is indexed under "", so an empty category finds no acceptor.
        List<CategoryAcceptor> Build(string category, string builtIn)
        {
            var demandTier = new List<CategoryAcceptor>();
            var explicitTier = new List<CategoryAcceptor>();
            List<CategoryAcceptor> categoryAcceptors;
            if (byCategory.Get(category, out categoryAcceptors))
                foreach (var a in categoryAcceptors)
                    (a.IsDemand ? demandTier : explicitTier).Push(a);
            if (builtIn != category && byCategory.Get(builtIn, out categoryAcceptors))
                foreach (var a in categoryAcceptors)
                    if (a.IsDemand && !demandTier.Contains(a)) demandTier.Push(a);
            demandTier.Sort(this);
            explicitTier.Sort(this);

            var overflowTier = new List<CategoryAcceptor>();
            foreach (var c in catchAll)
                if (!demandTier.Contains(c) && !explicitTier.Contains(c)) overflowTier.Push(c);
            overflowTier.Sort(this);

            demandTier.AddRange(explicitTier);
            demandTier.AddRange(overflowTier);
            return demandTier;
        }

        // A catch-all holding the category only as overflow — it doesn't name the category itself.
        public bool InOverflow(CategoryAcceptor acceptor, string category)
        {
            List<CategoryAcceptor> named;
            return acceptor.IsCatchAll && !(category != null && byCategory.Get(category, out named) && named.Contains(acceptor));
        }

        // Borrowed machine demand is no home: once the machines fill, the rest would strand, so it stays "no route".
        public bool HasHome(string category) => catchAll.Count > 0 || category != null && byCategory.ContainsKey(category);

        // The tier order. The scan-index tiebreak makes it total, since List.Sort is unstable; an IComparer<T>, because
        // Comparison<T> is off the PB whitelist.
        public int Compare(CategoryAcceptor x, CategoryAcceptor y) =>
            x.Priority != y.Priority ? y.Priority.CompareTo(x.Priority) : scanIndex[x].CompareTo(scanIndex[y]);
    }
}
