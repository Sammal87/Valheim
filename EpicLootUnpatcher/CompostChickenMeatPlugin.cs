using BepInEx;
using Jotunn.Configs;
using Jotunn.Entities;

namespace CompostChickenMeat
{
	[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
	[BepInDependency("com.jotunn.jotunn", BepInDependency.DependencyFlags.HardDependency)]
	[BepInDependency("Raelaziel.OdinArchitect", BepInDependency.DependencyFlags.HardDependency)]
	public sealed class CompostChickenMeatPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.gabyl.valheim.compostchicken";
		public const string PluginName = "Compost Chicken Meat";
		public const string PluginVersion = "1.0.0";

		private const string CompostStation = "rae_compost";
		private const string InputItem = "ChickenMeat";
		private const string OutputItem = "FishingBait";

		private void Awake()
		{
			bool added = Jotunn.Managers.ItemManager.Instance.AddItemConversion(new CustomItemConversion(new SmelterConversionConfig
			{
				Station = CompostStation,
				FromItem = InputItem,
				ToItem = OutputItem
			}));

			if (added)
			{
				Logger.LogInfo($"{CompostStation} accepts {InputItem} -> {OutputItem}.");
			}
			else
			{
				Logger.LogWarning($"Failed to register {InputItem} on {CompostStation}.");
			}
		}
	}
}
