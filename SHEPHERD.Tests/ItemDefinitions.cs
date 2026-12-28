using System;
using System.Reflection;
using Sandbox.Definitions;
using VRage.Game;
using VRage.Game.ModAPI.Ingame;
using VRage.ObjectBuilders;

namespace SHEPHERD.Tests
{
    // Gives GetItemInfo() an answer offline: it reads the game's definition manager, which only a loaded world fills.
    static class ItemDefinitions
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly object gate = new object();

        // Without it MyDefinitionId.Parse refuses every blueprint id, so no assembler could use any.
        public static void RegisterBlueprintType()
        {
            lock (gate)
            {
                MyObjectBuilderType known;
                if (!MyObjectBuilderType.TryParse("MyObjectBuilder_BlueprintDefinition", out known))
                    MyObjectBuilderType.RegisterFromAssembly(typeof(MyObjectBuilder_BlueprintDefinition).Assembly);
            }
        }

        public static void Register(params MyItemType[] types)
        {
            lock (gate)
            {
                if (MyDefinitionManagerBase.Static == null)
                    MyDefinitionManagerBase.Static = (MyDefinitionManager)Activator.CreateInstance(typeof(MyDefinitionManager), true);
                object set = MyDefinitionManagerBase.Static.Definitions;
                var byId = set.GetType().GetField("m_definitionsById", Any).GetValue(set);
                foreach (var type in types)
                {
                    MyDefinitionId id = type;
                    byId.GetType().GetProperty("Item").SetValue(byId, new MyPhysicalItemDefinition { Id = id, Volume = 0.001f }, new object[] { id });
                }
            }
        }
    }
}
