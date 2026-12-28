using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems;
using Sandbox.ModAPI.Ingame;
using Sandbox.ModAPI.Interfaces;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI.Ingame;
using VRage.Game.ModAPI.Ingame.Utilities;
using VRage.Game.ObjectBuilders.Definitions;
using VRageMath;

namespace IngameScript
{
    // At most one transfer and one panel render per tick: the limiter charges a run's total.
    public partial class Program : MyGridProgram
    {
        #region mdk preserve
        // SHEPHERD inventory sorter. Copyright (C) 2026 Tomasz Dobrowolski. GPL-3.0-or-later, without any
        // warranty. Source and full license: github.com/chrumck/SHEPHERD
        // Setup, tags, and categories: README.md.
        // Settings live in this programmable block's Custom Data, [Settings] section (README "Settings"),
        // so a script update never resets them.
        #endregion

        const string ScriptVersion = "1.0.85";

        // Each item examined and each source finished draws it down, so one Step() is bounded whatever the grid size.
        // Higher shortens the idle full-scan cycle but pushes on both the peak and the average bar.
        const int ExamineBudget = 100;

        // Bounds each classify tick so a scan run can't grow past the peak bar with grid size.
        const int ClassifyBudget = 200;
        const double DiscoverYieldFloor = 100.0;
        const double DiscoverYieldSample = 110.0;

        // The probe is cheap, so its interval is set by how long a stale scope is tolerable; the cooldown bounds a
        // grid dismantled block by block, where every probe would otherwise discard the pass that just restarted.
        const double ScopeProbeSeconds = 2.0;
        const double ScopeTripCooldownSeconds = 10.0;

        // On a large conveyor network transfers sit just over the peak bar every few seconds; logging each back-off
        // pushed every other message out of the log.
        const double BackoffLogQuietSeconds = 60.0;
        const double StartupLogSeconds = 180.0;    // how long after a start every run over the peak bar is logged
        const double RunGapLogSeconds = 5.0;       // 3x the slowest cadence's gap
        const double LateFirstRunSeconds = 1.0;
        // First calls compile for tens of ms each and spike pacing allows only two long runs per window, so a start's
        // packed run takes steps up to this to fit several cold calls in one run.
        const double PackMs = 150.0;
        // Well inside the limiter's per-PB startup allowance (about a minute), so the cold first calls land in it.
        const double DefaultStartupSeconds = 45.0;

        // The refractory after each transfer caps Update10 at 1.5–2 moves a second against Update1's ~3, so Update1 pays
        // only for a backlog: this many moves within the window, faster than a busy base's harvests and top-ups come.
        const int BacklogMoves = 8;
        const double BacklogWindowSeconds = 6.0;

        // Unless a demand target wants the stack: one transfer moves a whole stack, so waiting turns a move every
        // cycle into one per interval.
        const double HarvestSeconds = 15.0;

        // The limiter passes this (::-1 peak, ::-2 average) at its last offense before punishing.
        const string GracefulShutDownArg = "GracefulShutDown::";

        const int LogCapacity = 40;

        // Each panel redraws about this often, whatever the wake rate: at Update1 every cheap run drew one, ~50 writes a
        // second, and a panel write sometimes stalls its run for ms of engine time no script check can foresee.
        const double PanelSeconds = 1.0;
        // While throttled the limiter charges each run ÷ sim, and a stalled panel write is the run it most often
        // charges over the bar, so fewer writes then means fewer offenses.
        const double ThrottledPanelSeconds = 5.0;

        // Across connectors because a PB manages its docked grids too; a receiver narrows that to the PBs that would
        // manage the same blocks (StandingBy).
        const string LeadChannel = "SHEPHERD";
        const TransmissionDistance LeadRange = TransmissionDistance.ConnectedConstructs;

        // The sections the writer owns. [Production] holds the one disassembler SHEPHERD switched, so a recompile can
        // tell it from a user's own Disassembly mode. The user's sections and comments are left untouched, except that
        // a learn save sets the learned keys in [Reserve...].
        const string CategoriesSection = "Categories";
        const string ProductionSection = "Production";
        const string RecipesSection = "Recipes";
        const string YieldsSection = "Yields";
        const string DisassemblerKey = "disassembler";
        // The user's section; SHEPHERD only adds the keys it lacks, so every setting is listed in Custom Data.
        const string SettingsSection = "Settings";
        // In the README's order, which AddMissing keeps when it appends missing keys. Each rule is {low, high,
        // default}; priority is any whole number and the switches are true/false.
        static readonly string[] SettingKeys = ("utcOffsetHours,reactorFillPct,gasGenFillPct,refineryFillPct,bottleSweepMinutes,"
            + "sortPassSeconds,priority,factionShare,dockedProduction,dockedFuel,autoUnloadShip,feedCoMgToD2Processor,feedConsumersFromReserve,peakMs,"
            + "parkSim,resumeSim,parkCalmSeconds,backoffSim,spikeMs,spikeWindowSeconds,startupSeconds,statusWrapChars").Split(',');
        // The three fills sit at their FeedKind's value, so a fed kind indexes its own.
        const int UtcOffset = 0, ReactorFill = 1, GasGenFill = 2, RefineryFill = 3, BottleSweep = 4, SortPass = 5, Priority = 6,
            FactionShare = 7, DockedProduction = 8, DockedFuel = 9, AutoUnload = 10, FeedCoMgToD2 = 11, FeedFromReserve = 12, PeakMs = 13,
            ParkSim = 14, ResumeSim = 15, ParkCalm = 16, BackoffSim = 17, SpikeMs = 18, SpikeWindow = 19, Startup = 20, StatusWrap = 21;
        readonly double[] SettingRules =
        {
            -14, 14, 0,
            0, 100, 15,
            0, 100, 50,
            0, 100, 30,
            0, 1e6, 3,
            0, 1e6, 60,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0, 0, 0,
            0.001, 1000, Pacer.DefaultPeakMs,
            0, 0.99, Pacer.DefaultParkSim,
            0, 1, Pacer.DefaultResumeSim,
            0, 1e6, Pacer.DefaultParkCalmSec,
            0, 1, Pacer.DefaultBackoffSim,
            0.001, 1000, Pacer.DefaultSpikeMs,
            0, 1e6, Pacer.DefaultSpikeWindowSec,
            0, 1e6, DefaultStartupSeconds,
            0, 1000, 40
        };

        // The probe's own buffer, not blockBuffer: the classify cursor iterates blockBuffer across ticks, so
        // re-counting into it mid-pass would shift the list under the cursor.
        readonly List<IMyTerminalBlock> blockBuffer = new List<IMyTerminalBlock>(), scopeBuffer = new List<IMyTerminalBlock>();
        readonly List<IMyShipConnector> connectorBuffer = new List<IMyShipConnector>();
        // scope is rebuilt at each fetch, and on each heartbeat while standing by, when no fetch runs. probeScope is the
        // tripwire's reading, kept apart from scope, which the in-flight classify reads.
        readonly ManagedScope scope = new ManagedScope(), probeScope = new ManagedScope();
        readonly List<MyInventoryItem> itemBuffer = new List<MyInventoryItem>();
        readonly List<ISortSource> sortSources = new List<ISortSource>();
        readonly List<LedgerKind> ledgerKinds = new List<LedgerKind>();           // parallel to sortSources
        readonly List<ReservePool> countPools = new List<ReservePool>();          // parallel to sortSources
        // builtAssemblers is filled across the build's ticks and swapped in on its last: an observe tick between build
        // steps reads assemblerStates, and a half-filled list would read as a vanished assembler.
        List<IAssemblerState> assemblerStates = new List<IAssemblerState>(), builtAssemblers = new List<IAssemblerState>();
        int buildCursor, builtSources;
        readonly List<MyProductionItem> productionQueueBuffer = new List<MyProductionItem>();
        readonly Dictionary<string, float> upgradeBuffer = new Dictionary<string, float>();
        readonly ProductionFacts productionFacts = new ProductionFacts();
        // Bound once: a per-cycle method-group conversion for the refinery feeds or the plan would allocate.
        readonly Func<string, bool> openRefineryTakes, ingotRoomProbe;
        readonly Func<bool> full;      // the run is past half the instruction cap; every step loop yields then
        readonly HashSet<string> sampleReservedOres = new HashSet<string>();
        readonly ProductionLedger productionLedger = new ProductionLedger();
        readonly LedgerJob ledgerJob;    // pooled: re-armed per cycle, never reallocated
        readonly CraftPlanner craftPlanner = new CraftPlanner();
        readonly CraftJob craftJob = new CraftJob();
        readonly RefinePlanner refinePlanner = new RefinePlanner();
        readonly DiscoveryCoordinator discovery = new DiscoveryCoordinator();
        readonly BlueprintProbe blueprintProbe = new BlueprintProbe();
        readonly MarkCheck markCheck = new MarkCheck();
        readonly YieldSample yieldSample = new YieldSample();
        readonly Dictionary<string, double> yieldInput = new Dictionary<string, double>();
        readonly Dictionary<string, double> yieldOutput = new Dictionary<string, double>();
        readonly List<IRefineryFeed> refineryFeeds = new List<IRefineryFeed>();
        readonly LevelFill[] levelFills = new LevelFill[4];   // by FeedKind, fresh each build
        readonly PhaseJob planJob;
        bool planHalf;      // the plan's craft half ran; the refine half is next
        readonly ProductionStatus production;
        // One scratch list for every section a flush or reload hands the store, each filled just before its use.
        readonly List<KeyValuePair<string, string>> configEntries = new List<KeyValuePair<string, string>>();
        bool fillSettings;         // the last reload found [Settings] keys missing
        RoutingIndex cycleRouting;       // built at the build phase, consumed when the plan tick enqueues the sort
        List<ManagedBlock> managedBlocks;
        long persistedDisassembler;      // the tracking state as last written, so a flush fires only on the edge
        readonly double[] settings = new double[SettingKeys.Length];
        readonly PeerElection election = new PeerElection();
        readonly IMyBroadcastListener leadListener;
        string leader;                   // the live peer this PB stands by for; null while it does the work
        bool warmedUp;             // the dry cycle has run
        bool dryEnd;            // it ended in this cycle
        bool dryFlush;          // the dry cycle's config save is due
        int dryRuns;            // dry cycles queued since compile
        readonly CraftJob dryCraft = new CraftJob { Dry = true };
        readonly List<CraftAction> dryActions = new List<CraftAction>();
        readonly List<string> standbyLines = new List<string>();   // "<leader> leads", refilled on a lead change
        readonly List<CategoryAcceptor> acceptors = new List<CategoryAcceptor>();
        readonly Pacer pacer = new Pacer();
        readonly RunStats stats = new RunStats();
        readonly MessageLog messageLog = new MessageLog(LogCapacity);
        readonly StringBuilder renderBuffer = new StringBuilder();

        readonly ClassifyCursor classifyCursor = new ClassifyCursor();
        readonly CycleDriver driver = new CycleDriver();
        readonly PhaseJob fetchJob;      // the phase jobs are pooled: re-armed per cycle, never reallocated
        readonly PhaseJob classifyJob;
        readonly PhaseJob buildJob;
        List<IBottleTank> bottleTanks;
        readonly HashSet<long> fullBottles = new HashSet<long>();
        double secsSinceBottleSweep = 1e9;   // past any interval: users expect bottles filled right on startup
        bool activelyWorking;      // true while a sweep is moving items — the health word; a clean pass clears it
        bool backlog;              // moves are queueing faster than a trickle — the only thing that earns Update1
        // Outputs due this cycle map sort-source index → processor id. A due output is stamped only once a sort pass
        // has walked it, so a capped pass that never reached it leaves it due.
        readonly Dictionary<long, double> harvestedAt = new Dictionary<long, double>();
        readonly Dictionary<int, long> dueOutputs = new Dictionary<int, long>();
        // What last tick did → THIS tick's LastRunTimeMs is that kind's cost (one tick late). Its job and panel, for
        // the slow and throttling lines: only the job tells our own cold path from an outside stall in a catch-all othr
        // run. The prev* fields hold the run before this one as the last* ones held it when this run began: the run
        // LogPacing reports.
        RunKind lastTickKind, prevKind;
        string lastJob, lastPanel, prevJob, prevPanel;
        bool lastBeat, prevBeat;   // the run sent the election heartbeat
        int lastBackoffs;          // last-seen Pacer.Backoffs → a fresh breach back-off engaged
        int lastEscalations;       // last-seen Pacer.Escalations → a back-off escalated to a park
        int lastSpikes;            // last-seen Pacer.Spikes → a run over the spike bar
        double lastBackoffSec = -BackoffLogQuietSeconds;
        DateTime lastRunWallClock = DateTime.UtcNow; // wall-clock of the previous run → the sim-speed estimate's denominator
        DateTime startedAt = DateTime.UtcNow;   // the compile, then the first run (Tick)
        bool ran;
        DateTime runStart;
        bool starting;             // this run is within startupSeconds of the start
        bool panelsDrawn;          // every panel of a finished scan has drawn once
        bool heavyRun;             // the pacer allowed a heavy call when this run began
        int runInstructions;       // the previous run's instruction count, for its slow line
        int stepPeak;              // the most instructions one step or render has used
        double gameSeconds;                          // lifetime game-time clock for the yield sample's pace deltas
        int scopeBlocks;
        double lastScopeProbeSec;
        double lastScopeTripSec = -ScopeTripCooldownSeconds;
        bool simParkLogged;        // last-seen Pacer.SimParked → log only the park/resume edges
        bool discoveryObserveTurn;
        string echoText;
        readonly StateChannel learnStates;     // each learn sweep: the preview of what leaving the mode would save
        readonly StateChannel learnSkips;      // each learn sweep: tagged containers that don't teach, and why (log-only)
        readonly StateChannel noRouteStates;   // sort lap; log-only, since the category row already shows ──no route──
        readonly StateChannel unreachableStates; // sort lap: a target that reports room but can't be reached, a short pool with none
        readonly StateChannel bottleStates;    // recomputed when a bottle sweep completes (stranded tanks)
        readonly StateChannel reserveStates;   // recomputed each cycle's source build (reserve setup problems)
        readonly StateChannel shipPoolStates;  // same cadence, log-only: the same notes about a ship's pools
        readonly HashSet<string> homePools = new HashSet<string>();   // pools with a container on our own construct
        readonly Dictionary<string, string> allFirstPool = new Dictionary<string, string>();
        readonly StateChannel quotaStates;     // recomputed each reload (quota semantics)
        // The status panel's message blocks, in render order, and the stand-by panel's one. Fixed instances filled in
        // place by their owners, so a render neither allocates nor rebuilds them.
        readonly List<List<string>> statusMessages, standbyMessages;
        // Keyed by pool name ("" = the bare pool). Read only at startup and on a reload, never per cycle.
        readonly Dictionary<string, ReservePool> reservePools = new Dictionary<string, ReservePool>();
        // Read only at startup and on a reload, never per cycle; memory is the source of truth.
        readonly CategoryOverrides categoryOverrides = new CategoryOverrides();
        string lastFlushSignature = "";   // of the managed sections as last read or written: a no-change flush skips
        string loadedConfig;       // Custom Data as last read or written: any other text is an edit not yet loaded
        bool flushPending;         // a managed-section change awaiting its own Save tick
        bool learnMode;
        bool learnSaving;          // `learn` ran again: one more sweep, so the save matches the arrangement right now
        bool learnCommit;          // learned reserve lines ride the next flush, then the config reloads
        readonly PlacementLearner learner = new PlacementLearner();
        readonly PhaseJob learnJob;
        readonly List<Destination> learnTeachers = new List<Destination>();
        readonly List<string> learnTokens = new List<string>();                 // parallel to learnTeachers
        List<ReserveContainer> learnReserves;
        int learnCursor;
        double sortPassStartSec;
        int sortStart;             // where the next sort pass begins, carried across cycles so a capped pass resumes
        int lapFinished;           // sources finished across this lap's passes
        // The sort diagnostics of the current lap (these two lists), kept across capped passes and committed only once
        // every source has been visited — a partial pass can't tell a cleared state from one it simply didn't reach.
        readonly List<UnreachableRoute> lapUnreachable = new List<UnreachableRoute>();
        readonly List<string> lapNoRoute = new List<string>();
        int movesThisCycle, windowMoves;
        double windowStartSec;
        bool passCapped, fastMoves;  // the sort pass hit its cap with the lap unfinished; moves came at a backlog's rate
        int cycleCount;           // completed sort cycles since compile or the last statsReset
        int renderCursor;          // rotates the panels so at most one is built per tick
        double lastRenderSec = -1e9;
        int lastManaged, lastDest; // cached scan counts so the status readout can render every tick, not just at scan
        IMyTextSurface statusLcd, debugLcd, logLcd;
        List<ReserveContainer> reserveLcds;
        List<Destination> stockLcds;
        List<IMyLightingBlock> lights;
        List<IMyTextSurface> lightScreens;
        readonly List<string> stockKeys = new List<string>();   // the stock LCDs' item keys; stockCategories is parallel
        readonly List<string> stockCategories = new List<string>();
        bool stockStale;
        List<Destination> destinations;
        readonly List<CategoryFill> categoryFills = new List<CategoryFill>();
        readonly List<string> customCategories = new List<string>();
        // The fill rows change only at a cycle's build and are refilled in place, so a status render allocates only
        // the final WriteText string. This one is the last row while any [SHEPHERD:*] container exists: the summed
        // catch-all fill, the one figure every category without its own container shares.
        readonly CategoryFill catchAllRow = new CategoryFill("catch-all");
        readonly List<ReservePool> reserveFillPools = new List<ReservePool>();   // rebuilt only on a reload
        readonly List<CategoryFill> reserveFills = new List<CategoryFill>();       // parallel to reserveFillPools

        public Program()
        {
            // One StateChannel per recompute cadence, so no channel prunes another's states. Every channel logs entry
            // edges; only those in statusMessages also render.
            learnStates = new StateChannel(Log);
            learnSkips = new StateChannel(Log);
            noRouteStates = new StateChannel(Log);
            unreachableStates = new StateChannel(Log);
            bottleStates = new StateChannel(Log);
            reserveStates = new StateChannel(Log);
            shipPoolStates = new StateChannel(Log);
            quotaStates = new StateChannel(Log);
            production = new ProductionStatus(Log);
            statusMessages = new List<List<string>> { learnStates.Current, production.Actions, production.States,
                unreachableStates.Current, bottleStates.Current, reserveStates.Current, quotaStates.Current };
            standbyMessages = new List<List<string>> { standbyLines };
            ingotRoomProbe = IngotHasHome;
            openRefineryTakes = OpenRefineryTakes;
            full = () => Runtime.CurrentInstructionCount > Runtime.MaxInstructionCount / 2;
            classifyCursor.Full = full;
            foreach (var cat in Categories.All) categoryFills.Push(new CategoryFill(cat));
            fetchJob = new PhaseJob(FetchPhase, StepResult.Fetched);
            classifyJob = new PhaseJob(ClassifyPhase, StepResult.Classified);
            buildJob = new PhaseJob(BuildPhase, StepResult.Classified);
            ledgerJob = new LedgerJob(productionLedger, productionFacts, reservePools, ExamineBudget) { Full = full };
            planJob = new PhaseJob(PlanPhase, StepResult.Planned);
            learnJob = new PhaseJob(LearnStep, StepResult.Classified);
            leadListener = IGC.RegisterBroadcastListener(LeadChannel);

            // The cold first runs must be over within the limiter's startup allowance.
            activelyWorking = backlog = true;
            Runtime.UpdateFrequency = UpdateFrequency.Update1;
            ShowCommandResult(null);
            // Config first, so the very first log stamp already carries the configured clock offset.
            var loaded = ReloadConfig();
            Log("v" + ScriptVersion + " started");
            Log(loaded);
        }

        public void Main(string argument, UpdateType updateSource)
        {
            if ((updateSource & (UpdateType.Update1 | UpdateType.Update10 | UpdateType.Update100)) != 0)
            {
                Tick();
                runInstructions = Runtime.CurrentInstructionCount;
                return;
            }

            // The next tick reads this run's ms, so book the previous tick's sample now, else a command's cost lands
            // on whatever the last tick did.
            stats.Record(Runtime.LastRunTimeMs, lastTickKind);
            lastTickKind = RunKind.Command;
            lastJob = argument;
            lastPanel = null;
            lastBeat = false;
            // The limiter's last warning: drop the work, hold every heavy call and park until the offense window ages
            // out. A stand-down is pacing, not a fault, so discovery survives it; its state is rebuilt into fresh feeds
            // every cycle.
            if (argument != null && argument.Starts(GracefulShutDownArg))
            {
                pacer.StandDown();
                ResetWork();
                ApplyCadence(pacer.NextCadence(false));
                Log("standing down (" + argument + ")");
            }
            // Obsolete since edits reload on their own; kept so a timer, button or program still running it isn't
            // answered "unrecognized command", and says so to have it dropped.
            else if (argument == "configReload") ShowCommandResult("configReload is obsolete - edits load by themselves\n" + ApplyConfig());
            else if (argument == "learn") ShowCommandResult(ToggleLearn());
            else if (argument == "unloadShip") ShowCommandResult(UnloadShips());
            else if (argument == "abortLearn") ShowCommandResult(AbortLearn());
            else if (argument == "statsReset")
            {
                stats.Reset();
                pacer.ResetCounters();
                // cycleCount too, else lifetime cycles beside a just-zeroed uptime reads as nonsense
                lastBackoffs = lastEscalations = cycleCount = 0;
                ShowCommandResult("run stats reset");
            }
            // A bare run (a timer or button with no argument) is not a mistyped command.
            else if (!string.IsNullOrEmpty(argument)) ShowCommandResult("unrecognized command");
            // TimeSinceLastRun on the next tick counts from THIS run, so the wall clock must too — else the sim
            // estimate's game/wall intervals diverge and a command run reads as a spurious lag dip.
            lastRunWallClock = DateTime.UtcNow;
            runInstructions = Runtime.CurrentInstructionCount;
        }

        // The CycleDriver steps one job per run, so no two expensive operations share a run.
        void Tick()
        {
            // A PB can't read its own in-run time, so this is the previous tick's cost.
            var lastRunMs = Runtime.LastRunTimeMs;
            var dt = Runtime.TimeSinceLastRun.TotalSeconds; // game time: under lag it under-runs the wall clock
            var now = DateTime.UtcNow;                      // by the sim ratio the limiter divides each run's ms by
            runStart = now;
            // A PB compiled while switched off first runs once switched on, and the limiter's allowance starts at that
            // run, so the startup window must too. The first run's elapsed time spans that wait, which is no uptime.
            if (!ran)
            {
                ran = true;
                dt = 0.0;
                var late = (now - startedAt).TotalSeconds;
                if (late > LateFirstRunSeconds) Log("first run " + late.ToString("0") + " s after compile");
                startedAt = now;
            }
            starting = (now - startedAt).TotalSeconds < settings[Startup];
            var wall = (now - lastRunWallClock).TotalSeconds;
            lastRunWallClock = now;
            // Game time only passes between runs while the world ticks, so a long gap means the server left this PB
            // unrun: one way a peer's heartbeats go missing after a server restart.
            secsSinceBottleSweep += dt;
            var gap = dt > RunGapLogSeconds && gameSeconds > 0.0;
            if (gap) Log("no run for " + dt.ToString("0.0") + " s (wall " + wall.ToString("0.0") + " s)");
            prevKind = lastTickKind;                // the run whose ms may arm a back-off in Observe below
            prevJob = lastJob;
            prevPanel = lastPanel;
            prevBeat = lastBeat;
            lastJob = lastPanel = null;
            lastBeat = false;
            stats.Record(lastRunMs, prevKind);
            var f = Runtime.UpdateFrequency;        // the interval just elapsed ran at the rate set last tick
            // A frozen grid's half-hour wait at login would land on the start's Update1 and swamp the rate shares.
            stats.AddElapsed(gap ? 0.0 : dt, (f & UpdateFrequency.Update1) != 0 ? 0 : (f & UpdateFrequency.Update10) != 0 ? 1 : 2);
            gameSeconds += dt;                      // never resets (unlike the stats window) — pace deltas need it monotone
            lastTickKind = RunKind.Other;

            // The limiter checks nothing in its startup allowance, so a start's slow runs arm no back-off: it would
            // only hold back the next cold path.
            pacer.Observe(lastRunMs, dt, activelyWorking && !starting, wall, starting);
            heavyRun = pacer.AllowHeavy;
            if (pacer.SimParked != simParkLogged)
            {
                simParkLogged = pacer.SimParked;
                Log("sim " + pacer.SimInstant.ToString("0.00") + "/" + pacer.SimAvg.ToString("0.00")
                    + (simParkLogged ? " - parking " + pacer.ParkHoldSec + "s" : " - resuming"));
            }
            // An edit applies without a command, else SHEPHERD and a program reading the same text (SSM) act on
            // different configs. The getter returns the stored string, so an unchanged one compares by reference; an
            // identical rewrite is adopted so later ticks do too. The reload takes a heavy slot, like a save.
            var cd = Me.CustomData;
            if (cd == loadedConfig) loadedConfig = cd;
            else if (pacer.AllowHeavy)
            {
                lastJob = "reload";
                var result = ApplyConfig();
                Log("Custom Data changed - " + result);
                ShowCommandResult(result);
                lastTickKind = RunKind.Save;
                pacer.NotifyHeavyFired();
            }
            // A warmed-up PB standing by does no work at all, and renders only a panel the leader doesn't draw. Until the
            // dry cycle has run, an outranked PB keeps working: each path's slow first run (its methods compile) is free
            // inside the limiter's startup allowance, but a stand-by would defer it to a resume long after.
            if (StandingBy() && warmedUp)
            {
                lastJob = "standby";
                Echo(echoText);
                if (!election.LeaderOnOurConstruct && !pacer.Quiet) RenderStandingBy();
                ApplyCadence(Cadence.Parked);
                LogPacing(lastRunMs);
                return;
            }
            var observed = DoTickWork();

            // Only on a plain cheap tick: a heavy tick keeps its headroom for a GC pause, and the plan and save rows
            // measure only themselves. Until every panel has drawn once, each first render is a slow run of its own,
            // so they ride any run with room. A warming PB leaves the panels to a leader on its own construct.
            if (!observed && !pacer.Quiet && (leader == null || !election.LeaderOnOurConstruct)
                && (lastTickKind == RunKind.Other || starting && !panelsDrawn && Room()))
            {
                Echo(echoText);
                // A millisecond of slack, so a wake rate that matches the interval exactly never skips on rounding.
                if (gameSeconds - lastRenderSec >= (pacer.Throttled ? ThrottledPanelSeconds : PanelSeconds) / PanelCount() - 0.001 || starting && !panelsDrawn)
                {
                    lastRenderSec = gameSeconds;
                    var first = renderCursor;
                    do
                    {
                        var at = Runtime.CurrentInstructionCount;
                        RenderTick();
                        Measure(at);
                    }
                    while (starting && !panelsDrawn && renderCursor != first && Room());
                    if (renderCursor == first && destinations != null) panelsDrawn = true;
                }
            }

            ApplyCadence(pacer.NextCadence(backlog));
            LogPacing(lastRunMs);
        }

        // Log only, never the status panel: throttling is common (mostly GC stalls the limiter drops). Only an
        // escalation and the first back-off after a quiet spell are logged, else routine ones bury every other
        // message. prevKind names the run that armed it, since a back-off arms only in Observe off lastRunMs. Every
        // tick calls it, standing by too, so the counters never lag. The wall seconds since start, as the limiter's
        // startup allowance counts them, tell which cold run missed that allowance.
        void LogPacing(double lastRunMs)
        {
            var engaged = pacer.Backoffs > lastBackoffs;
            var throttled = pacer.Escalations > lastEscalations || pacer.Spikes > lastSpikes || engaged && gameSeconds - lastBackoffSec >= BackoffLogQuietSeconds;
            var sinceStart = (runStart - startedAt).TotalSeconds;
            if (throttled || lastRunMs > settings[PeakMs] && sinceStart < StartupLogSeconds)
            {
                if (prevPanel != null) prevJob = prevJob == null ? prevPanel : prevJob + "+" + prevPanel;
                if (prevBeat) prevJob = prevJob == null ? "beat" : prevJob + "+beat";
                Log((throttled ? "throttling " + CadenceLabel() + " (" : "slow (") + Profiler.Tag(prevKind) + " " + (prevJob ?? "none") + " "
                    + lastRunMs.ToString("0.000") + "ms " + runInstructions + "i sim " + pacer.SimInstant.ToString("0.00") + ") +" + sinceStart.ToString("0") + "s");
            }
            if (engaged) lastBackoffSec = gameSeconds;
            lastBackoffs = pacer.Backoffs;
            lastEscalations = pacer.Escalations;
            lastSpikes = pacer.Spikes;
        }

        // A stall the server can absorb, and far from the instruction cap, which aborts a script outright: room for
        // twice the largest step seen, as a step's cost grows with the grid.
        bool Room() => (DateTime.UtcNow - runStart).TotalMilliseconds < PackMs && Runtime.CurrentInstructionCount < Runtime.MaxInstructionCount / 4
            && Runtime.CurrentInstructionCount + 2 * stepPeak < Runtime.MaxInstructionCount;

        void Measure(int at)
        {
            var used = Runtime.CurrentInstructionCount - at;
            if (used > stepPeak) stepPeak = used;
        }

        // True when a blueprint observation took the tick, which then renders nothing either.
        bool DoTickWork()
        {
            try
            {
                // Not between the plan's halves: a blueprint learned there would leave the craft half's needs stale.
                if (blueprintProbe.NeedsObservation && !pacer.Halted && !pacer.Throttled && !planHalf)
                {
                    discoveryObserveTurn = !discoveryObserveTurn;
                    if (discoveryObserveTurn) { lastJob = "probe"; ObserveBlueprint(); return true; }
                }
                // A back-off or stand-down holds the scan and save too, not just transfers. A start's run that began
                // allowed goes on past its first heavy call, the election's scope scan included.
                if (!pacer.AllowHeavy && !(starting && heavyRun && Room())) return false;

                // The rewrite re-serializes the whole Custom Data, so it gets a tick of its own and the refractory,
                // except in a start, which the limiter doesn't check.
                if (flushPending || dryFlush)
                {
                    var dry = !flushPending;
                    flushPending = dryFlush = false;
                    var reload = learnCommit && !dry;
                    FlushConfig(dry);
                    // Learned quotas live only in the user's [Reserve...] sections, so the pools re-read them.
                    if (reload) ReloadConfig();
                    lastTickKind = RunKind.Save;
                    pacer.NotifyHeavyFired();
                    if (!starting || !Room()) return false;
                }
                if (driver.HasWork && gameSeconds - lastScopeProbeSec >= ScopeProbeSeconds)
                {
                    ProbeScope();
                    if (!starting || !Room()) return false;
                }
                // Open a fresh cycle: the pooled phase jobs re-arm and queue up. The build's last step enqueues the
                // ledger and the plan, the plan enqueues the SortJob, and FinishSort queues the bottle sweep when one
                // is armed.
                if (!driver.HasWork)
                {
                    buildCursor = 0;
                    fetchJob.Requeue(driver);
                    classifyJob.Requeue(driver);
                    buildJob.Requeue(driver);
                }

                StepResult r;
                bool drySweep;
                do
                {
                    var pass = driver.Current as SortJob;
                    if (pass != null && !pass.Dry && settings[SortPass] > 0.0 && gameSeconds - sortPassStartSec >= settings[SortPass]) { pass.Stop(); passCapped = true; }
                    var at = Runtime.CurrentInstructionCount;
                    r = driver.Step();
                    Measure(at);
                    lastJob = JobName(driver.LastCompleted ?? driver.Current);
                    if (driver.LastCompleted == craftJob) blueprintProbe.ProbeExecuted();
                    // A sweep's moves never count: bottles are never urgent, so it runs at whatever cadence the sort left.
                    var bottleTick = driver.Current is BottleJob || driver.LastCompleted is BottleJob;
                    var sweep = (driver.LastCompleted ?? driver.Current) as BottleJob;
                    drySweep = sweep != null && sweep.Dry;
                    if (bottleTick) activelyWorking = true;

                    // A classify batch is an allocation burst, armed like a heavy call so no two batches (nor a batch
                    // and a transfer) fire back-to-back. A stall costs a transfer but is no progress, so it counts no
                    // move: a stall-only cycle parks at idle rather than hammering a dead target. Filling a bottle is
                    // an engine call that can cost ms on a loaded server, so it is paced like a transfer and draws no
                    // panel in its run. A plan is usually cheap, but one where a discovery operation changes state
                    // can cost several ms. A find arms nothing: it and its commit run back-to-back, and only the
                    // commit is heavy.
                    var kind = r == StepResult.Fetched ? RunKind.Fetch
                        : r == StepResult.Classified ? (driver.Current == buildJob || driver.LastCompleted == buildJob ? RunKind.Build : RunKind.Scan)
                        : r == StepResult.Moved || r == StepResult.Stalled ? RunKind.Transfer
                        : r == StepResult.Refilled && !drySweep ? RunKind.Fill
                        : r == StepResult.Planned ? RunKind.Plan : RunKind.Other;
                    if (kind != RunKind.Other)
                    {
                        lastTickKind = kind;
                        pacer.NotifyHeavyFired();
                    }
                    if ((r == StepResult.Moved || r == StepResult.Found) && !bottleTick)
                    {
                        activelyWorking = true;
                        // Mid-cycle too, so a dock unload speeds up at once rather than a whole slow cycle later.
                        if (r == StepResult.Moved)
                        {
                            movesThisCycle++;
                            if (gameSeconds - windowStartSec > BacklogWindowSeconds) { windowStartSec = gameSeconds; windowMoves = 0; }
                            if (++windowMoves >= BacklogMoves) backlog = fastMoves = true;
                        }
                    }

                    var sort = driver.LastCompleted as SortJob;
                    if (sort != null && sort.Dry)
                    {
                        dryEnd = warmedUp = true;
                        Log("warmed up +" + (DateTime.UtcNow - startedAt).TotalSeconds.ToString("0") + "s");
                    }
                    if (sort != null) FinishSort(sort);
                    var bottles = driver.LastCompleted as BottleJob;
                    if (bottles != null)
                    {
                        bottleStates.Begin();
                        foreach (var name in bottles.StrandedTanks)
                            bottleStates.Push("bottles stuck in " + name + " - storage full/unreachable");
                        bottleStates.Commit();
                        if (!bottles.Dry)
                        {
                            bottleTanks = null;
                            secsSinceBottleSweep = 0.0;
                        }
                    }
                    // A completion handler that enqueues a follow-up (bottles) keeps the cycle open. A finished cycle
                    // keeps the fast cadence only for a backlog, as more may be waiting: a pass its cap cut short of a
                    // lap, or without a cap, moves at a backlog's rate. A learn sweep moves nothing, yet the preview
                    // should follow the user's rearranging promptly; nor does the dry cycle, yet the first real cycle
                    // after it should run as eagerly as a start.
                    if (driver.LastCompleted != null && !driver.HasWork)
                    {
                        cycleCount++;
                        activelyWorking = movesThisCycle > 0 || learnMode || dryEnd;
                        backlog = (settings[SortPass] > 0.0 ? passCapped : fastMoves) || learnMode || dryEnd;
                        passCapped = fastMoves = dryEnd = false;
                    }
                }
                // A method compiles on its first call, so a start's first steps are slow; several share a run for fewer
                // runs over the spike bar. Never past a step that found or moved items (one transfer per run), except
                // in the dry sweep, whose moves skip the engine call.
                while (starting && driver.HasWork && (drySweep || r != StepResult.Found && r != StepResult.Moved
                    && r != StepResult.Stalled && r != StepResult.Refilled) && Room());

                pacer.NotifyCleanRun();
            }
            // Never fast-loop a crashing step: repeated crashes with no clean run between park us.
            catch (Exception e)
            {
                ResetCycle();
                pacer.NotifyCrash();
                Log("step failed: " + e.Message);
            }
            return false;
        }

        // `learn`: enter the mode, or — already in it — run one more sweep and save. Entering drops the cycle and any
        // discovery in flight, since nothing moves while learning. The mode lives in memory only: a recompile leaves it
        // and drops what was not saved, but the arrangement is still in the containers to teach again.
        string ToggleLearn()
        {
            if (leader != null) return RunOn("learn");
            if (learnSaving) return "already saving after one more sweep";
            if (learnMode)
            {
                learnSaving = true;
                ResetWork();
                return "saving after one more sweep";
            }
            ResetCycle();
            learnMode = true;
            Log("learning - arrange items, run learn again to save");
            return "learning: put items where they belong,\nthen run learn again to save";
        }

        string RunOn(string command) => "standing by - run " + command + " on " + leader;

        // Nothing learned reaches memory before the save, so dropping the sweep leaves no trace.
        string AbortLearn() => leader != null ? RunOn("abortLearn") : !learnMode ? "not learning"
            : LeaveLearn("learn aborted - nothing saved", true);

        // The fresh lap ResetWork starts walks every marked ship's cargo, and its end releases them.
        string UnloadShips()
        {
            if (leader != null) return RunOn("unloadShip");
            ResetWork();
            RefreshScope(scope);
            var n = scope.MarkShips();
            return n > 0 ? "unloading " + n + " ship" + (n == 1 ? "" : "s") : "no ship docked";
        }

        // Teachers are the home destinations with exactly one category and no catch-all, and every reserve container in
        // scope; a tagged container that can't teach says why, once.
        void StartLearnSweep(ScanResult scan)
        {
            learnTeachers.Empty();
            learnTokens.Empty();
            learnSkips.Begin();
            foreach (var dest in scan.Destinations)
            {
                string token = null;
                var count = 0;
                foreach (var cat in dest.AcceptedCategories) { token = cat; count++; }
                if (dest.IsCatchAll) learnSkips.Push(dest.Name + ": not a teacher - catch-all");
                else if (count != 1) learnSkips.Push(dest.Name + ": not a teacher - " + count + " categories");
                else { learnTeachers.Push(dest); learnTokens.Push(token); }
            }
            learnSkips.Commit();
            learnReserves = scan.Reserves;
            learnCursor = 0;
            learner.Begin();
            foreach (var pool in reservePools.Values) pool.BeginTally();
            learnJob.Requeue(driver);
        }

        // One teacher's inventory per tick, then the preview — and, when saving, the save itself.
        bool LearnStep()
        {
            var teachers = learnTeachers.Count;
            if (learnCursor < teachers + learnReserves.Count)
            {
                itemBuffer.Empty();
                if (learnCursor < teachers)
                {
                    learnTeachers[learnCursor].Inventory.GetItems(itemBuffer);
                    foreach (var item in itemBuffer)
                        learner.TeachCategory(learnTokens[learnCursor], ItemKey.Of(item.Type), Category.For(item.Type.TypeId));
                }
                else
                {
                    // No ledger walk runs while learning, so this read also keeps the pools' counts current.
                    var reserve = learnReserves[learnCursor - teachers];
                    var pool = GetOrAddPool(reserve.Pool);
                    reserve.Inventory.GetItems(itemBuffer);
                    foreach (var item in itemBuffer)
                    {
                        var key = ItemKey.Of(item.Type);
                        var amount = (double)item.Amount;
                        learner.TeachReserve(reserve.Pool, key, amount, reserve.Docked);
                        pool.Tally(key, amount);
                    }
                }
                learnCursor++;
                return false;
            }
            learner.Finish(categoryOverrides, reservePools);
            foreach (var pool in reservePools.Values) pool.CommitTally();
            learnStates.Begin();
            foreach (var line in learner.Lines) learnStates.Push(line);
            learnStates.Commit();
            if (learnSaving)
            {
                // The categories change in memory now; the file and the reserve quotas follow on the flush tick.
                learner.Apply(categoryOverrides);
                if (learner.HasChanges) learnCommit = flushPending = true;
                LeaveLearn(learner.HasChanges
                    ? "learn saved " + (learner.CategorySets.Count + learner.CategoryRemovals.Count) + " categories, "
                      + learner.QuotaLines.Count + " reserve lines"
                    : "learn: nothing to save");
            }
            return true;
        }

        string LeaveLearn(string outcome, bool abort = false)
        {
            if (abort) ResetWork();
            learnMode = learnSaving = false;
            learnStates.Begin();
            learnStates.Commit();
            learnSkips.Begin();
            learnSkips.Commit();
            Log(outcome);
            ShowCommandResult(outcome);
            return outcome;
        }

        string JobName(IStepJob job) =>
            job is SortJob ? "sort" : job is BottleJob ? "bottle" : job is CraftJob ? "craft" : job is LedgerJob ? "ledger"
            : job == fetchJob ? "fetch" : job == classifyJob ? "scan" : job == buildJob ? "build" : job == planJob ? "plan" : job == learnJob ? "learn" : null;

        class PhaseJob : IStepJob
        {
            readonly Func<bool> body;
            readonly StepResult result;
            bool done;
            public PhaseJob(Func<bool> phaseBody, StepResult phaseResult)
            {
                body = phaseBody;
                result = phaseResult;
            }
            public void Requeue(CycleDriver driver)
            {
                done = false;
                driver.Enqueue(this);
            }
            public bool IsDone => done;
            public StepResult Step() { if (body()) done = true; return result; }
        }

        bool FetchPhase()
        {
            FetchAll(blockBuffer);
            scopeBlocks = blockBuffer.Count;
            lastScopeProbeSec = gameSeconds;
            RefreshScope(scope);
            classifyCursor.Begin(blockBuffer, scope);
            return true;
        }

        void RefreshScope(ManagedScope into)
        {
            connectorBuffer.Empty();
            GridTerminalSystem.GetBlocksOfType(connectorBuffer);
            into.Build(connectorBuffer, Me.CubeGrid, Me.OwnerId, On(FactionShare), On(DockedProduction), On(DockedFuel), On(AutoUnload));
        }

        // The election runs ahead of the tick's heavy gate, so its scans take the gate themselves: a cold scan inside a
        // spike hold, or sharing a run with the first fetch, can be the third run over 10 ms that punishes. Until an
        // allowed tick the PB has no work to lead with anyway.
        void ScanScopeAsHeavy()
        {
            if (!pacer.AllowHeavy) return;
            RefreshScope(scope);
            lastTickKind = RunKind.Fetch;
            lastJob = "scope";
            pacer.NotifyHeavyFired();
        }

        // A construct count change trips too: a small ship's undock is under the shrink bar, yet every transfer to it
        // would fail, and a new dock is picked up without waiting out the pass. A trip keeps discovery state, like a
        // stand-down: those operations re-validate against every fresh scan.
        void ProbeScope()
        {
            lastScopeProbeSec = gameSeconds;
            FetchAll(scopeBuffer);
            RefreshScope(probeScope);
            lastTickKind = RunKind.Fetch;
            lastJob = "scope";
            if (gameSeconds - lastScopeTripSec < ScopeTripCooldownSeconds) return;
            var trip = ScopeShrank(scopeBlocks, scopeBuffer.Count) ? "scope shrank " + scopeBlocks + " to " + scopeBuffer.Count
                     : probeScope.Count != scope.Count ? "docking changed" : null;
            if (trip == null) return;
            lastScopeTripSec = gameSeconds;
            Log(trip + " - rescanning");
            ResetWork();
        }

        public static bool ScopeShrank(int captured, int current) =>
            captured - current > (captured / 20 > 4 ? captured / 20 : 4);

        bool ClassifyPhase() => !classifyCursor.Step(ClassifyBudget);

        // Batched so its cost stays flat as the grid grows; what other ticks read between the steps changes only on
        // the last.
        bool BuildPhase()
        {
            var scan = classifyCursor.Result;
            var managed = scan.Managed;
            if (buildCursor == 0)
            {
                acceptors.Empty();
                foreach (var dest in scan.Destinations) acceptors.Push(dest);
                refineryFeeds.Empty();
                for (var k = 0; k < 4; k++) levelFills[k] = new LevelFill();
                ledgerKinds.Empty();
                countPools.Empty();
                builtAssemblers.Empty();
                dueOutputs.Empty();
                builtSources = 0;
            }
            var end = Math.Min(buildCursor + ClassifyBudget, managed.Count);
            for (; buildCursor < end && !full(); buildCursor++) BuildBlock(managed[buildCursor]);
            if (buildCursor < managed.Count || full()) return false;
            FinishBuild(scan);
            return true;
        }

        // Craft actions go ahead of the sort, so a planned queue change lands the same cycle it was decided. Each planner
        // walks every item key the ledger saw, so a base holding many kinds of item takes the two in separate runs, or
        // together they pass the peak bar.
        bool PlanPhase()
        {
            if (!planHalf)
            {
                craftPlanner.Plan(productionLedger, productionFacts, ledgerJob.Snapshots,
                    blueprintProbe.ReservedAssemblerId, gameSeconds);
                planHalf = true;
                return false;
            }
            planHalf = false;
            refinePlanner.Plan(productionLedger, productionFacts, refineryFeeds, ingotRoomProbe, DiscoverYieldSample);
            sampleReservedOres.Empty();
            if (yieldSample.Active)
            {
                var ore = yieldSample.Ore;
                // Before ore is spent a vanished deficit cancels the sample cheaply, but a fed one runs to completion:
                // its held output counts as ledger stock and would otherwise close its own deficit mid-measure.
                if ((yieldSample.Phase == YieldPhase.Feeding || yieldSample.Phase == YieldPhase.Measuring
                    || productionLedger.RefineDeficit(yieldSample.Ingot) >= 1.0) && !refinePlanner.NeedYield.Contains(ore))
                    refinePlanner.NeedYield.Push(ore);
                // While the sample runs its ore's blocked lines are false: the other refineries can't take it, and the
                // delivered sample sits protected in the owned refinery's input, leaving loose stock short.
                DropStaleYieldLines(ore);
                sampleReservedOres.Push(ore);
            }
            foreach (var key in refinePlanner.NeedYield) sampleReservedOres.Push(key);
            foreach (var key in refinePlanner.UnderSampled) sampleReservedOres.Push(key);
            discovery.Reconcile(craftPlanner.NeedBlueprint, refinePlanner.NeedYield);
            PlanBlueprint();
            PlanYield();
            production.Compose(craftPlanner, refinePlanner, discovery, blueprintProbe, yieldSample, markCheck);
            // Outranked and warming up: the plan ran for its cold start alone. It queues no real work and writes nothing,
            // only the dry cycle, and its discovery claims go, so a later resume plans afresh.
            if (leader != null)
            {
                discovery.Reset();
                blueprintProbe.Reset();
                yieldSample.Reset();
                QueueDryRun();
                return true;
            }
            // Only on the acquire/release edge: a flush rewrites the whole Custom Data.
            if (craftPlanner.TrackedDisassembler != persistedDisassembler)
            {
                persistedDisassembler = craftPlanner.TrackedDisassembler;
                flushPending = true;
            }
            if (QueueDryRun()) return true;
            cycleRouting.Forget();
            if (craftPlanner.Actions.Count > 0)
            {
                craftJob.Rearm(craftPlanner, craftPlanner.Actions);
                driver.Enqueue(craftJob);
                activelyWorking = true;
            }
            driver.Enqueue(new SortJob(sortSources, cycleRouting, ExamineBudget, sortStart, lapNoRoute, lapUnreachable) { Full = full });
            sortPassStartSec = gameSeconds;
            return true;
        }

        // A method compiles on its first call, and the work a grid needs may come up hours after a start, past the
        // limiter's startup allowance. So every path runs once now with the engine calls skipped. Real work starts
        // next cycle, from a fresh count, since the dry claims leave this cycle's counts off. A dry cycle cut short is
        // queued once more, then given up, so a fault in it can't keep real work from ever starting.
        bool QueueDryRun()
        {
            if (warmedUp) return false;
            if (++dryRuns > 2) { warmedUp = true; return false; }
            cycleRouting.Forget();
            dryFlush = true;
            dryActions.Empty();
            foreach (var s in ledgerJob.Snapshots)
            {
                for (var k = CraftActionKind.AppendAssembly; k <= CraftActionKind.Trim; k++)
                    dryActions.Push(new CraftAction { Kind = k, Assembler = s.State, Blueprint = "", Amount = 1, Item = "" });
                break;
            }
            dryCraft.Rearm(craftPlanner, dryActions);
            driver.Enqueue(dryCraft);
            driver.Enqueue(new BottleJob(sortSources, Stations(classifyCursor.Result.Tanks), ExamineBudget) { Dry = true, Full = full });
            driver.Enqueue(new SortJob(sortSources, cycleRouting, ExamineBudget, 0, new List<string>(), new List<UnreachableRoute>()) { Dry = true, Full = full });
            return true;
        }

        // Ingots with nowhere to land strand in refinery outputs; any routed acceptor with room counts. The cycle's
        // feeds are still unconstrained when this runs.
        bool IngotHasHome(string ingotKey)
        {
            if (cycleRouting == null) return false;
            var type = ItemKey.ToType(ingotKey);
            foreach (var target in cycleRouting.Route(Category.ForKey(ingotKey, categoryOverrides), Category.ForKey(ingotKey)))
                if (target.Accepts(type)) return true;
            return false;
        }

        void PlanBlueprint()
        {
            if (discovery.HasParkedBlueprint)
            {
                if (blueprintProbe.Item != discovery.ParkedBlueprint.Key) blueprintProbe.Reset();
                return;
            }
            if (!discovery.HasActive || discovery.Active.Kind != KnowledgeKind.Blueprint)
            {
                if (blueprintProbe.Phase != BlueprintPhase.Idle) blueprintProbe.Reset();
                return;
            }
            blueprintProbe.Plan(discovery.Active.Key, ledgerJob.Snapshots, craftPlanner.Actions);
            if (blueprintProbe.Phase == BlueprintPhase.Manual)
            {
                discovery.ParkBlueprint();
                discovery.Reconcile(craftPlanner.NeedBlueprint, refinePlanner.NeedYield);
            }
        }

        void ObserveBlueprint()
        {
            var result = blueprintProbe.Observe(assemblerStates, productionFacts);
            if (result == BlueprintObservation.None) return;
            if (result == BlueprintObservation.Manual)
            {
                blueprintProbe.MakeManual();
                discovery.ParkBlueprint();
                return;
            }
            var item = blueprintProbe.Item;
            var blueprint = blueprintProbe.Blueprint;
            productionFacts.Learn(item, blueprint);
            discovery.Resolve(KnowledgeKind.Blueprint, item);
            blueprintProbe.Reset();
            Log("learned blueprint " + item + " = " + blueprint);
            flushPending |= productionFacts.TakeDirty();
        }

        void PlanYield()
        {
            if (!discovery.HasActive || discovery.Active.Kind != KnowledgeKind.Yield)
            {
                if (yieldSample.Active) yieldSample.Reset();
                return;
            }
            if (!yieldSample.Active || yieldSample.Ore != discovery.Active.Key)
            {
                yieldSample.Reset();
                yieldSample.Begin(discovery.Active.Key, refinePlanner.YieldReason, refineryFeeds);
                return;
            }
            ManagedBlock refinery;
            if (!FindManaged(yieldSample.RefineryId, out refinery)) { yieldSample.Reset(); return; }
            ReadInventory(refinery.Input, yieldInput);
            ReadInventory(refinery.Output, yieldOutput);
            double oreInput;
            yieldInput.Get(yieldSample.Ore, out oreInput);
            var inputTotal = 0.0;
            foreach (var amount in yieldInput.Values) inputTotal += amount;
            var learned = yieldSample.Advance(refinery.Block.IsWorking, inputTotal, oreInput, yieldOutput,
                DiscoverYieldSample, DiscoverYieldFloor, gameSeconds);
            if (!yieldSample.Active)
            {
                // Never persist uncertain knowledge; the learn re-triggers while the deficit stands.
                Log("learn " + yieldSample.Ore + ": aborted - refinery disturbed");
                yieldSample.Reset();
                return;
            }
            foreach (var feed in refineryFeeds) yieldSample.Bind(feed);
            if (learned == null) return;
            var ore = yieldSample.Ore;
            productionFacts.LearnYield(ore, learned);
            discovery.Resolve(KnowledgeKind.Yield, ore);
            yieldSample.Reset();
            // The plan computed these before the learn landed; else one cycle shows missing-yield lines for it.
            refinePlanner.NeedYield.Remove(ore);
            DropStaleYieldLines(ore);
            Log("learned yield " + ore);
            flushPending |= productionFacts.TakeDirty();
        }

        void DropStaleYieldLines(string ore)
        {
            refinePlanner.Blocked.Remove(RefinePlanner.NoRefineryLine(ore));
            refinePlanner.Blocked.Remove(RefinePlanner.NeedOreLine(DiscoverYieldSample, ore));
        }

        // Unknown-yield ores that yield learning waits on are withheld from open greedy feeds so the sample can build
        // up. The set is empty without demand, so unknown ores (e.g. a modded processor's fuel) feed freely.
        bool OpenRefineryTakes(string key)
        {
            List<OreYield> outputs;
            return productionFacts.TryYields(key, out outputs) || !sampleReservedOres.Contains(key);
        }

        bool FindManaged(long id, out ManagedBlock found)
        {
            if (managedBlocks != null)
                foreach (var block in managedBlocks)
                    if (block.Block.EntityId == id) { found = block; return true; }
            found = default(ManagedBlock);
            return false;
        }

        void ReadInventory(IMyInventory inventory, Dictionary<string, double> into)
        {
            into.Empty();
            if (inventory == null) return;
            itemBuffer.Empty();
            inventory.GetItems(itemBuffer);
            foreach (var item in itemBuffer)
            {
                var key = ItemKey.Of(item.Type);
                double amount;
                into.Get(key, out amount);   // 0 when absent
                into[key] = amount + (double)item.Amount;
            }
        }

        void FetchAll(List<IMyTerminalBlock> into)
        {
            into.Empty();
            GridTerminalSystem.GetBlocksOfType<IMyTerminalBlock>(into);
        }

        // The reserve intakes go after the feeds: acceptor order is the routing tie-break.
        void FinishBuild(ScanResult scan)
        {
            if (sortSources.Count > builtSources) sortSources.RemoveRange(builtSources, sortSources.Count - builtSources);
            AddReserveIntakes(scan);
            cycleRouting = new RoutingIndex(acceptors);
            var built = builtAssemblers;
            builtAssemblers = assemblerStates;
            assemblerStates = built;
            markCheck.Check(assemblerStates, craftPlanner.TrackedDisassembler);
            managedBlocks = scan.Managed;
            if (learnMode) StartLearnSweep(scan);
            else
            {
                ledgerJob.Rearm(sortSources, ledgerKinds, countPools, assemblerStates);
                stockStale = true;
                driver.Enqueue(ledgerJob);
                // An outranked PB plans only while warming up, so the plan's slow first pass lands in the limiter's
                // startup allowance.
                if (leader == null || !warmedUp)
                {
                    planJob.Requeue(driver);   // it enqueues the craft actions and the sort
                }
            }
            movesThisCycle = 0;
            lastManaged = scan.Managed.Count;
            lastDest = scan.Destinations.Count;
            destinations = scan.Destinations;
            RebuildCategoryRows();
            statusLcd = scan.StatusLcd;
            debugLcd = scan.DebugLcd;
            logLcd = scan.LogLcd;
            reserveLcds = scan.ReserveLcds;
            stockLcds = scan.StockLcds;
            lights = scan.Lights;
            lightScreens = scan.LightScreens;
            // Null bottleTanks means no sweep this cycle, so FinishSort ends the cycle normally.
            bottleTanks = null;
            if (settings[BottleSweep] <= 0.0 || secsSinceBottleSweep < settings[BottleSweep] * 60.0 || scan.Tanks.Count == 0) return;
            bottleTanks = Stations(scan.Tanks);
            if (bottleTanks.Count == 0) bottleTanks = null;
        }

        List<IBottleTank> Stations(List<IMyGasTank> tanks)
        {
            var stations = new List<IBottleTank>(tanks.Count);
            foreach (var tank in tanks)
            {
                var inv = tank.GetInventory(0);
                if (inv != null) stations.Push(new RefillStation(tank, inv, itemBuffer));
            }
            return stations;
        }

        // The lap's diagnostics commit only once every source has been visited. A dry pass harvested nothing, so it
        // stamps nothing and keeps the rotation, but commits the lap so that code has run too.
        void FinishSort(SortJob job)
        {
            var n = sortSources.Count;
            var walked = job.Dry ? 0 : job.SourcesFinished;
            // This pass walked SourcesFinished sources ending just before NextStart, wrapping.
            foreach (var due in dueOutputs)
                if (((due.Key - job.NextStart + walked) % n + n) % n < walked)
                    harvestedAt[due.Value] = gameSeconds;
            if (!job.Dry) sortStart = job.NextStart;
            lapFinished += walked;
            if (lapFinished >= n || job.Dry)
            {
                // Two channels because a missing route already shows as its category's ──no route── row. Unreachables
                // are keyed by target and category, so a container filtering only some categories reports each.
                noRouteStates.Begin();
                unreachableStates.Begin();
                foreach (var cat in lapNoRoute) noRouteStates.Push("no route for " + cat + " - add [SHEPHERD:" + cat + "]");
                foreach (var u in lapUnreachable)
                    unreachableStates.Push("can't move " + u.Item + " from " + u.Source + (u.OtherSources ? " and others" : "") + " to " + u.Target
                        + (u.HasPath ? " - sorter or small tube in the way" : " - no conveyor path"));
                foreach (var pool in reservePools.Values)
                    foreach (var key in pool.NoRoom)
                        if (!pool.Room.Contains(key)) unreachableStates.Push("reserve " + ReservePool.Label(pool.Name) + " full - no room for " + key);
                noRouteStates.Commit();
                unreachableStates.Commit();
                ResetLap();
                if (!job.Dry)
                {
                    foreach (var ship in scope.Unloading) Log("unloaded " + ship.CustomName);
                    scope.Unloading.Empty();
                }
            }
            // The first real sweep follows the dry pass at once: the game spends ~20 ms on the first bottle moved after a
            // server start, whenever that comes, and only a start's first minute is free of the limiter. A sweep books no
            // claims, so the counts the dry pass left off don't matter to it.
            if (leader != null || bottleTanks == null || bottleTanks.Count == 0) return;
            driver.Enqueue(new BottleJob(sortSources, bottleTanks, ExamineBudget) { Full = full, FullStacks = fullBottles });
            activelyWorking = true;
            Log("refilling bottles (" + bottleTanks.Count + " tank" + (bottleTanks.Count == 1 ? "" : "s") + ")");
        }

        // Every PB advertises whatever its state, so each reaches the same verdict on its own. Entering stand-by drops
        // the cycle and discovery: it may last indefinitely, and the leader plans from its own view.
        bool StandingBy()
        {
            var grid = Me.CubeGrid;
            var rank = PeerElection.Rank((int)settings[Priority], grid.IsStatic, grid.GridSizeEnum == MyCubeSize.Large, pacer.Halted);
            // Before the first fetch the scope is empty and would drop every peer heard, so a PB compiled while docked
            // would lead the whole docked group until the next heartbeat.
            if (scope.Count == 0) ScanScopeAsHeavy();
            while (leadListener.HasPendingMessage)
            {
                var m = leadListener.AcceptMessage();
                // The tag is open to any script, and the engine may hand a PB its own broadcast.
                if (m.Source == IGC.Me || !(m.Data is MyTuple<long, long, string>)) continue;
                var ad = (MyTuple<long, long, string>)m.Data;
                // Compete only with a PB that would manage the same blocks — ours and inside our scope — so a guest's
                // SHEPHERD, or one beyond a [SHEPHERD-Split] connector, keeps managing its own side.
                var pb = GridTerminalSystem.GetBlockWithId(ad.Item2);
                var at = pb == null || pb.OwnerId != Me.OwnerId ? -1 : scope.IndexOf(pb.CubeGrid);
                if (at < 0) continue;
                if (election.Hear(m.Source, ad.Item1, ad.Item3, gameSeconds, at == 0) && !PeerElection.Outranks(ad.Item1, m.Source, rank, IGC.Me))
                    Log(ad.Item3 + " standing by");
            }
            if (election.TakeHeartbeat(gameSeconds))
            {
                lastBeat = true;
                IGC.SendBroadcastMessage(LeadChannel, new MyTuple<long, long, string>(rank, Me.EntityId, Me.CustomName + " on " + grid.CustomName), LeadRange);
                // A standing-by PB fetches nothing, so this is how it notices a split or an undock that frees it. A
                // warming one is mid-cycle, whose classify reads the scope and whose own probe watches the connectors.
                if (leader != null && !driver.HasWork) ScanScopeAsHeavy();
            }
            var lead = election.Leader(IGC.Me, rank, gameSeconds);
            if (lead != leader)
            {
                if (leader == null)
                {
                    ResetCycle();
                    if (learnMode) LeaveLearn("learn cancelled - standing by");
                }
                Log(lead != null ? "standing by - " + lead + " leads" : "resuming - no higher-priority SHEPHERD");
                leader = lead;
                standbyLines.Empty();
                if (lead != null) standbyLines.Push(lead + " leads");
                BuildEcho(null);
            }
            return leader != null;
        }

        // Discovery goes too: a crash may have come from it, and a reload changes the facts it was planned against.
        void ResetCycle()
        {
            ResetWork();
            discovery.Reset();
            blueprintProbe.Reset();
            yieldSample.Reset();
        }

        void ResetWork()
        {
            // Else every pass cut short restarts at the same source, and the later ones are never reached.
            var pass = driver.Current as SortJob;
            if (pass != null) sortStart = pass.NextStart;
            driver.Clear();
            planHalf = false;
            bottleTanks = null;
            classifyCursor.Reset();
            ResetLap();
            activelyWorking = backlog = passCapped = fastMoves = false;
            // A queued probe's append rode the CraftJob just dropped and nothing re-issues it, so it would wait forever.
            if (blueprintProbe.Phase == BlueprintPhase.Queued) blueprintProbe.Reset();
        }

        void ResetLap()
        {
            lapNoRoute.Empty();
            lapUnreachable.Empty();
            foreach (var pool in reservePools.Values)
            {
                pool.Room.Empty();
                pool.NoRoom.Empty();
            }
            lapFinished = 0;
        }

        // Keep messages short: string literals ship verbatim under minify.
        void Log(string message) => messageLog.Push(Clock.HmsCentis(CurrentTime()) + " " + message);

        // A server has no useful local time zone. Display only: never gates a decision.
        DateTime CurrentTime() => DateTime.UtcNow.AddHours(settings[UtcOffset]);

        // Update100 is only for the safety parks: idle at Update10 notices new work (a ship docking) in seconds, and
        // idle runs are too cheap for the extra wakes to matter against the limiter's bars.
        void ApplyCadence(Cadence c)
        {
            var f = c == Cadence.Working ? UpdateFrequency.Update1
                  : c == Cadence.Parked ? UpdateFrequency.Update100
                  : UpdateFrequency.Update10;
            if (Runtime.UpdateFrequency != f) Runtime.UpdateFrequency = f;
        }

        string ApplyConfig()
        {
            // A learned fact waiting for its flush would be dropped by the reload's re-seed from disk.
            if (flushPending) { flushPending = fillSettings = false; FlushConfig(false); }
            ResetCycle();
            return ReloadConfig();
        }

        // Only at startup and when Custom Data changes, never per cycle; a malformed line is logged and skipped, never
        // thrown.
        string ReloadConfig()
        {
            reservePools.Empty();
            reserveFillPools.Empty();
            reserveFills.Empty();
            categoryOverrides.Entries.Empty();
            productionFacts.ClearLearned();
            craftPlanner.TrackedDisassembler = persistedDisassembler = 0;
            lastFlushSignature = "";
            for (var i = 0; i < settings.Length; i++) settings[i] = SettingRules[3 * i + 2];
            ApplyPacerSettings();
            var cd = loadedConfig = Me.CustomData;
            // A fresh PB has empty Custom Data, which MyIni rejects — that is not an error, just "no config yet",
            // so say so plainly; the save tick then writes the settings with their defaults.
            if (string.IsNullOrWhiteSpace(cd))
            {
                fillSettings = flushPending = true;
                return "no config (Custom Data empty)";
            }

            var store = ParseConfig(cd, "bad Custom Data: ");
            if (store == null) return "config parse failed";

            var factCount = 0;
            foreach (var pair in store.ReadSection(RecipesSection))
            {
                if (productionFacts.LoadRecipe(pair.Key, pair.Value)) factCount++;
                else LogBad("recipe", pair);
            }

            var sections = new List<string>();
            store.SectionNames(sections);
            var quotaCount = 0;
            quotaStates.Begin();
            foreach (var section in sections)
            {
                // The name after ':' is verbatim: it must equal the tag's pool.
                if (section == null || !section.StartsAnyCase("Reserve")) continue;
                var after = section.Cut("Reserve".Length);
                var poolName = after.Length == 0 ? "" : after[0] == ':' ? after.Cut(1) : null;
                if (poolName == null) continue;
                var pool = GetOrAddPool(poolName);
                foreach (var pair in store.ReadSection(section))
                {
                    if (pair.Key == ReservePool.DockedKey)
                    {
                        if (!bool.TryParse(pair.Value, out pool.Docked)) LogBad("setting", pair, section);
                        continue;
                    }
                    Quota q;
                    if (Quota.TryParse(pair.Value, out q))
                    {
                        var key = Category.ShortTypeId(pair.Key);
                        pool.SetQuota(key, q);
                        quotaCount++;
                        // A is inert on ore no recipe makes (which is why the recipes load first) and on an ingot Limit quota (ingots are
                        // never disassembled). The quota still loads — its move semantics stay valid.
                        if (q.AutomaticProduction)
                        {
                            string recipe;
                            if (key.Starts("Ore/") && !productionFacts.TryBlueprint(key, out recipe))
                                quotaStates.Push("A inert on " + key + " - can't produce ore");
                            else if (q.Mode == QuotaMode.Limit && key.Starts("Ingot/"))
                                quotaStates.Push("A inert on " + key + "L - ingots never disassemble");
                        }
                    }
                    else LogBad("quota", pair, section);
                }
            }
            quotaStates.Commit();

            var overrideCount = 0;
            foreach (var pair in store.ReadSection(CategoriesSection))
            {
                if (Category.IsValidOverride(pair.Key, pair.Value)) { categoryOverrides.Set(pair.Key, pair.Value); overrideCount++; }
                else LogBad("category", pair, CategoriesSection);
            }

            // An unknown key is reported, not skipped, so a typo (Priority=) can't silently leave the default. A
            // number applies only when it parses and is in range: a failed parse would read as 0, and parkSim=0 or a
            // fill of 0 switches something off — a typo must never do that.
            foreach (var pair in store.ReadSection(SettingsSection))
            {
                var i = Array.IndexOf(SettingKeys, pair.Key);
                if (i < 0) { Log("unknown setting '" + pair.Key + "' in [" + SettingsSection + "]"); continue; }
                var n = 0;
                var b = false;
                var v = 0.0;
                var ok = i == Priority ? int.TryParse(pair.Value, out n)
                    : IsSwitch(i) ? bool.TryParse(pair.Value, out b)
                    : double.TryParse(pair.Value, out v) && v >= SettingRules[3 * i] && v <= SettingRules[3 * i + 1];
                if (ok) settings[i] = i == Priority ? n : IsSwitch(i) ? (b ? 1 : 0) : v;
                else LogBad("setting", pair, SettingsSection);
            }
            // Resuming below the park bar would let one sample park and the next resume, round and round.
            if (settings[ResumeSim] < settings[ParkSim])
            {
                Log("resumeSim below parkSim in [" + SettingsSection + "] - both default");
                settings[ParkSim] = Pacer.DefaultParkSim;
                settings[ResumeSim] = Pacer.DefaultResumeSim;
            }
            ApplyPacerSettings();
            // Only asks: this document is discarded, and the write rides the save tick like every other flush.
            SettingsEntries();
            if (store.AddMissing(SettingsSection, configEntries)) fillSettings = flushPending = true;

            // Re-seed the craft tracking state from disk: a recompile must tell OUR disassembler from a user's
            // deliberate Disassembly mode, and a hand-deleted entry must actually release the assembler.
            foreach (var pair in store.ReadSection(ProductionSection))
            {
                long id;
                if (pair.Key == DisassemblerKey && long.TryParse(pair.Value, out id))
                    craftPlanner.TrackedDisassembler = id;
            }
            persistedDisassembler = craftPlanner.TrackedDisassembler;

            foreach (var pair in store.ReadSection(YieldsSection))
            {
                if (productionFacts.LoadYield(pair.Key, pair.Value)) factCount++;
                else LogBad("yield", pair);
            }

            // Only a reload changes the pool set, so a status render just refills fractions and never allocates.
            foreach (var pool in reservePools.Values)
            {
                pool.RecomputeCategories(categoryOverrides);
                if (pool.QuotaCount == 0) continue;
                reserveFillPools.Push(pool);
                reserveFills.Push(new CategoryFill(ReservePool.Label(pool.Name)));
            }
            lastFlushSignature = store.Signature();
            return "reloaded " + reservePools.Count + " pool" + (reservePools.Count == 1 ? "" : "s")
                 // Said outright, since a setting that didn't take shows only as behaviour that didn't change.
                 + ", " + quotaCount + " quotas, " + overrideCount + " overrides, " + factCount + " facts\npriority " + settings[Priority] + (On(FactionShare) ? ", factionShare" : "") + (On(DockedProduction) ? ", dockedProduction" : "")
                 + (On(DockedFuel) ? ", dockedFuel" : "") + (On(AutoUnload) ? ", autoUnloadShip" : "")
                 + (On(FeedCoMgToD2) ? ", feedCoMgToD2Processor" : "") + (On(FeedFromReserve) ? ", feedConsumersFromReserve" : "")
                 + "\npeakMs " + settings[PeakMs] + ", parkSim " + settings[ParkSim] + ", resumeSim " + settings[ResumeSim]
                 + ", parkCalmSeconds " + settings[ParkCalm] + ", backoffSim " + settings[BackoffSim]
                 + "\nspikeMs " + settings[SpikeMs] + ", spikeWindowSeconds " + settings[SpikeWindow] + ", startupSeconds " + settings[Startup]
                 + "\nfill % " + settings[ReactorFill] + "/" + settings[GasGenFill] + "/" + settings[RefineryFill]
                 + ", bottles " + settings[BottleSweep] + " min, pass " + settings[SortPass] + " s, UTC" + (settings[UtcOffset] < 0 ? "" : "+") + settings[UtcOffset]
                 + ", wrap " + settings[StatusWrap];
        }

        void LogBad(string what, KeyValuePair<string, string> pair, string section = null) =>
            Log("bad " + what + " '" + pair.Key + "=" + pair.Value + "'" + (section != null ? " in [" + section + "]" : ""));

        bool IsSwitch(int setting) => setting > Priority && setting <= FeedFromReserve;

        bool On(int setting) => settings[setting] != 0;

        void ApplyPacerSettings()
        {
            pacer.BreachMs = stats.BarMs = settings[PeakMs];
            pacer.ParkSim = settings[ParkSim];
            pacer.ResumeSim = settings[ResumeSim];
            pacer.BackoffSim = settings[BackoffSim];
            pacer.SpikeMs = settings[SpikeMs];
            pacer.SpikeWindowSec = settings[SpikeWindow];
            pacer.ParkCalmSec = settings[ParkCalm];
        }

        // The one writer of Me.CustomData. It re-parses the live document so the user's sections and comments survive,
        // and a parse failure aborts rather than clobbering the user's file. Dry builds the text and keeps nothing.
        void FlushConfig(bool dry)
        {
            var store = ParseConfig(Me.CustomData, "can't save config: ");
            if (store == null) return;
            var learned = learnCommit && !dry;
            // The override map changes only on leaving learn mode; rewriting it at any other flush would delete lines
            // added since the last reload — a hand edit, or another program's — before a reload could read them.
            if (learned) store.MergeSection(CategoriesSection, categoryOverrides.Entries);
            configEntries.Empty();
            if (persistedDisassembler != 0)
                configEntries.Push(new KeyValuePair<string, string>(DisassemblerKey, persistedDisassembler.ToString()));
            store.MergeSection(ProductionSection, configEntries);
            productionFacts.RecipeEntries(configEntries);
            store.MergeSection(RecipesSection, configEntries);
            productionFacts.YieldEntries(configEntries);
            store.MergeSection(YieldsSection, configEntries);
            // The signature covers only the managed sections, so learned reserve lines force the write.
            if (learned) foreach (var line in learner.QuotaLines) store.SetItem(line.Section, line.Key, line.Value);
            SettingsEntries();
            // The fill uses the values the reload read, so only the flush right after it may fill: a later flush (a
            // learned fact) could re-add a line the user has since deleted.
            var filled = (fillSettings || dry) && store.AddMissing(SettingsSection, configEntries);
            if (!dry) learnCommit = fillSettings = false;
            var signature = store.Signature();
            if (dry) { store.ToText(); return; }
            if (signature == lastFlushSignature && !learned && !filled) return;
            Me.CustomData = store.ToText();
            loadedConfig = Me.CustomData;
            lastFlushSignature = signature;
        }

        // Null, logged with the parser's error, when the text doesn't parse.
        ConfigStore ParseConfig(string text, string failure)
        {
            var doc = new MyIniDocument();
            string error;
            if (doc.TryParse(text, out error)) return new ConfigStore(doc, CategoriesSection, ProductionSection, RecipesSection, YieldsSection);
            Log(failure + error);
            return null;
        }

        // AddMissing writes only the keys the user left out, so what lands in Custom Data is each one's default.
        void SettingsEntries()
        {
            configEntries.Empty();
            for (var i = 0; i < settings.Length; i++)
                // bool.ToString() is "False"; the README uses lower case.
                configEntries.Push(new KeyValuePair<string, string>(SettingKeys[i], IsSwitch(i) ? (On(i) ? "true" : "false") : settings[i].ToString()));
        }

        ReservePool GetOrAddPool(string name)
        {
            ReservePool pool;
            if (!reservePools.Get(name, out pool)) { pool = new ReservePool(name); reservePools[name] = pool; }
            return pool;
        }

        readonly string[] Panels = { "status", "debug", "log", "levels", "stock" };

        int PanelCount() => 3 + (reserveLcds?.Count ?? 0) + (stockLcds?.Count ?? 0);

        void RenderTick()
        {
            var levels = 3 + (reserveLcds?.Count ?? 0);
            var panels = PanelCount();
            if (renderCursor >= panels) renderCursor = 0; // the scan dropped an LCD since the last render
            lastPanel = Panels[renderCursor < 3 ? renderCursor : renderCursor < levels ? 3 : 4];
            if (renderCursor == 0) RenderStatusLcd();
            else if (renderCursor == 1) RenderDebugLcd();
            else if (renderCursor == 2) RenderLogLcd();
            else if (renderCursor < levels) RenderLevelsLcd(reserveLcds[renderCursor - 3]);
            else RenderStockLcd(stockLcds[renderCursor - levels]);
            renderCursor = renderCursor + 1 >= panels ? 0 : renderCursor + 1;
        }

        // Reads the ledger's stock tally, so it walks no inventory; a half-walked tally keeps the last frame. The keys
        // are retaken here once per completed tally, not on the plan tick, which can already run long, and sorted so
        // the panel order doesn't shuffle between cycles.
        void RenderStockLcd(Destination lcd)
        {
            if (!ledgerJob.IsDone) return;
            if (stockStale)
            {
                stockStale = false;
                productionLedger.CollectKeys(stockKeys);
                stockKeys.SortOrdinal();
                stockCategories.Empty();
                foreach (var key in stockKeys) stockCategories.Push(Category.ForKey(key, categoryOverrides));
            }
            renderBuffer.Empty();
            foreach (var category in lcd.AcceptedCategories)
                LevelsView.Render(renderBuffer, category, stockKeys, stockCategories, productionLedger);
            if (lcd.IsCatchAll) LevelsView.Render(renderBuffer, null, stockKeys, stockCategories, productionLedger);
            if (renderBuffer.Length == 0) renderBuffer.Put("name a category");
            WriteSurface(lcd.Surface);
        }

        // A bare tag means the default pool, as for a reserve container, never every pool: the status panel is the
        // all-pools view.
        void RenderLevelsLcd(ReserveContainer lcd)
        {
            renderBuffer.Empty();
            ReservePool pool;
            var s = lcd.Surface;
            if (reservePools.Get(lcd.Pool, out pool) && (pool.QuotaCount > 0 || pool.Containers > 0))
                LevelsView.Render(renderBuffer, pool, lcd.Page,
                    s == null ? 0 : LevelsView.Rows(s.SurfaceSize.Y, s.TextPadding, s.FontSize, Math.Min(s.TextureSize.X, s.TextureSize.Y)));
            else renderBuffer.Put(ReservePool.Label(lcd.Pool)).Put(" · no quotas, no container");
            WriteSurface(lcd.Surface);
        }

        // Drawn only while the leader is on another construct: the leader draws just its own construct's panels, so a
        // docked ship's would freeze reading working. Status shows no fills or production lines, stale without a scan.
        void RenderStandingBy()
        {
            renderCursor = renderCursor >= 2 ? 0 : renderCursor + 1;
            lastPanel = Panels[renderCursor];
            if (renderCursor == 1) { RenderDebugLcd(); return; }
            if (renderCursor == 2) { RenderLogLcd(); return; }
            PaintLights(Color.Lime);
            if (statusLcd == null) return;
            StatusView.Render(renderBuffer, ScriptVersion, Me.CustomName, "standing by", Clock.Hms(CurrentTime()), null, null, standbyMessages,
                -1, false, (int)settings[StatusWrap]);
            WriteSurface(statusLcd);
        }

        void RenderDebugLcd()
        {
            Profiler.Render(renderBuffer, ScriptVersion, Me.CustomName, leader != null ? "standing by" : Health(true), CadenceLabel(), cycleCount, lastManaged, lastDest, pacer, stats);
            WriteSurface(debugLcd); // monospace → the table columns line up
        }

        // A breach back-off is common (mostly GC stalls the limiter drops), so THROTTLED would be noise on the status panel.
        string Health(bool debug) =>
            pacer.Halted ? "HALTED" : learnMode ? "learning" : debug && pacer.Throttled ? "THROTTLED" : activelyWorking ? "working" : "idle";

        string CadenceLabel()
        {
            var f = Runtime.UpdateFrequency;
            return (f & UpdateFrequency.Update100) != 0 ? "U100"
                 : (f & UpdateFrequency.Update10) != 0 ? "U10"
                 : (f & UpdateFrequency.Update1) != 0 ? "U1" : "U0";
        }

        void RenderLogLcd()
        {
            if (logLcd == null || !messageLog.Dirty) return;
            messageLog.Render(renderBuffer);
            WriteSurface(logLcd, false);
            messageLog.Dirty = false;
        }

        void RenderStatusLcd()
        {
            PaintLights(pacer.Halted || pacer.StandingDown ? Color.Red : learnMode || NeedsReading() ? Color.Yellow : Color.Lime);
            if (statusLcd == null) return;
            BuildCategoryFills();
            // HasRoute=false marks a pool with only All quotas, rendered as a marker rather than a bar.
            for (var i = 0; i < reserveFillPools.Count; i++)
            {
                double fraction;
                reserveFills[i].HasRoute = reserveFillPools[i].TryQuotaFill(out fraction);
                reserveFills[i].Fraction = fraction;
            }
            StatusView.Render(renderBuffer, ScriptVersion, Me.CustomName, Health(false), Clock.Hms(CurrentTime()), categoryFills, reserveFills, statusMessages,
                markCheck.Controlled, craftPlanner.TrackedDisassembler != 0, (int)settings[StatusWrap]);
            WriteSurface(statusLcd);
        }

        // Write-on-change, as Color syncs to every client. A screen's setters skip an unchanged value themselves; its
        // background shows only in text mode, and its text stays the player's. Black text reads on all three colours;
        // white washes out on green and yellow.
        void PaintLights(Color colour)
        {
            if (lights == null) return;
            foreach (var light in lights)
                if (light.Color != colour) light.Color = colour;
            foreach (var screen in lightScreens)
            {
                screen.ContentType = ContentType.TEXT_AND_IMAGE;
                screen.BackgroundColor = colour;
                screen.FontColor = Color.Black;
            }
        }

        // Crafting and refining lines are the panel's normal work, not something to read.
        bool NeedsReading()
        {
            foreach (var lines in statusMessages)
                if (lines != production.Actions && lines.Count > 0) return true;
            return false;
        }

        // A coarse volume readout, not a placement decision, so no CanItemsBeAdded probe.
        void BuildCategoryFills()
        {
            foreach (var f in categoryFills) { f.Cur = f.Max = 0.0; f.Explicit = false; }
            var catchCur = 0.0;
            var catchMax = 0.0;
            var haveCatchAll = false;

            if (destinations != null)
                foreach (var dest in destinations)
                {
                    var cur = (double)(float)dest.Inventory.CurrentVolume;
                    var max = (double)(float)dest.Inventory.MaxVolume;
                    foreach (var cat in dest.AcceptedCategories)
                    {
                        var f = RowOf(cat);
                        if (f == null) continue;
                        f.Cur += cur; f.Max += max; f.Explicit = true;
                    }
                    if (dest.IsCatchAll) { catchCur += cur; catchMax += max; haveCatchAll = true; }
                }

            var catchFraction = catchMax > 0.0 ? catchCur / catchMax : 0.0;
            // A row of its own wins; else the catch-all's figure stands in, the catch-all row's own included.
            foreach (var f in categoryFills)
            {
                var own = f.Explicit && f != catchAllRow;
                f.HasRoute = own || f == catchAllRow || haveCatchAll;
                f.Overflow = !own && f != catchAllRow && haveCatchAll;
                f.Fraction = own ? (f.Max > 0.0 ? f.Cur / f.Max : 0.0) : f.HasRoute ? catchFraction : 0.0;
            }
        }

        CategoryFill RowOf(string cat)
        {
            foreach (var f in categoryFills) if (f.Name == cat) return f;
            return null;
        }

        // [Categories] targets get rows too, so one that no container takes shows ──no route── like a built-in. Sorted,
        // so renaming containers never reshuffles the panel.
        void RebuildCategoryRows()
        {
            customCategories.Empty();
            if (destinations != null)
                foreach (var dest in destinations)
                    foreach (var cat in dest.AcceptedCategories) Categories.AddCustom(customCategories, cat);
            foreach (var pair in categoryOverrides.Entries) Categories.AddCustom(customCategories, pair.Value);
            customCategories.SortOrdinal();
            var builtIns = Categories.All.Length;
            categoryFills.RemoveRange(builtIns, categoryFills.Count - builtIns);
            foreach (var cat in customCategories) categoryFills.Push(new CategoryFill(cat));
            if (destinations != null)
                foreach (var dest in destinations)
                    if (dest.IsCatchAll) { categoryFills.Push(catchAllRow); break; }
        }

        // Text, not sprites: a single WriteText is cheap and atomic, unlike a sprite DrawFrame.
        void WriteSurface(IMyTextSurface surface, bool monospace = true)
        {
            if (surface == null) return;
            if (surface.ContentType != ContentType.TEXT_AND_IMAGE) surface.ContentType = ContentType.TEXT_AND_IMAGE;
            if (monospace && surface.Font != "Monospace") surface.Font = "Monospace";
            surface.WriteText(renderBuffer.ToString());
        }

        // Stable, re-emitted verbatim once per run: SE clears the pane each run and every Echo appends, so live text
        // would flash. A stand-by PB on its leader's construct draws no panel, so the pane is its voice. The pane reads
        // square brackets as colour markup, so none may reach it, not even inside a block or grid name.
        void BuildEcho(string commandResult)
        {
            echoText = ("SHEPHERD v" + ScriptVersion
                     + (leader != null ? " standing by\n" + leader
                                         + " leads\nTo lead: a higher priority= in\nthe Settings section of Custom Data\n\n"
                        : learnMode ? " learning\nItems stay put. Run learn again\nto save, abortLearn to discard\n\n"
                        : " running\nLive info on tagged LCD panels\n\n")
                     + "Commands: learn, abortLearn,\nstatsReset, unloadShip"
                     + (commandResult != null ? "\n\n" + commandResult : "")).Replace('[', '(').Replace(']', ')');
        }

        // A command run is not a tick, so the loop won't repaint the pane until the next one.
        void ShowCommandResult(string result)
        {
            BuildEcho(result);
            Echo(echoText);
        }

        void BuildBlock(ManagedBlock mb)
        {
            var kind = Roles.FeedKindOf(mb.Block);
            AddFeed(mb, kind);
            // An unconfigured reserve is kept whole, so tagging a container never empties it before its quotas exist;
            // it still gets a pool, so its levels LCD can list what it holds.
            var pool = mb.IsReserve ? GetOrAddPool(mb.ReservePool) : null;
            var reversed = Roles.IsDisassembling(mb.Block);
            var mode = Roles.InputDrainFor(mb.Role, reversed);
            if (yieldSample.Active && yieldSample.RefineryId == mb.Block.EntityId)
                mode = yieldSample.Drains ? DrainMode.All : DrainMode.KeepAll;
            // A docked ship's fuel is topped up, never taken: what it holds leaves with it.
            if (mb.Docked && mb.Role == Role.Consumer) mode = DrainMode.KeepAll;
            // A docked ship's loadout leaves with it, so only home stock feeds. Nor does a machine tagged as a reserve: it
            // could be its own hungriest target.
            if (pool != null) mode = pool.QuotaCount == 0 ? DrainMode.KeepAll
                : On(FeedFromReserve) && !mb.Docked && mb.Role < Role.Consumer ? DrainMode.FeedQuota : DrainMode.KeepQuota;
            AddSource(mb.Input, mode, mode == DrainMode.KeepAll ? null : pool, LedgerKindFor(mb, kind), pool);
            if (mb.Output != null)
            {
                var id = mb.Block.EntityId;
                var outMode = blueprintProbe.OwnsOutput(id) || yieldSample.Holds && yieldSample.RefineryId == id
                    ? DrainMode.KeepAll : Roles.OutputDrainFor(reversed);
                if (outMode == DrainMode.All)
                {
                    double at;
                    if (harvestedAt.Get(id, out at) && gameSeconds - at < HarvestSeconds) outMode = DrainMode.ToDemand;
                    else dueOutputs[builtSources] = id;
                }
                AddSource(mb.Output, outMode, null, LedgerKind.Plain, null);
            }
            var assembler = mb.Block as IMyAssembler;
            if (assembler != null) builtAssemblers.Push(new AssemblerState { Assembler = assembler, Construct = mb.Construct, Mark = mb.Mark, QueueBuffer = productionQueueBuffer, ItemBuffer = itemBuffer, Upgrades = upgradeBuffer });
        }

        // A fed home machine loses its conveyor push/pull so the game stops topping it past our target; a docked one
        // keeps the pilot's setting, which would leave with the ship. At 0% a machine keeps its conveyor.
        void AddFeed(ManagedBlock mb, FeedKind kind)
        {
            if (kind == FeedKind.None) return;
            var category = Roles.FeedCategoryFor(kind);
            if (category == null) return;
            var pct = Math.Min(mb.Fill ?? settings[(int)kind], 100);
            if (pct <= 0.0) return;
            // Yield learning keeps its refinery's feed even when it is off: the sample reports the stop itself.
            var learning = yieldSample.Active && yieldSample.RefineryId == mb.Block.EntityId;
            if (!learning && !Roles.IsOperational(mb.Block)) return;
            if (!mb.Docked) Roles.DisableConveyorSystem(mb.Block);
            var target = (learning && (yieldSample.Phase == YieldPhase.Ready || yieldSample.Phase == YieldPhase.Feeding)
                ? 1.0 : pct / 100.0) * (double)(float)mb.Input.MaxVolume;
            // Greedy-feeding an ore yield learning waits on burns the sample unmeasured and holds loose stock below
            // the evidence floor forever, since machine inputs are ledger-protected.
            var feed = new MachineFeed(mb.Input, mb.Block.EntityId, mb.Block.CustomName, category, target,
                kind == FeedKind.Refinery ? openRefineryTakes : null, learning ? null : levelFills[(int)kind],
                kind == FeedKind.Refinery && Roles.MakesDeuterium(mb.Block), On(FeedCoMgToD2))
                // Refineries run greedily, so they would empty an ore reserve.
                { TakesReserve = kind != FeedKind.Refinery };
            if (learning) yieldSample.Bind(feed);
            acceptors.Push(feed);
            if (kind == FeedKind.Refinery) refineryFeeds.Push(feed);
        }

        // The sortSources list is itself the pool: rebind the instances we already have and only allocate for the
        // overflow, so a stable-size grid allocates zero InventorySource per cycle after warm-up.
        void AddSource(IMyInventory inventory, DrainMode mode, ReservePool drainPool, LedgerKind kind, ReservePool countPool)
        {
            if (builtSources < sortSources.Count) ((InventorySource)sortSources[builtSources]).Rebind(inventory, mode, drainPool);
            else sortSources.Push(new InventorySource(inventory, itemBuffer, mode, drainPool, categoryOverrides));
            builtSources++;
            ledgerKinds.Push(kind);
            countPools.Push(countPool);
        }

        // An intake self-limits on its pool's deficit, counted by the ledger walk that follows.
        void AddReserveIntakes(ScanResult scan)
        {
            reserveStates.Begin();
            shipPoolStates.Begin();
            foreach (var pool in reservePools.Values) pool.Containers = 0;
            homePools.Empty();
            foreach (var note in scan.Notes) reserveStates.Push(note);
            foreach (var reserve in scan.Reserves)
            {
                if (reserve.DualRole) reserveStates.Push(reserve.Block.CustomName + ": reserve ignores its [SHEPHERD:] tag");
                var pool = GetOrAddPool(reserve.Pool);
                pool.Containers++;
                if (!reserve.Docked) homePools.Push(reserve.Pool);
                if (pool.QuotaCount > 0) acceptors.Push(new ReserveIntake(reserve.Inventory, pool, reserve.Block.CustomName));
            }

            // A ship's pool is the ship's business: unconfigured here, its docked containers are simply kept whole, and
            // a pool flagged docked=true is expected to lose its containers whenever the ship is away. Those notes go
            // to the log, not the panel.
            foreach (var pool in reservePools.Values)
            {
                if (pool.Containers > 0 && pool.QuotaCount == 0)
                    (homePools.Contains(pool.Name) ? reserveStates : shipPoolStates).Push("reserve " + ReservePool.Label(pool.Name) + " has no quota section");
                else if (pool.QuotaCount > 0 && pool.Containers == 0 && !pool.AllAutomatic())
                    (pool.Docked ? shipPoolStates : reserveStates).Push("reserve " + ReservePool.Label(pool.Name) + " quotas unused - no container");
            }
            ReservePool.SharedAll(reservePools, allFirstPool, reserveStates);
            reserveStates.Commit();
            shipPoolStates.Commit();
        }

        // A fed machine's input is spoken for, so it is never disassembly surplus; a working refinery's ore also counts
        // as incoming ingots. A machine tagged catch-all stays a machine: feed protection outranks a stock-LCD readout.
        // Cobalt or magnesium fed to the deuterium processor would count as their ingots, which it never makes.
        LedgerKind LedgerKindFor(ManagedBlock mb, FeedKind kind) =>
            kind == FeedKind.Refinery && Roles.IsOperational(mb.Block) && !(On(FeedCoMgToD2) && Roles.MakesDeuterium(mb.Block))
                ? LedgerKind.Refining
          : kind != FeedKind.None ? LedgerKind.Protected
          : mb.CatchAll ? LedgerKind.CatchAll : LedgerKind.Plain;
    }

    // Trivial by design: the merge logic it backs is tested game-free. Blank text parses to an empty document, since
    // MyIni rejects it but the first write must start from a blank doc.
    public class MyIniDocument : IIniDocument
    {
        readonly MyIni ini = new MyIni();
        readonly List<MyIniKey> keyScratch = new List<MyIniKey>();

        public bool TryParse(string text, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            MyIniParseResult parse;
            if (ini.TryParse(text, out parse)) return true;
            error = parse.Error;
            return false;
        }

        public void SectionNames(List<string> into) => ini.GetSections(into);

        public void KeyNames(string section, List<string> into)
        {
            keyScratch.Empty();
            ini.GetKeys(section, keyScratch);
            foreach (var key in keyScratch) into.Push(key.Name);
        }

        public string Get(string section, string key)
        {
            var value = ini.Get(section, key);
            return value.IsEmpty ? null : value.ToString();
        }

        public void Set(string section, string key, string value) => ini.Set(section, key, value);

        public void DeleteKey(string section, string key) => ini.Delete(section, key);

        public string ToText() => ini.ToString();
    }
}
