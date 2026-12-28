using System;
using System.Collections.Generic;

namespace IngameScript
{
    // Ratio is Output units per unit of ore.
    public struct OreYield
    {
        public string Output;
        public double Ratio;
    }

    // Vanilla facts are baked in; only learned modded additions persist.
    public class ProductionFacts
    {
        // Most vanilla blueprints follow a convention resolved live (blueprint == item subtype, or + "Component"), so
        // only the exceptions are baked, from the game's Blueprints.sbc. Entry: [<type>/]<name>[;<n>[;<blueprint name>]]
        // for item "<type>/<name>" (a PhysicalGunObject's subtype adds "Item") and blueprint "Position<n, 4 digits>_" +
        // the blueprint name, by default <name>. The type carries over from the entry before; n defaults to its n + 10.
        const string BakedBlueprints =
            "Component/Canvas;40|ConsumableItem/Medkit;21|Powerkit;22|Datapad/Datapad;30"
            + "|OxygenContainerObject/OxygenBottle;10|GasContainerObject/HydrogenBottle;20|PhysicalGunObject/FlareGun;0"
            + "|SemiAutoPistol|FullAutoPistol|ElitePistol;30;EliteAutoPistol|AutomaticRifle|RapidFireAutomaticRifle"
            + "|PreciseAutomaticRifle|UltimateAutomaticRifle|BasicHandHeldLauncher|AdvancedHandHeldLauncher"
            + "|AngleGrinder;10|AngleGrinder2|AngleGrinder3|AngleGrinder4|HandDrill|HandDrill2|HandDrill3|HandDrill4"
            + "|Welder|Welder2|Welder3|Welder4|AmmoMagazine/FlareClip;0;FlareGunMagazine|SemiAutoPistolMagazine"
            + "|FullAutoPistolMagazine|ElitePistolMagazine|AutomaticRifleGun_Mag_20rd"
            + "|RapidFireAutomaticRifleGun_Mag_50rd|PreciseAutomaticRifleGun_Mag_5rd|UltimateAutomaticRifleGun_Mag_30rd"
            + "|NATO_25x184mm;80;NATO_25x184mmMagazine|AutocannonClip|Missile200mm|MediumCalibreAmmo|LargeCalibreAmmo"
            + "|SmallRailgunAmmo|LargeRailgunAmmo|FlareBox;71|AntiPersonnelTurret_Mag;75;AntiPersonnelTurretMagazine"
            + "|FireworksBoxBlue;60|FireworksBoxGreen;61|FireworksBoxRed;62|FireworksBoxYellow;63|FireworksBoxPink;64"
            + "|FireworksBoxRainbow;65|Missile200mmHoming;101|Torpedo;200|Torpedo_Seeking|Torpedo_Heavy|Torpedo_Piercing";

        // From the same Blueprints.sbc pass (Stone normalized from its per-1000 blueprint); "Ore/" and "Ingot/" are
        // implied, as is an output named after its ore. Ice and Organic have no outputs, baked so they stay known: never
        // scored, never sent to yield learning. Entry: <ore>[;[<output>:]<ratio>[,<output>:<ratio>...]]
        const string BakedYields =
            "Iron;0.7|Nickel;0.4|Cobalt;0.3|Silicon;0.7|Magnesium;0.007|Silver;0.1|Gold;0.01|Platinum;0.005|Uranium;0.01"
            + "|Scrap;Iron:0.8|Stone;0.014,Iron:0.03,Nickel:0.0024,Silicon:0.004|Ice|Organic";

        readonly Dictionary<string, string> blueprintOf = new Dictionary<string, string>();
        readonly Dictionary<string, string> itemOf = new Dictionary<string, string>();
        readonly Dictionary<string, List<OreYield>> yields = new Dictionary<string, List<OreYield>>();
        readonly Dictionary<string, double> madePerUnit = new Dictionary<string, double>();
        readonly Dictionary<string, string> learnedRecipes = new Dictionary<string, string>();
        readonly Dictionary<string, List<OreYield>> learnedYields = new Dictionary<string, List<OreYield>>();
        readonly List<string> keyScratch = new List<string>();
        bool dirty;

        public ProductionFacts()
        {
            ClearLearned();
        }

        public bool TryBlueprint(string itemKey, out string blueprint) =>
            blueprintOf.Get(itemKey, out blueprint);

        // A failed probe is not cached: the candidate may validate later against a different assembler.
        public bool TryResolveBlueprint(string itemKey, Func<string, bool> canUse, out string blueprint)
        {
            if (blueprintOf.Get(itemKey, out blueprint)) return true;
            var slash = itemKey.IndexOf('/');
            var subtype = slash >= 0 ? itemKey.Cut(slash + 1) : itemKey;
            return Probe(itemKey, subtype, canUse, out blueprint)
                || Probe(itemKey, subtype + "Component", canUse, out blueprint);
        }

        // A convention blueprint always makes a Component and no vanilla item subtype ends in "Component", so the strip
        // is unambiguous. An unknown modded blueprint lands on a phantom key, harmless since no quota references it.
        public string ItemOf(string blueprint)
        {
            string itemKey;
            if (itemOf.Get(blueprint, out itemKey)) return itemKey;
            var name = blueprint.Length > 9 && blueprint.Ends("Component")
                ? blueprint.Cut(0, blueprint.Length - 9) : blueprint;
            return "Component/" + name;
        }

        public bool TryYields(string oreKey, out List<OreYield> outputs) =>
            yields.Get(oreKey, out outputs);

        // Items one queued unit makes. A PB can't read it, so a blueprint making several carries it in its recipe.
        public double MadeBy(string itemKey)
        {
            double n;
            return madePerUnit.Get(itemKey, out n) ? n : 1;
        }

        public bool IsBlueprintKnown(string blueprint) => itemOf.ContainsKey(blueprint);

        public void Learn(string itemKey, string blueprint)
        {
            string current;
            if (learnedRecipes.Get(itemKey, out current) && current == blueprint) return;
            ForgetReverse(itemKey);
            Remember(itemKey, blueprint);
            learnedRecipes[itemKey] = blueprint;
            dirty = true;
        }

        // Takes ownership of the list; the caller hands over a freshly built one.
        public void LearnYield(string oreKey, List<OreYield> outputs)
        {
            List<OreYield> current;
            if (learnedYields.Get(oreKey, out current) && Same(current, outputs)) return;
            yields[oreKey] = outputs;
            learnedYields[oreKey] = outputs;
            dirty = true;
        }

        public bool LoadRecipe(string itemKey, string blueprint)
        {
            if (!ValidKey(itemKey) || string.IsNullOrWhiteSpace(blueprint)) return false;
            blueprint = blueprint.Trim();
            var parts = blueprint.Split(':');
            var made = 1.0;
            if (blueprint.IndexOf('/') >= 0 || parts[0] == "" || parts.Length > 2
                || parts.Length > 1 && (!double.TryParse(parts[1], out made) || !(made > 0))) return false;
            ForgetReverse(itemKey);
            Remember(itemKey, parts[0]);
            madePerUnit[itemKey] = made;
            learnedRecipes[itemKey] = blueprint;
            return true;
        }

        public bool LoadYield(string oreKey, string value)
        {
            if (!ValidKey(oreKey) || value == null) return false;
            var parsed = new List<OreYield>();
            foreach (var part in value.Split(','))
            {
                var colon = part.LastIndexOf(':');
                double ratio;
                var output = colon > 0 ? part.Cut(0, colon).Trim() : null;
                if (!ValidKey(output) || colon == part.Length - 1
                    || !double.TryParse(part.Cut(colon + 1).Trim(), out ratio) || ratio <= 0.0)
                    return false;
                foreach (var seen in parsed)
                    if (seen.Output == output) return false;
                parsed.Push(new OreYield { Output = output, Ratio = ratio });
            }
            if (parsed.Count == 0) return false;
            yields[oreKey] = parsed;
            learnedYields[oreKey] = parsed;
            return true;
        }

        public void ClearLearned()
        {
            blueprintOf.Empty();
            itemOf.Empty();
            madePerUnit.Empty();
            // Learning watches only the Main, which can't make these. Loaded before the learned recipes are emptied, so
            // it never reaches Custom Data.
            LoadRecipe("Ore/CaisiriumCrystals", "CaisiriumRawCrystal:10");
            yields.Empty();
            learnedRecipes.Empty();
            learnedYields.Empty();
            dirty = false;
            string type = null, item = null;
            var number = 0.0;
            foreach (var entry in BakedBlueprints.Split('|'))
            {
                var parts = entry.Split(';');
                var name = parts[0];
                var slash = name.IndexOf('/');
                if (slash > 0)
                {
                    type = name.Cut(0, slash + 1);
                    item = type[0] == 'P' ? "Item" : "";
                    name = name.Cut(slash + 1);
                }
                number = parts.Length > 1 ? double.Parse(parts[1]) : number + 10;
                Remember(type + name + item, "Position" + number.ToString("0000") + "_" + (parts.Length > 2 ? parts[2] : name));
            }

            foreach (var entry in BakedYields.Split('|'))
            {
                var parts = entry.Split(';');
                var outputs = new List<OreYield>();
                if (parts.Length > 1)
                    foreach (var output in parts[1].Split(','))
                    {
                        var colon = output.IndexOf(':');
                        outputs.Push(new OreYield
                            { Output = "Ingot/" + (colon < 0 ? parts[0] : output.Cut(0, colon)), Ratio = double.Parse(output.Cut(colon + 1)) });
                    }
                yields["Ore/" + parts[0]] = outputs;
            }
        }

        public void RecipeEntries(List<KeyValuePair<string, string>> into)
        {
            into.Empty();
            Keys(learnedRecipes.Keys);
            foreach (var key in keyScratch) into.Push(new KeyValuePair<string, string>(key, learnedRecipes[key]));
        }

        public void YieldEntries(List<KeyValuePair<string, string>> into)
        {
            into.Empty();
            Keys(learnedYields.Keys);
            foreach (var key in keyScratch) into.Push(new KeyValuePair<string, string>(key, Format(learnedYields[key])));
        }

        public bool TakeDirty()
        {
            var was = dirty;
            dirty = false;
            return was;
        }

        public void Remember(string itemKey, string blueprint)
        {
            blueprintOf[itemKey] = blueprint;
            itemOf[blueprint] = itemKey;
        }

        void ForgetReverse(string itemKey)
        {
            string old, mapped;
            if (blueprintOf.Get(itemKey, out old)
                && itemOf.Get(old, out mapped) && mapped == itemKey) itemOf.Remove(old);
        }

        void Keys(IEnumerable<string> keys)
        {
            keyScratch.Empty();
            foreach (var key in keys) keyScratch.Push(key);
            keyScratch.SortOrdinal();
        }

        static string Format(List<OreYield> outputs)
        {
            var text = new System.Text.StringBuilder();
            foreach (var output in outputs)
            {
                if (text.Length > 0) text.Put(',');
                text.Put(output.Output).Put(':').Put(output.Ratio.ToString("R"));
            }
            return text.ToString();
        }

        static bool Same(List<OreYield> a, List<OreYield> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
                if (a[i].Output != b[i].Output || a[i].Ratio != b[i].Ratio) return false;
            return true;
        }

        static bool ValidKey(string key) => key != null && key.IndexOf('/') > 0;

        bool Probe(string itemKey, string candidate, Func<string, bool> canUse, out string blueprint)
        {
            blueprint = null;
            if (canUse == null || !canUse(candidate)) return false;
            Remember(itemKey, candidate);
            blueprint = candidate;
            return true;
        }
    }
}
