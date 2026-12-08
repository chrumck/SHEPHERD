using System.Collections.Generic;

namespace IngameScript
{
    public enum KnowledgeKind { Blueprint, Yield }

    public struct KnowledgeRequest
    {
        public KnowledgeKind Kind;
        public string Key;
    }

    public class DiscoveryCoordinator
    {
        KnowledgeRequest active;
        KnowledgeRequest parked;

        public bool HasActive => active.Key != null;
        public KnowledgeRequest Active => active;
        public bool HasParkedBlueprint => parked.Key != null;
        public KnowledgeRequest ParkedBlueprint => parked;

        public void Reconcile(List<string> blueprints, List<string> yields)
        {
            if (active.Key != null && !(active.Kind == KnowledgeKind.Blueprint ? blueprints : yields).Contains(active.Key))
                active = default(KnowledgeRequest);
            if (parked.Key != null && !blueprints.Contains(parked.Key)) parked = default(KnowledgeRequest);
            if (active.Key != null) return;
            var key = parked.Key == null ? First(blueprints) : null;
            if (key != null) active = new KnowledgeRequest { Kind = KnowledgeKind.Blueprint, Key = key };
            else if ((key = First(yields)) != null) active = new KnowledgeRequest { Kind = KnowledgeKind.Yield, Key = key };
        }

        public void ParkBlueprint()
        {
            if (active.Kind == KnowledgeKind.Blueprint && active.Key != null)
            {
                parked = active;
                active = default(KnowledgeRequest);
            }
        }

        public void Resolve(KnowledgeKind kind, string key)
        {
            if (active.Kind == kind && active.Key == key) active = default(KnowledgeRequest);
            if (parked.Kind == kind && parked.Key == key) parked = default(KnowledgeRequest);
        }

        public void Reset() => active = parked = default(KnowledgeRequest);

        public bool HasBlueprint(string key) =>
            active.Kind == KnowledgeKind.Blueprint && active.Key == key || parked.Kind == KnowledgeKind.Blueprint && parked.Key == key;

        static string First(List<string> keys)
        {
            string first = null;
            foreach (var key in keys)
                if (first == null || string.CompareOrdinal(key, first) < 0) first = key;
            return first;
        }
    }

    public enum BlueprintPhase { Idle, Protecting, Queued, Observing, Manual }
    public enum BlueprintObservation { None, Learned, Manual }

    public class BlueprintProbe
    {
        Dictionary<string, double> baseline = new Dictionary<string, double>();
        Dictionary<string, double> output = new Dictionary<string, double>();
        readonly List<QueueEntry> queue = new List<QueueEntry>();
        // What the watched queue's known blueprints make: their output rising says nothing about the unknown one.
        readonly List<string> expected = new List<string>();
        long manualAssembler;
        string manualBlueprint, mainName;

        public BlueprintPhase Phase;
        public string Item;
        public long AssemblerId;
        public long ReservedAssemblerId => AssemblerId != 0 ? AssemblerId : manualAssembler;
        public string Blueprint;
        public bool NeedsObservation => Phase >= BlueprintPhase.Observing;
        // A batch, not one unit a fast assembler (or its Coops) would finish before the next observation looks. The
        // watched blueprint is named so the player can tell their batch from something else left unknown on the Main.
        public string Status => Phase == BlueprintPhase.Idle ? null : "learn " + Item + (Phase != BlueprintPhase.Manual
                ? Phase == BlueprintPhase.Protecting ? ": preparing" : ": probing"
                : mainName == null ? ": no Main assembler"
                : manualAssembler != 0 ? ": watching " + manualBlueprint + " on " + mainName : ": batch some on " + mainName);

        public void Plan(string item, List<AssemblerSnapshot> assemblers, List<CraftAction> actions)
        {
            if (Item != item || Phase == BlueprintPhase.Idle)
            {
                Reset();
                Item = item;
                Phase = BlueprintPhase.Protecting;
            }
            if (Phase != BlueprintPhase.Protecting) return;
            if (AssemblerId == 0)
            {
                var subtype = item.Cut(item.IndexOf('/') + 1);
                var stripped = subtype.Ends("Item") ? subtype.Cut(0, subtype.Length - 4) : null;
                var magazine = subtype + "Magazine";
                foreach (var snapshot in assemblers)
                {
                    var assembler = snapshot.State;
                    if (IsHomeMain(assembler)) mainName = assembler.Name;
                    if (!snapshot.QueueEmpty || !IsHomeMain(assembler) || !assembler.IsWorking || assembler.IsDisassembling
                        || HasAction(actions, assembler.Id)) continue;
                    var candidate = stripped != null && assembler.CanUse(stripped) ? stripped
                        : assembler.CanUse(magazine) ? magazine : null;
                    if (candidate == null) continue;
                    AssemblerId = assembler.Id;
                    Blueprint = candidate;
                    return;
                }
                Phase = BlueprintPhase.Manual;
                return;
            }

            var selected = default(AssemblerSnapshot);
            foreach (var snapshot in assemblers)
                if (snapshot.State.Id == AssemblerId) { selected = snapshot; break; }
            if (selected.State == null || !selected.QueueEmpty || !IsHomeMain(selected.State) || !selected.State.IsWorking
                || selected.State.IsDisassembling || HasAction(actions, AssemblerId))
            {
                AssemblerId = 0;
                Blueprint = null;
                return;
            }
            selected.State.OutputInto(baseline);
            actions.Push(new CraftAction { Kind = CraftActionKind.AppendAssembly, Assembler = selected.State, Blueprint = Blueprint, Amount = 1.0, Item = item });
            Phase = BlueprintPhase.Queued;
        }

        public void ProbeExecuted()
        {
            if (Phase == BlueprintPhase.Queued) Phase = BlueprintPhase.Observing;
        }

        public BlueprintObservation Observe(List<IAssemblerState> assemblers, ProductionFacts facts)
        {
            if (Phase == BlueprintPhase.Observing)
            {
                var assembler = Find(assemblers, AssemblerId);
                if (assembler == null) return BlueprintObservation.Manual;
                assembler.OutputInto(output);
                string other;
                var found = ProducedItem(out other);
                if (other != null) return BlueprintObservation.Manual;
                if (found) return BlueprintObservation.Learned;
                assembler.QueueInto(queue);
                return Queued(queue, Blueprint) <= 0 ? BlueprintObservation.Manual : BlueprintObservation.None;
            }
            if (Phase != BlueprintPhase.Manual) return BlueprintObservation.None;
            if (manualAssembler != 0)
            {
                var assembler = Find(assemblers, manualAssembler);
                if (assembler == null || !assembler.IsWorking) { ClearManualWatch(); return BlueprintObservation.None; }
                assembler.OutputInto(output);
                string other;
                var found = ProducedItem(out other);
                if (found && other == null) { Blueprint = manualBlueprint; return BlueprintObservation.Learned; }
                // It made one other item: the entry was something else left unknown. Remembering it for the session
                // stops it being watched again on every look.
                if (!found && other?.Length > 0) facts.Remember(other, manualBlueprint);
                assembler.QueueInto(queue);
                if (other != null || Queued(queue, manualBlueprint) <= 0) ClearManualWatch();
                return BlueprintObservation.None;
            }

            // Only the home Main: another assembler may be unable to make the item at all (a survival kit). SHEPHERD's
            // own work may share the queue, so only a lone unknown blueprint can be attributed.
            IAssemblerState main = null;
            foreach (var a in assemblers) if (IsHomeMain(a)) main = a;
            mainName = main?.Name;
            if (main == null || main.IsDisassembling || !main.IsWorking) return BlueprintObservation.None;
            main.QueueInto(queue);
            string unknown = null;
            expected.Empty();
            foreach (var e in queue)
                if (facts.IsBlueprintKnown(e.Blueprint)) expected.Push(facts.ItemOf(e.Blueprint));
                else if (unknown == null || unknown == e.Blueprint) unknown = e.Blueprint;
                else return BlueprintObservation.None;
            if (unknown == null) return BlueprintObservation.None;
            manualAssembler = main.Id;
            manualBlueprint = unknown;
            main.OutputInto(baseline);
            return BlueprintObservation.None;
        }

        static bool IsHomeMain(IAssemblerState a) => a.IsReceiver && a.Mark == AssemblerMark.Main && a.Construct == 0;

        public bool OwnsOutput(long id) => ReservedAssemblerId != 0 && ReservedAssemblerId == id;

        public void MakeManual()
        {
            AssemblerId = 0;
            Blueprint = null;
            Phase = BlueprintPhase.Manual;
        }

        public void Reset()
        {
            Item = Blueprint = mainName = null;
            AssemblerId = 0;
            Phase = BlueprintPhase.Idle;
            output.Empty();
            ClearManualWatch();
        }

        // Whether the item rose since the last reading; other is the one unexpected item that rose too, "" when several
        // did, null when none.
        bool ProducedItem(out string other)
        {
            other = null;
            var found = false;
            foreach (var pair in output)
            {
                double before;
                baseline.Get(pair.Key, out before);
                if (pair.Value <= before) continue;
                if (pair.Key == Item) found = true;
                else if (!expected.Contains(pair.Key)) other = other == null ? pair.Key : "";
            }
            // Each reading is compared with the last, not the first: a watched output isn't protected until the next
            // rescan, so the sort can empty it meanwhile, and a unit made after that never climbs back over the
            // first reading. A unit can't arrive and leave between two readings — a move takes two ticks.
            var last = baseline;
            baseline = output;
            output = last;
            return found;
        }

        void ClearManualWatch()
        {
            manualAssembler = 0;
            manualBlueprint = null;
            baseline.Empty();
            expected.Empty();
        }

        static bool HasAction(List<CraftAction> actions, long id)
        {
            foreach (var action in actions)
                if (action.Assembler != null && action.Assembler.Id == id) return true;
            return false;
        }

        static double Queued(List<QueueEntry> entries, string blueprint)
        {
            var amount = 0.0;
            foreach (var entry in entries)
                if (entry.Blueprint == blueprint) amount += entry.Amount;
            return amount;
        }

        static IAssemblerState Find(List<IAssemblerState> assemblers, long id)
        {
            foreach (var assembler in assemblers)
                if (assembler.Id == id) return assembler;
            return null;
        }
    }

    public enum YieldPhase { Idle, Draining, Ready, Feeding, Measuring }

    public class YieldSample
    {
        const double AmountEpsilon = 0.1;       // absorbs MyFixedPoint→double drift in the inventory reads

        readonly FeedRequest blocker = new FeedRequest("", "", 0.0);
        readonly List<string> keyScratch = new List<string>();
        FeedRequest request;
        bool stopped;
        double lastConsumed;
        double lastOutputTotal;
        double lastSeconds;
        double maxRate;
        int rateSamples;

        public YieldPhase Phase;
        public string Ore;
        public string Ingot;
        public long RefineryId;
        public bool Active => Phase != YieldPhase.Idle;
        public bool Drains => Phase == YieldPhase.Draining;
        public bool Holds => Phase >= YieldPhase.Ready;
        public string Status => !Active ? null : "learn " + Ore + (Phase == YieldPhase.Draining ? ": draining"
            : Phase == YieldPhase.Ready ? ": preparing"
            : stopped ? ": refinery stopped"
            : Phase == YieldPhase.Feeding ? ": feeding"
            : ": measuring");

        public bool Begin(string ore, string ingot, List<IRefineryFeed> feeds)
        {
            foreach (var feed in feeds)
            {
                if (feed.IsConstrained || !feed.CanTake(ore)) continue;
                Ore = ore;
                Ingot = ingot;
                RefineryId = feed.Id;
                Phase = YieldPhase.Draining;
                feed.Constrain(blocker);
                return true;
            }
            return false;
        }

        public void Bind(IRefineryFeed feed)
        {
            if (Active && feed.Id == RefineryId) feed.Constrain(request ?? blocker);
        }

        public List<OreYield> Advance(bool working, double inputItems, double oreInput,
            Dictionary<string, double> outputs, double sampleAmount, double floor, double nowSeconds)
        {
            if (Phase == YieldPhase.Draining)
            {
                if (inputItems <= 0.0 && outputs.Count == 0) Phase = YieldPhase.Ready;
                return null;
            }
            if (Phase == YieldPhase.Ready)
            {
                request = new FeedRequest(Ore, Ingot, sampleAmount);
                Phase = YieldPhase.Feeding;
                return null;
            }
            if (Phase == YieldPhase.Feeding && request.Delivered >= sampleAmount) Phase = YieldPhase.Measuring;
            var consumed = request.Delivered - oreInput;
            // Tampering poisons the sample (abandoned unrecorded): consumed falling (ore inserted), rising while the
            // refinery was off at both ends (theft), or rising far faster than the fastest pace seen (a refinery's pace
            // is near-constant, a grab is a step); or output falling (it is harvest-protected). The first two pace
            // readings set the baseline, so a startup ramp can't read as a grab, and a grab then slips past the rate guard.
            var outputTotal = 0.0;
            foreach (var amount in outputs.Values) outputTotal += amount;
            if (lastSeconds > 0.0)
            {
                var gained = consumed - lastConsumed;
                var seconds = nowSeconds - lastSeconds;
                var disturbed = gained < -AmountEpsilon || outputTotal < lastOutputTotal - AmountEpsilon
                    || gained > AmountEpsilon && !working && stopped;
                if (gained > AmountEpsilon && seconds > 0.0)
                {
                    var rate = gained / seconds;
                    if (rateSamples++ > 1 && rate > maxRate * 3.0) disturbed = true;
                    if (rate > maxRate) maxRate = rate;
                }
                if (disturbed) { Phase = YieldPhase.Idle; return null; }
            }
            stopped = !working;
            lastConsumed = consumed;
            lastOutputTotal = outputTotal;
            lastSeconds = nowSeconds;
            if (Phase != YieldPhase.Measuring || consumed < floor || outputs.Count == 0) return null;
            var learned = new List<OreYield>();
            keyScratch.Empty();
            keyScratch.AddRange(outputs.Keys);
            keyScratch.SortOrdinal();
            foreach (var key in keyScratch)
                if (outputs[key] > 0.0) learned.Push(new OreYield { Output = key, Ratio = outputs[key] / consumed });
            return learned.Count > 0 ? learned : null;
        }

        public double Delivered => request?.Delivered ?? 0.0;

        public void Reset()
        {
            Phase = YieldPhase.Idle;
            Ore = Ingot = null;
            RefineryId = 0;
            request = null;
            // Status reads it before the next sample's first observation refreshes it — stale true would flash
            // "refinery stopped" on the Ready→Feeding transition tick.
            stopped = false;
            lastSeconds = maxRate = 0.0;
            rateSamples = 0;
        }
    }
}
