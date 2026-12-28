using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using IngameScript;
using Moq;
using Sandbox.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI.Ingame;
using VRage.Game.GUI.TextPanel;
using VRage.ObjectBuilders;
using VRageMath;

namespace SHEPHERD.Tests
{
    // Runs the real Program offline, created the way the game creates a script: an uninitialized instance, the
    // IMyGridProgram members injected, then the constructor. Ticks advance game time by the wake rate the script last
    // asked for, so its timers (refractory, holds, heartbeats) run as in game, just without the wall-clock waits.
    public sealed class ProgramHarness
    {
        public readonly Program Program;
        readonly Mock<IMyProgrammableBlock> me = new Mock<IMyProgrammableBlock>();
        readonly Mock<IMyGridProgramRuntimeInfo> runtime = new Mock<IMyGridProgramRuntimeInfo>();
        readonly Mock<IMyGridTerminalSystem> terminal = new Mock<IMyGridTerminalSystem>();
        readonly Mock<IMyIntergridCommunicationSystem> igc = new Mock<IMyIntergridCommunicationSystem>();
        readonly Mock<IMyBroadcastListener> listener = new Mock<IMyBroadcastListener>();
        readonly Queue<MyIGCMessage> inbox = new Queue<MyIGCMessage>();
        readonly List<IMyTerminalBlock> blocks = new List<IMyTerminalBlock>();
        readonly List<IMyShipConnector> connectors = new List<IMyShipConnector>();
        readonly Dictionary<long, IMyTerminalBlock> byId = new Dictionary<long, IMyTerminalBlock>();
        readonly List<Action<double>> beforeTick = new List<Action<double>>();
        long nextId = 100;
        double gameSeconds;
        double pausedSeconds;

        public const long Owner = 7;
        public readonly IMyCubeGrid Home;

        // Every fetch throws while set, as a stand-in for any crash inside a cycle step.
        public bool FailFetch;
        // What the script reads as its previous run's time.
        public double RunMs = 0.05;
        public double GameSeconds => gameSeconds;
        // What the script reads as its instruction count so far in a run: past a quarter of the cap, so a start packs
        // no extra steps into a run unless a test lowers it.
        public int Instructions = 20000;
        public string Echo { get; private set; }
        // SE appends every Echo of a run to its detail pane, so more than one shows the banner twice.
        public int MostEchoesInARun { get; private set; }
        int echoesThisRun;
        // The script's latest broadcast on the election tag: rank, PB entity id, label.
        public MyTuple<long, long, string> LastHeartbeat { get; private set; }

        public ProgramHarness(IMyCubeGrid home, string pbName, string customData)
        {
            Home = home;
            me.SetupGet(b => b.CustomName).Returns(pbName);
            me.SetupProperty(b => b.CustomData, customData);
            me.SetupGet(b => b.CubeGrid).Returns(home);
            me.SetupGet(b => b.OwnerId).Returns(Owner);
            me.SetupGet(b => b.EntityId).Returns(1);
            byId[1] = me.Object;
            blocks.Add(me.Object);

            runtime.SetupProperty(r => r.UpdateFrequency, UpdateFrequency.None);
            runtime.SetupGet(r => r.LastRunTimeMs).Returns(() => RunMs);
            runtime.SetupGet(r => r.MaxInstructionCount).Returns(50000);
            runtime.SetupGet(r => r.CurrentInstructionCount).Returns(() => Instructions);
            runtime.SetupGet(r => r.TimeSinceLastRun).Returns(() => TimeSpan.FromSeconds(WakeSeconds() + pausedSeconds));

            terminal.Setup(t => t.GetBlocksOfType<IMyTerminalBlock>(It.IsAny<List<IMyTerminalBlock>>(), It.IsAny<Func<IMyTerminalBlock, bool>>()))
                .Callback<List<IMyTerminalBlock>, Func<IMyTerminalBlock, bool>>((list, collect) =>
                {
                    if (FailFetch) throw new InvalidOperationException("fetch failed");
                    list.Clear();
                    foreach (var b in blocks) if (collect == null || collect(b)) list.Add(b);
                });
            terminal.Setup(t => t.GetBlocksOfType(It.IsAny<List<IMyShipConnector>>(), It.IsAny<Func<IMyShipConnector, bool>>()))
                .Callback<List<IMyShipConnector>, Func<IMyShipConnector, bool>>((list, collect) =>
                {
                    list.Clear();
                    foreach (var c in connectors) if (collect == null || collect(c)) list.Add(c);
                });
            terminal.Setup(t => t.GetBlockWithId(It.IsAny<long>()))
                .Returns<long>(id => { IMyTerminalBlock b; return byId.TryGetValue(id, out b) ? b : null; });

            listener.SetupGet(l => l.HasPendingMessage).Returns(() => inbox.Count > 0);
            listener.Setup(l => l.AcceptMessage()).Returns(() => inbox.Dequeue());
            igc.SetupGet(i => i.Me).Returns(1001);
            igc.Setup(i => i.RegisterBroadcastListener(It.IsAny<string>())).Returns(listener.Object);
            igc.Setup(i => i.SendBroadcastMessage(It.IsAny<string>(), It.IsAny<MyTuple<long, long, string>>(), It.IsAny<TransmissionDistance>()))
                .Callback<string, MyTuple<long, long, string>, TransmissionDistance>((tag, data, range) => LastHeartbeat = data);

            Program = (Program)FormatterServices.GetUninitializedObject(typeof(Program));
            var gp = (Sandbox.ModAPI.IMyGridProgram)Program;
            gp.Runtime = runtime.Object;
            gp.Me = me.Object;
            gp.GridTerminalSystem = terminal.Object;
            gp.IGC_ContextGetter = () => igc.Object;
            gp.Echo = text => { Echo = text; if (++echoesThisRun > MostEchoesInARun) MostEchoesInARun = echoesThisRun; };
            typeof(Program).GetConstructor(Type.EmptyTypes).Invoke(Program, null);
        }

        // Setting it is a player's edit or another program's write.
        public string CustomData { get => me.Object.CustomData; set => me.Object.CustomData = value; }

        public UpdateFrequency Frequency => runtime.Object.UpdateFrequency;

        // Transfers out of AddStock containers and AddTank refills attempted, moved or not.
        public int EngineWrites;
        public int Refills;

        double WakeSeconds()
        {
            var f = runtime.Object.UpdateFrequency;
            return (f & UpdateFrequency.Update1) != 0 ? 1 / 60.0 : (f & UpdateFrequency.Update10) != 0 ? 10 / 60.0 : 100 / 60.0;
        }

        public static IMyCubeGrid Grid(string name, bool isStatic, bool large)
        {
            var g = new Mock<IMyCubeGrid>();
            g.SetupGet(x => x.CustomName).Returns(name);
            g.SetupGet(x => x.IsStatic).Returns(isStatic);
            g.SetupGet(x => x.GridSizeEnum).Returns(large ? MyCubeSize.Large : MyCubeSize.Small);
            g.Setup(x => x.IsSameConstructAs(It.IsAny<IMyCubeGrid>())).Returns<IMyCubeGrid>(other => other == g.Object);
            return g.Object;
        }

        // A text panel; every text written to it is appended to the returned list.
        public List<string> AddPanel(string name, IMyCubeGrid grid = null)
        {
            List<Color> backgrounds;
            return AddPanel(name, out backgrounds, grid);
        }

        // As above, its background colours, every one written, appended to `backgrounds`.
        readonly Dictionary<string, IMyTextPanel> panels = new Dictionary<string, IMyTextPanel>();
        public Color FontColour(string panelName) => panels[panelName].FontColor;

        public List<string> AddPanel(string name, out List<Color> backgrounds, IMyCubeGrid grid = null)
        {
            var frames = new List<string>();
            var colours = backgrounds = new List<Color>();
            var panel = new Mock<IMyTextPanel>();
            Place(panel, name, grid);
            panel.SetupProperty(p => p.ContentType, ContentType.NONE);
            panel.SetupProperty(p => p.Font, "Debug");
            panel.SetupProperty(p => p.FontColor, Color.White);
            panels[name] = panel.Object;
            panel.SetupGet(p => p.BackgroundColor).Returns(() => colours.Count == 0 ? Color.Black : colours[colours.Count - 1]);
            panel.SetupSet(p => p.BackgroundColor = It.IsAny<Color>()).Callback<Color>(colours.Add);
            panel.Setup(p => p.WriteText(It.IsAny<string>(), It.IsAny<bool>()))
                .Callback<string, bool>((text, append) => frames.Add(text)).Returns(true);
            Add(panel.Object);
            return frames;
        }

        // A working assembler that can make only `blueprints`; what the script queues on it is recorded, never built.
        public List<string> AddAssembler(string name, string model, params string[] blueprints)
        {
            ItemDefinitions.RegisterBlueprintType();
            var queued = new List<string>();
            var assembler = new Mock<IMyAssembler>();
            Place(assembler, name, null);
            assembler.SetupGet(a => a.BlockDefinition).Returns(new SerializableDefinitionId(default(MyObjectBuilderType), model));
            assembler.SetupProperty(a => a.CooperativeMode, false);
            assembler.SetupProperty(a => a.Mode, MyAssemblerMode.Assembly);
            assembler.SetupGet(a => a.Enabled).Returns(true);
            assembler.SetupGet(a => a.IsFunctional).Returns(true);
            assembler.SetupGet(a => a.IsWorking).Returns(true);
            assembler.Setup(a => a.CanUseBlueprint(It.IsAny<MyDefinitionId>()))
                .Returns<MyDefinitionId>(id => Array.IndexOf(blueprints, id.SubtypeName) >= 0);
            assembler.Setup(a => a.GetQueue(It.IsAny<List<MyProductionItem>>()));
            assembler.Setup(a => a.InsertQueueItem(It.IsAny<int>(), It.IsAny<MyDefinitionId>(), It.IsAny<double>()))
                .Callback<int, MyDefinitionId, double>((at, id, amount) => queued.Add(id.SubtypeName + " " + amount));
            assembler.SetupGet(a => a.HasInventory).Returns(true);
            assembler.SetupGet(a => a.InventoryCount).Returns(2);
            assembler.Setup(a => a.GetInventory(It.IsAny<int>())).Returns(new Mock<IMyInventory>().Object);
            assemblers[name] = assembler.Object;
            Add(assembler.Object);
            return queued;
        }

        readonly Dictionary<string, IMyAssembler> assemblers = new Dictionary<string, IMyAssembler>();
        public bool IsCooperative(string assemblerName) => assemblers[assemblerName].CooperativeMode;

        // A block with `count` screens and no inventory, like a button panel; frames[i] collects screen i's texts.
        public List<string>[] AddScreens(string name, int count)
        {
            var frames = new List<string>[count];
            var block = new Mock<IMyTerminalBlock>();
            Place(block, name, null);
            var provider = block.As<IMyTextSurfaceProvider>();
            provider.SetupGet(p => p.SurfaceCount).Returns(count);
            for (var i = 0; i < count; i++)
            {
                var texts = frames[i] = new List<string>();
                var surface = new Mock<IMyTextSurface>();
                surface.SetupProperty(s => s.ContentType, ContentType.NONE);
                surface.SetupProperty(s => s.Font, "Debug");
                surface.Setup(s => s.WriteText(It.IsAny<string>(), It.IsAny<bool>()))
                    .Callback<string, bool>((text, append) => texts.Add(text)).Returns(true);
                var index = i;
                provider.Setup(p => p.GetSurface(index)).Returns(surface.Object);
            }
            Add(block.Object);
            return frames;
        }

        // A light, white as built; every colour written to it is appended to the returned list.
        public List<Color> AddLight(string name, IMyCubeGrid grid = null)
        {
            var colours = new List<Color>();
            var light = new Mock<IMyLightingBlock>();
            Place(light, name, grid);
            light.SetupGet(l => l.Color).Returns(() => colours.Count == 0 ? Color.White : colours[colours.Count - 1]);
            light.SetupSet(l => l.Color = It.IsAny<Color>()).Callback<Color>(colours.Add);
            Add(light.Object);
            return colours;
        }

        // A cargo container holding nothing, its fill reported as used / max volume; `room` is its answer to whether
        // an item fits.
        public void AddCargo(string name, double used, double max, bool room = false)
        {
            var inventory = new Mock<IMyInventory>();
            inventory.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(room);
            inventory.SetupGet(i => i.CurrentVolume).Returns((MyFixedPoint)used);
            inventory.SetupGet(i => i.MaxVolume).Returns((MyFixedPoint)max);
            var cargo = new Mock<IMyCargoContainer>();
            Place(cargo, name, null);
            cargo.SetupGet(c => c.HasInventory).Returns(true);
            cargo.SetupGet(c => c.InventoryCount).Returns(1);
            cargo.Setup(c => c.GetInventory(It.IsAny<int>())).Returns(inventory.Object);
            cargo.Setup(c => c.GetInventory()).Returns(inventory.Object);
            Add(cargo.Object);
        }

        // What the conveyor search answers for a stock whose items never move.
        public bool StockHasPath;

        // An untagged cargo container holding `items`, which nothing ever moves out.
        public void AddStock(string name, params MyInventoryItem[] items)
        {
            var inventory = new Mock<IMyInventory>();
            inventory.SetupGet(i => i.MaxVolume).Returns((MyFixedPoint)10);
            inventory.Setup(i => i.GetItems(It.IsAny<List<MyInventoryItem>>(), It.IsAny<Func<MyInventoryItem, bool>>()))
                .Callback<List<MyInventoryItem>, Func<MyInventoryItem, bool>>((list, keep) => list.AddRange(items));
            inventory.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<MyInventoryItem>(), It.IsAny<MyFixedPoint?>()))
                .Callback(() => EngineWrites++).Returns(false);
            inventory.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool?>(), It.IsAny<MyFixedPoint?>()))
                .Callback(() => EngineWrites++).Returns(false);
            inventory.Setup(i => i.IsConnectedTo(It.IsAny<IMyInventory>())).Returns(() => StockHasPath);
            var cargo = new Mock<IMyCargoContainer>();
            inventory.SetupGet(i => i.Owner).Returns(cargo.Object);
            Place(cargo, name, null);
            cargo.SetupGet(c => c.HasInventory).Returns(true);
            cargo.SetupGet(c => c.InventoryCount).Returns(1);
            cargo.Setup(c => c.GetInventory(It.IsAny<int>())).Returns(inventory.Object);
            cargo.Setup(c => c.GetInventory()).Returns(inventory.Object);
            Add(cargo.Object);
        }

        // An untagged cargo container whose stacks each leave whole on their first transfer.
        public List<MyInventoryItem> AddMovingStock(string name, params MyInventoryItem[] items)
        {
            var held = new List<MyInventoryItem>(items);
            Func<bool> move = () => { EngineWrites++; return true; };
            var inventory = new Mock<IMyInventory>();
            inventory.SetupGet(i => i.MaxVolume).Returns((MyFixedPoint)10);
            inventory.Setup(i => i.GetItems(It.IsAny<List<MyInventoryItem>>(), It.IsAny<Func<MyInventoryItem, bool>>()))
                .Callback<List<MyInventoryItem>, Func<MyInventoryItem, bool>>((list, keep) => list.AddRange(held));
            inventory.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<MyInventoryItem>(), It.IsAny<MyFixedPoint?>()))
                .Returns<IMyInventory, MyInventoryItem, MyFixedPoint?>((dst, item, amount) => held.RemoveAll(s => s.ItemId == item.ItemId) > 0 && move());
            var cargo = new Mock<IMyCargoContainer>();
            Place(cargo, name, null);
            cargo.SetupGet(c => c.HasInventory).Returns(true);
            cargo.SetupGet(c => c.InventoryCount).Returns(1);
            cargo.Setup(c => c.GetInventory(It.IsAny<int>())).Returns(inventory.Object);
            cargo.Setup(c => c.GetInventory()).Returns(inventory.Object);
            Add(cargo.Object);
            return held;
        }

        // What the inventories of the two methods below hold, by volume; every item is 1 L, as ItemDefinitions registers.
        readonly Dictionary<IMyInventory, double> volumes = new Dictionary<IMyInventory, double>();
        public double VolumeOf(IMyInventory inventory) => volumes[inventory];

        // A cargo container holding one stack that really moves: capped amounts leave the rest behind. It takes nothing
        // in. Unreachable, every transfer out of it is tried and refused.
        public IMyInventory AddStack(string name, MyItemType type, double amount, IMyCubeGrid grid = null, bool reachable = true)
        {
            var cargo = new Mock<IMyCargoContainer>();
            Place(cargo, name, grid);
            var inventory = InventoryOf(cargo, 1000, null);
            volumes[inventory.Object] = amount / 1000;
            inventory.Setup(i => i.GetItems(It.IsAny<List<MyInventoryItem>>(), It.IsAny<Func<MyInventoryItem, bool>>()))
                .Callback<List<MyInventoryItem>, Func<MyInventoryItem, bool>>((list, keep) =>
                {
                    if (volumes[inventory.Object] > 1e-9) list.Add(new MyInventoryItem(type, 1, (MyFixedPoint)(volumes[inventory.Object] * 1000)));
                });
            inventory.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<MyInventoryItem>(), It.IsAny<MyFixedPoint?>()))
                .Returns<IMyInventory, MyInventoryItem, MyFixedPoint?>((dst, item, asked) =>
                {
                    EngineWrites++;
                    if (!reachable) return false;
                    var volume = (double)(asked ?? item.Amount) / 1000;
                    volumes[inventory.Object] -= volume;
                    volumes[dst] += volume;
                    return true;
                });
            Add(cargo.Object);
            return inventory.Object;
        }

        // A working block with an empty 1 m3 input that takes only `fuel` (null = anything): a machine to feed, or a
        // container to store in.
        public IMyInventory AddTaker<T>(string name, MyItemType? fuel, IMyCubeGrid grid = null) where T : class, IMyTerminalBlock
        {
            var block = new Mock<T>();
            Place(block, name, grid);
            block.SetupGet(b => b.BlockDefinition).Returns(new SerializableDefinitionId(default(MyObjectBuilderType), "Taker"));
            block.As<IMyFunctionalBlock>().SetupGet(b => b.Enabled).Returns(true);
            var inventory = InventoryOf(block, 1, fuel ?? default(MyItemType), fuel == null);
            volumes[inventory.Object] = 0;
            Add(block.Object);
            return inventory.Object;
        }

        Mock<IMyInventory> InventoryOf<T>(Mock<T> block, double max, MyItemType? takes, bool takesAll = false) where T : class, IMyTerminalBlock
        {
            var inventory = new Mock<IMyInventory>();
            inventory.SetupGet(i => i.Owner).Returns(block.Object);
            inventory.SetupGet(i => i.MaxVolume).Returns((MyFixedPoint)max);
            inventory.SetupGet(i => i.CurrentVolume).Returns(() => (MyFixedPoint)volumes[inventory.Object]);
            inventory.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>()))
                .Returns<MyFixedPoint, MyItemType>((amount, type) => (takesAll || takes == type) && volumes[inventory.Object] < max);
            block.SetupGet(b => b.HasInventory).Returns(true);
            block.SetupGet(b => b.InventoryCount).Returns(1);
            block.Setup(b => b.GetInventory(0)).Returns(inventory.Object);
            block.Setup(b => b.GetInventory()).Returns(inventory.Object);
            return inventory;
        }

        // Two containers' worth of behaviour the bottle sweep needs: stacks that move whole, both ways, between a cargo
        // container and a tank whose refills use no gas. An arriving stack gets a new id, as in the game.
        public void AddBottleRoundTrip(params MyInventoryItem[] items)
        {
            var contents = new Dictionary<IMyInventory, List<MyInventoryItem>>();
            uint arrived = 1000;
            Func<IMyTerminalBlock, List<MyInventoryItem>, IMyInventory> inventoryOf = (block, held) =>
            {
                var inventory = new Mock<IMyInventory>();
                inventory.SetupGet(i => i.MaxVolume).Returns((MyFixedPoint)10);
                inventory.SetupGet(i => i.Owner).Returns(block);
                inventory.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(true);
                inventory.Setup(i => i.GetItems(It.IsAny<List<MyInventoryItem>>(), It.IsAny<Func<MyInventoryItem, bool>>()))
                    .Callback<List<MyInventoryItem>, Func<MyInventoryItem, bool>>((list, keep) => list.AddRange(held));
                inventory.Setup(i => i.TransferItemTo(It.IsAny<IMyInventory>(), It.IsAny<MyInventoryItem>(), It.IsAny<MyFixedPoint?>()))
                    .Returns<IMyInventory, MyInventoryItem, MyFixedPoint?>((dst, item, amount) =>
                    {
                        EngineWrites++;
                        if (held.RemoveAll(s => s.ItemId == item.ItemId) == 0) return false;
                        contents[dst].Add(new MyInventoryItem(item.Type, ++arrived, item.Amount));
                        return true;
                    });
                contents[inventory.Object] = held;
                return inventory.Object;
            };
            var cargo = new Mock<IMyCargoContainer>();
            Place(cargo, "Bottles", null);
            cargo.SetupGet(c => c.HasInventory).Returns(true);
            cargo.SetupGet(c => c.InventoryCount).Returns(1);
            var stored = inventoryOf(cargo.Object, new List<MyInventoryItem>(items));
            cargo.Setup(c => c.GetInventory(It.IsAny<int>())).Returns(stored);
            cargo.Setup(c => c.GetInventory()).Returns(stored);
            Add(cargo.Object);
            var tank = Mock.Get(AddTank("Tank", true));
            var inTank = inventoryOf(tank.Object, new List<MyInventoryItem>());
            tank.Setup(t => t.GetInventory(It.IsAny<int>())).Returns(inTank);
            tank.Setup(t => t.GetInventory()).Returns(inTank);
        }

        public bool TanksWork = true;

        // A gas tank: a bottle refill station, empty unless it holds gas and takes bottles.
        public IMyGasTank AddTank(string name, bool gas = false)
        {
            var inventory = new Mock<IMyInventory>();
            inventory.Setup(i => i.CanItemsBeAdded(It.IsAny<MyFixedPoint>(), It.IsAny<MyItemType>())).Returns(gas);
            var tank = new Mock<IMyGasTank>();
            Place(tank, name, null);
            tank.SetupGet(t => t.IsWorking).Returns(() => TanksWork);
            tank.SetupProperty(t => t.AutoRefillBottles, true);
            tank.SetupGet(t => t.FilledRatio).Returns(gas ? 1.0 : 0.0);
            tank.SetupGet(t => t.HasInventory).Returns(true);
            tank.SetupGet(t => t.InventoryCount).Returns(1);
            tank.Setup(t => t.RefillBottles()).Callback(() => { EngineWrites++; Refills++; });
            tank.Setup(t => t.GetInventory(It.IsAny<int>())).Returns(inventory.Object);
            tank.Setup(t => t.GetInventory()).Returns(inventory.Object);
            Add(tank.Object);
            return tank.Object;
        }

        // A connected connector pair between two grids, both ends listed as the terminal system lists them.
        public void Dock(IMyCubeGrid a, IMyCubeGrid b)
        {
            var ca = new Mock<IMyShipConnector>();
            var cb = new Mock<IMyShipConnector>();
            Place(ca, "Connector", a);
            Place(cb, "Connector", b);
            ca.SetupGet(c => c.Status).Returns(MyShipConnectorStatus.Connected);
            cb.SetupGet(c => c.Status).Returns(MyShipConnectorStatus.Connected);
            ca.SetupGet(c => c.OtherConnector).Returns(cb.Object);
            cb.SetupGet(c => c.OtherConnector).Returns(ca.Object);
            foreach (var c in new[] { ca.Object, cb.Object }) { connectors.Add(c); Add(c); }
        }

        // Another SHEPHERD PB on `grid`, heard every heartbeat from now on, as its own broadcasts would arrive.
        public void AddPeer(string pbName, IMyCubeGrid grid, long rank, long address)
        {
            var pb = new Mock<IMyProgrammableBlock>();
            Place(pb, pbName, grid);
            Add(pb.Object);
            var label = pbName + " on " + grid.CustomName;
            var nextBeat = 0.0;
            beforeTick.Add(now =>
            {
                if (now < nextBeat) return;
                nextBeat = now + PeerElection.LeadHeartbeatSeconds;
                inbox.Enqueue(new MyIGCMessage(new MyTuple<long, long, string>(rank, pb.Object.EntityId, label), "SHEPHERD", address));
            });
        }

        void Place<T>(Mock<T> block, string name, IMyCubeGrid grid) where T : class, IMyTerminalBlock
        {
            var id = nextId++;
            block.SetupGet(b => b.CustomName).Returns(name);
            block.SetupGet(b => b.CubeGrid).Returns(grid ?? Home);
            block.SetupGet(b => b.OwnerId).Returns(Owner);
            block.SetupGet(b => b.EntityId).Returns(id);
            block.SetupGet(b => b.IsFunctional).Returns(true);
        }

        void Add(IMyTerminalBlock block)
        {
            blocks.Add(block);
            byId[block.EntityId] = block;
        }

        public void Tick(int count = 1)
        {
            for (var i = 0; i < count; i++)
            {
                gameSeconds += WakeSeconds() + pausedSeconds;
                foreach (var a in beforeTick) a(gameSeconds);
                echoesThisRun = 0;
                Program.Main("", UpdateType.Update1);
                pausedSeconds = 0;
            }
        }

        // Game time the world runs before the script's next run, as when the server leaves the PB unrun.
        public void Pause(double seconds) => pausedSeconds += seconds;

        // Ticks until `done` holds, failing after `limit` ticks so a regression can't hang the run.
        public void TickUntil(Func<bool> done, int limit = 5000)
        {
            for (var i = 0; i < limit; i++)
            {
                if (done()) return;
                Tick();
            }
            throw new InvalidOperationException("condition not reached in " + limit + " ticks; echo: " + Echo);
        }

        public void Command(string argument) => Program.Main(argument, UpdateType.Terminal);
    }
}
