using System.Collections.Generic;

namespace IngameScript
{
    // A gas tank as a momentary refill station: bottles are lifted in through Intake and returned out of Contents.
    public interface IBottleTank
    {
        bool HasGas { get; }    // gas a refill can use now
        // Whether gas was consumed: the sweep cycles a stack through the tank until none is, so a stack bigger than
        // the tank's inventory still fills in one sweep.
        bool Refill(bool dry);
        CategoryAcceptor Intake { get; }
        ISortSource Contents { get; }
    }

    // A PB can't read a bottle's gas level; a refill that uses no gas is the only proof that a bottle is full.
    // IMyGasTank.RefillBottles() fills every bottle in a tank instantly and idempotently. Each storage stack (walked
    // high-index-first) not yet proven full is lifted into a tank as far as volume allows, refilled and returned, again
    // until a refill consumes no gas — so the tank's stored gas bounds the sweep, not its volume. Returned bottles
    // append above the downward cursor and are never re-lifted. Drain then empties bottles a user left in a tank. One
    // transfer per tick, find/commit split.
    public class BottleJob : CapYield, IStepJob
    {
        // Must differ from -1 (walked past index 0, advance): a returned bottle re-grows the source, so resetting a
        // spent -1 cursor to the top would re-lift it forever.
        const int Unset = int.MinValue;

        enum Phase { Scan, Refill, Return, Drain }

        readonly List<ISortSource> sources;   // never a tank
        readonly List<IBottleTank> tanks;
        int examineBudget;

        Phase phase;
        int srcCursor;
        int resumeIndex = Unset;   // not advanced on a lift: the return loops or advances it
        IBottleTank activeTank;
        ISortSource activeSource;
        bool lifted, refillConsumed, provenFull;
        long liftedStack;

        // Stacks proven full, left alone from then on: each needless round trip is two conveyor calls that can stall
        // the run. Only a character's own inventory drains a bottle, the game merges only stacks at the same gas
        // level, and a stack that moves gets a new id, so a proven stack stays full. Shared from sweep to sweep.
        public HashSet<long> FullStacks = new HashSet<long>();
        readonly HashSet<long> stillFull = new HashSet<long>();

        int drainTank;
        int drainSource;
        int warmTank, warmSource;  // where SendDry resumes
        bool drainRefilled;

        bool commitPending;
        ISortSource pendingSource;
        bool committingReturn;     // a failed return strands the tank; a failed lift doesn't
        string pendingReturnTank;
        bool done;

        public readonly List<string> StrandedTanks = new List<string>();

        public BottleJob(List<ISortSource> storageSources, List<IBottleTank> refillTanks, int examineBudgetPerStep)
        {
            sources = storageSources;
            tanks = refillTanks;
            examineBudget = examineBudgetPerStep > 0 ? examineBudgetPerStep : int.MaxValue;
        }

        public bool IsDone => done;

        // A dry sweep moves and fills nothing but still sends each tank a round trip, so the sweep's code has run once
        // before a real one needs it.
        public bool Dry;

        public StepResult Step()
        {
            if (tanks == null || sources == null) { done = true; return StepResult.Done; }

            // The commit tick fires only the prepared transfer. A failed Drain return gives up the whole tank (all
            // its bottles route the same way), else StepDrain would re-prepare the same dead move forever.
            if (commitPending)
            {
                commitPending = false;
                // A return adds its bottles as a new top stack, or merges them into one at the same level that gets a
                // trip of its own. Both reads share the transfer's run, so a stack put in meanwhile is never taken for
                // the returned one.
                var proving = committingReturn && provenFull;
                provenFull = false;
                var top = proving ? TopStack() : 0;
                var moved = pendingSource.Commit(Dry) == CommitResult.Moved;
                if (proving && moved && TopStack() != top) stillFull.Push(TopStack());
                lifted = moved && !committingReturn;
                if (committingReturn && !moved)
                {
                    RecordStranded(pendingReturnTank);
                    if (phase == Phase.Drain) NextDrainTank();
                }
                return Dry ? StepResult.Scanned : StepResult.Moved;
            }

            while (true)
            {
                if (phase == Phase.Refill)
                {
                    phase = Phase.Return;
                    // An earlier lift this sweep may have spent the gas Scan saw.
                    var gas = activeTank.HasGas;
                    refillConsumed = gas && activeTank.Refill(Dry);
                    provenFull = gas && lifted && !refillConsumed;
                    // What the tank had no room for stayed behind under the lifted stack's id, at the same level.
                    if (provenFull) stillFull.Push(liftedStack);
                    if (gas) return StepResult.Refilled;
                    continue;
                }
                if (phase == Phase.Return)
                {
                    phase = Phase.Scan;
                    if (!refillConsumed) resumeIndex--;
                    // No accept pre-check: the source just vacated these bottles, so it has room and is reachable.
                    if (PrepareReturn(activeTank, activeSource)) return StepResult.Found;
                    provenFull = false;
                    continue;
                }
                if (phase == Phase.Scan)
                {
                    var r = ScanForBottle();
                    if (r != StepResult.Done) return r;
                    phase = Phase.Drain;
                    continue;
                }

                var d = StepDrain();
                if (d == StepResult.Done)
                {
                    // A dry return never lands, so the tanks it left "stranded" are not.
                    if (Dry)
                    {
                        if (!SendDry()) return StepResult.Scanned;
                        StrandedTanks.Empty();
                    }
                    // Only what this sweep saw or proved, so stacks long gone don't pile up.
                    FullStacks.Empty();
                    foreach (var id in stillFull) FullStacks.Push(id);
                    done = true;
                    return StepResult.Done;
                }
                return d;
            }
        }

        StepResult ScanForBottle()
        {
            var examined = 0;
            while (srcCursor < sources.Count)
            {
                var src = sources[srcCursor];
                if (src == null) { srcCursor++; resumeIndex = Unset; continue; }

                src.Refresh();
                var n = src.Count;
                if (resumeIndex == Unset || resumeIndex >= n) resumeIndex = n - 1;

                while (resumeIndex >= 0)
                {
                    if (examined >= examineBudget || Full()) return StepResult.Scanned;
                    var i = resumeIndex; examined++;
                    // A bottle no tank takes is offered to every tank, so each offer draws the budget.
                    if (Category.IsBottle(src.KeyAt(i)))
                    if (FullStacks.Contains(src.IdAt(i))) stillFull.Push(src.IdAt(i));
                    else foreach (var t in tanks)
                    {
                        examined++;
                        if (t == null || !src.CanPlaceAt(i, t.Intake)) continue;
                        Pend(src, i, t.Intake, null);
                        activeTank = t;
                        activeSource = src;
                        liftedStack = src.IdAt(i);
                        phase = Phase.Refill;
                        return StepResult.Found;   // resumeIndex stays on this stack for Decide
                    }
                    resumeIndex--;
                }

                srcCursor++; resumeIndex = Unset;
                if (++examined >= examineBudget || Full()) return StepResult.Scanned;
            }
            return StepResult.Done;
        }

        // Refills a tank once before draining it, so a stray bottle leaves full.
        StepResult StepDrain()
        {
            var examined = 0;
            while (drainTank < tanks.Count)
            {
                if (examined >= examineBudget || Full()) return StepResult.Scanned;
                var t = tanks[drainTank];
                if (t == null) { NextDrainTank(); examined++; continue; }

                if (t.HasGas && !drainRefilled) { drainRefilled = true; t.Refill(Dry); return StepResult.Refilled; }

                var src = t.Contents;
                src.Refresh();
                examined++;
                var n = src.Count;
                if (n <= 0) { NextDrainTank(); continue; }

                var idx = n - 1;
                while (drainSource < sources.Count)
                {
                    if (examined >= examineBudget || Full()) return StepResult.Scanned;
                    examined++;
                    var dest = sources[drainSource++] as CategoryAcceptor;
                    if (dest == null || !src.CanPlaceAt(idx, dest)) continue;
                    drainSource = 0;
                    Pend(src, idx, dest, t);
                    return StepResult.Found;
                }
                // All of a tank's bottles route the same way, so one with no taker strands the whole tank.
                RecordStranded(t.Intake.Name);
                NextDrainTank();
            }
            return StepResult.Done;
        }

        bool PrepareReturn(IBottleTank t, ISortSource dest)
        {
            var acc = dest as CategoryAcceptor;
            if (acc == null) return false;
            var src = t.Contents;
            src.Refresh();
            var n = src.Count;
            if (n <= 0) return false;
            Pend(src, n - 1, acc, t);
            return true;
        }

        // A return names the tank it empties: a failed one strands that tank.
        void Pend(ISortSource src, int index, CategoryAcceptor target, IBottleTank returnFrom)
        {
            src.Prepare(index, target);
            pendingSource = src;
            committingReturn = returnFrom != null;
            pendingReturnTank = returnFrom?.Intake.Name;
            commitPending = true;
        }

        // Budgeted per source: the empty sources ahead of the first stack are walked again for every tank.
        bool SendDry()
        {
            var examined = 0;
            for (; warmTank < tanks.Count; warmTank++, warmSource = 0)
            {
                var t = tanks[warmTank];
                for (; t != null && warmSource < sources.Count; warmSource++)
                {
                    if (examined++ >= examineBudget || Full()) return false;
                    var src = sources[warmSource];
                    if (src == null) continue;
                    src.Refresh();
                    if (src.Count == 0) continue;
                    src.CanPlaceAt(0, t.Intake);
                    src.Prepare(0, t.Intake);
                    src.Commit(true);
                    t.Refill(true);
                    if (PrepareReturn(t, src)) pendingSource.Commit(true);
                    commitPending = false;
                    activeSource = src;
                    stillFull.Push(TopStack());
                    break;
                }
            }
            return true;
        }

        long TopStack()
        {
            activeSource.Refresh();
            return activeSource.Count > 0 ? activeSource.IdAt(activeSource.Count - 1) : 0;
        }

        void NextDrainTank() { drainTank++; drainRefilled = false; drainSource = 0; }

        void RecordStranded(string tankName)
        {
            if (!StrandedTanks.Contains(tankName)) StrandedTanks.Push(tankName);
        }
    }
}
