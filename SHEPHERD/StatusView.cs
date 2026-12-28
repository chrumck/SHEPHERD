using System;
using System.Collections.Generic;
using System.Text;

namespace IngameScript
{
    // Actions stay off the log: a per-plan changing amount would make it a per-cycle stream. States go through a
    // StateChannel, so the panel line and the log entry are one string and can't word a condition differently.
    public class ProductionStatus
    {
        public readonly List<string> Actions = new List<string>();
        readonly StateChannel states;
        static readonly string[] Unassigned = { ": no Main assembler", ": Main assembler off", ": Main assembler disassembling", ": no assembler" };

        public ProductionStatus(Action<string> log) { states = new StateChannel(log); }

        public List<string> States => states.Current;

        public void Compose(CraftPlanner craft, RefinePlanner refine, DiscoveryCoordinator discovery,
                            BlueprintProbe probe, YieldSample sample, MarkCheck marks)
        {
            Actions.Empty();
            states.Begin();
            foreach (var a in craft.Actions)
            {
                if (a.Kind == CraftActionKind.AppendAssembly) Actions.Push("crafting " + a.Item + " +" + craft.Items(a));
                else if (a.Kind == CraftActionKind.AppendDisassembly) Actions.Push("disassembling " + a.Item + " " + craft.Items(a));
            }
            foreach (var r in refine.Requests) Actions.Push("refining " + r.Ore + " for " + r.Ingot);
            // A knowledge request already says learning is under way; the generic obstruction would restate it.
            foreach (var key in craft.NeedBlueprint)
                if (!discovery.HasBlueprint(key)) states.Push("craft " + key + ": no blueprint");
            states.Push(probe.Status);
            foreach (var line in marks.Problems) states.Push(line);
            // A mark problem already says why nothing takes orders, so "no Main" would only restate it.
            for (var why = 0; why < craft.Unassigned.Length; why++)
                if (marks.Problems.Count == 0 || why % CraftPlanner.Disassembly != CraftPlanner.NoMain)
                    foreach (var key in craft.Unassigned[why])
                        states.Push(why < CraftPlanner.Disassembly ? "craft " + key + Unassigned[why]
                            : "disassemble " + key + (why == CraftPlanner.Disassembly + CraftPlanner.NoAssembler ? ": no free assembler" : Unassigned[why - CraftPlanner.Disassembly]));
            foreach (var key in craft.HeldAssembly) states.Push("craft " + key + ": disassembly queued");
            foreach (var key in craft.HeldDisassembly) states.Push("disassemble " + key + ": assembly queued");
            states.Push(craft.StalledQueueStatus);
            foreach (var key in refine.NeedYield)
                if (!sample.Active || sample.Ore != key) states.Push("refine " + key + ": yield unknown");
            states.Push(sample.Status);
            foreach (var line in refine.Blocked) states.Push(line);
            states.Commit();
        }
    }

    // Reused across renders. Overflow marks a category whose only home is the catch-all: repeating the catch-all
    // row's fill on every such row would hide which categories have a container of their own.
    public class CategoryFill
    {
        public readonly string Name;
        public bool HasRoute, Explicit, Overflow;
        public double Fraction, Cur, Max;
        public CategoryFill(string name) { Name = name; }
    }

    // One text string of block chars, never sprites: a sprite DrawFrame is an atomic multi-ms spike, a WriteText cheap.
    public static class StatusView
    {
        const int BarWidth = 10;
        const int NamePad = 15;              // widest built-in ("Consumables", 11) + headroom for learned categories
        const char Filled = '█';
        const char Empty = '░';
        const string Rule = "─────────────────────────"; // NamePad + BarWidth wide

        // stamp shares the log lines' clock, so a log entry's age reads against it. blockName has its own line so a
        // long name never pushes the health word off the panel. messages' lists are filled in place, so a render
        // never allocates. assemblers sits above the rule because it describes the setup; negative omits it.
        public static void Render(StringBuilder sb, string version, string blockName, string health, string stamp,
                                  List<CategoryFill> fills, List<CategoryFill> reserves, List<List<string>> messages,
                                  int assemblers = -1, bool disassembling = false, int wrap = 0)
        {
            sb.Empty().Put("SHEPHERD ").Put(version).Put(" · ").Line(health)
              .Line(blockName)
              .Line(stamp);
            if (assemblers >= 0)
                sb.Put(assemblers).Put(assemblers == 1 ? " Assembler Controlled" : " Assemblers Controlled")
                    .Line(disassembling ? ", one disassembling" : "");
            if (fills != null) Rows(sb, fills, "──no route──", false);
            if (reserves != null && reserves.Count > 0)
            {
                sb.Line(Rule);
                // A pool with only All quotas has no target to measure against.
                Rows(sb, reserves, "──all──", true);
            }
            // Drawn even with nothing to say, so the layout doesn't shift as states come and go.
            sb.Line(Rule);
            // A panel's font is sized to its bars, so a long message would run off the edge; continuations are indented
            // so each still reads as one message.
            if (messages != null)
                foreach (var block in messages)
                    foreach (var message in block)
                    {
                        var line = message;
                        var indent = "";
                        while (wrap > 2 && indent.Length + line.Length > wrap)
                        {
                            var room = wrap - indent.Length;
                            var cut = line.LastIndexOf(' ', room);
                            if (cut < 1) cut = room;
                            sb.Put(indent).Line(line.Cut(0, cut));
                            line = line.Cut(cut).TrimStart();
                            indent = "  ";
                        }
                        sb.Put(indent).Line(line);
                    }
        }

        // Reserve quota fill can be over-stocked, category volume fill cannot.
        static void Rows(StringBuilder sb, List<CategoryFill> rows, string unrouted, bool allowOver)
        {
            foreach (var r in rows)
            {
                var pad = r.Name?.Length ?? 0;
                sb.Put(r.Name).Append(' ', pad < NamePad ? NamePad - pad : 1);
                if (!r.HasRoute) sb.Line(unrouted);
                else if (r.Overflow) sb.Line("──catch-all──");
                else
                {
                    var fraction = r.Fraction < 0 ? 0 : r.Fraction;
                    var frac = fraction > 1 ? 1 : fraction;
                    var filled = (int)(frac * BarWidth + 0.5);
                    for (var i = 0; i < BarWidth; i++) sb.Put(i < filled ? Filled : Empty);
                    sb.Put(' ').Put((int)((allowOver ? fraction : frac) * 100 + 0.5)).Line("%");
                }
            }
        }
    }

    // Grouped under the TypeId so the type tells Ore/Iron from Ingot/Iron and header + "/" + line name rebuilds the
    // Custom Data key. An unconfigured pool lists everything its containers hold, so the user can read the keys.
    public static class LevelsView
    {
        static readonly List<string> keys = new List<string>();
        static readonly List<double> amounts = new List<double>();
        static readonly List<string> levels = new List<string>();
        static readonly Dictionary<string, int> groupOf = new Dictionary<string, int>();
        static readonly List<int> group = new List<int>(), starts = new List<int>(), order = new List<int>();

        // page 0 = the whole list; page N = the Nth screenful of rows lines, the pool header included.
        public static void Render(StringBuilder sb, ReservePool pool, int page = 0, int rows = 0)
        {
            var configured = pool.QuotaCount > 0;
            keys.Empty();
            if (configured) keys.AddRange(pool.Quotas.Keys);
            else keys.AddRange(pool.Counts.Keys);
            amounts.Empty();
            foreach (var key in keys) amounts.Push(pool.Count(key));

            double fill;
            sb.Put(pool.Name.Length == 0 ? "(default)" : pool.Name).Put(" · ").Put(
                pool.Containers == 0 ? "no container"
                : !configured ? "no quotas"
                : pool.TryQuotaFill(out fill) ? (int)(fill * 100.0 + 0.5) + "%" : "all");
            var end = sb.Length;
            var pages = Lines(sb.Line(), configured ? pool : null, page, rows - 1);
            if (page > 0) sb.Insert(end, " · " + page + "/" + pages);
        }

        // The text a screen draws: Monospace lines are 37 px at the font's own scale, which the game multiplies by
        // 144/185, drawn at FontSize × the texture's shorter side ÷ 512 inside the surface less TextPadding % per side.
        public static int Rows(float height, float padding, float fontSize, float textureSide) =>
            (int)(height * (1 - padding / 50) / (28.8f * fontSize * textureSide / 512));

        // stockKeys/categories are parallel. A null category is the catch-all section: what the catch-all containers
        // hold, of any category.
        public static void Render(StringBuilder sb, string category, List<string> stockKeys, List<string> categories, ProductionLedger ledger)
        {
            if (sb.Length > 0) sb.Line();
            keys.Empty();
            amounts.Empty();
            for (var i = 0; i < stockKeys.Count; i++)
            {
                if (category != null && categories[i] != category) continue;
                var amount = category == null ? ledger.Of(stockKeys[i]).Caught : ledger.Of(stockKeys[i]).Stock;
                if (amount > 0) { keys.Push(stockKeys[i]); amounts.Push(amount); }
            }
            sb.Put(category ?? "catch-all").Put(" · ").Line(keys.Count == 0 ? "empty" : keys.Count + " items");
            Lines(sb, null);
        }

        // Returns how many pages of room lines the list takes. A type line never ends a page, and a page that starts
        // mid-group repeats it: the type line + "/" + an item's name is the item's quota key.
        static int Lines(StringBuilder sb, ReservePool quotas, int page = 0, int room = 0)
        {
            var width = 0;
            var levelWidth = 0;
            levels.Empty();
            for (var i = 0; i < keys.Count; i++)
            {
                width = Math.Max(width, Name(keys[i]).Length);
                Quota q;
                var level = Amount(amounts[i]);
                if (quotas != null && quotas.Quotas.Get(keys[i], out q)) level += "/" + q.Format();
                levels.Push(level);
                levelWidth = Math.Max(levelWidth, level.Length);
            }

            // A counting pass, not a sort: a stock panel can list hundreds of items in one run.
            groupOf.Empty();
            group.Empty();
            starts.Empty();
            order.Empty();
            foreach (var key in keys)
            {
                var type = TypeOf(key);
                int g;
                if (!groupOf.Get(type, out g)) { groupOf[type] = g = starts.Count; starts.Push(0); }
                starts[g]++;
                group.Push(g);
                order.Push(0);
            }
            for (int g = 0, at = 0; g < starts.Count; g++) { var c = starts[g]; starts[g] = at; at += c; }
            for (var i = 0; i < keys.Count; i++) order[starts[group[i]]++] = i;
            int pages = 1, used = 0;
            for (var n = 0; n < order.Count; n++)
            {
                var j = order[n];
                var key = keys[j];
                var head = n == 0 || group[j] != group[order[n - 1]];
                if (page > 0 && used > 0 && used + (head ? 2 : 1) > room) { pages++; used = 0; }
                head |= used == 0;
                used += head ? 2 : 1;
                if (page > 0 && pages != page) continue;
                if (head) sb.Line(TypeOf(key));
                sb.Put(' ').Put(Name(key).PadRight(width)).Put("  ").Put(levels[j]);
                Quota q;
                // All has no amount to measure against, and a 0 target none to divide by.
                if (quotas != null && quotas.Quotas.Get(key, out q) && q.Mode != QuotaMode.All && q.Target > 0)
                    sb.Append(' ', levelWidth - levels[j].Length).Put(((int)(amounts[j] / q.Target * 100.0 + 0.5) + "%").PadLeft(6));
                sb.Line();
            }
            return pages;
        }

        // The one place a display name is derived, so an alias lookup would replace only this.
        static string Name(string key) => key.Cut(key.IndexOf('/') + 1);

        static string TypeOf(string key)
        {
            var slash = key.IndexOf('/');
            return slash < 0 ? "" : key.Cut(0, slash);
        }

        // Exact below ten thousand so a typed target reads back as written; ingots carry fractions. No millions
        // suffix: an M after the number is the Min quota letter, so 2,000,000 reads 2000k.
        public static string Amount(double v) =>
            v >= 1e4 ? (v / 1e3).ToString("0.#") + "k"
            : v.ToString("0.#");
    }
}
