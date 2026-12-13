using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CompanionHornMod
{
	[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
	[BepInDependency("com.gabyl.valheim.companionfollower", BepInDependency.DependencyFlags.SoftDependency)]
	public sealed class CompanionHornPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.gabyl.valheim.companionhorn";
		public const string PluginName = "Companion Horn";
		public const string PluginVersion = "1.0.18";

		internal static ManualLogSource ModLogger { get; private set; }
		internal static CompanionHornPlugin Instance { get; private set; }
		private Harmony harmony;

		private void Awake()
		{
			Instance = this;
			ModLogger = Logger;
			harmony = new Harmony(PluginGuid);

			try
			{
				TryPatchPostfix(typeof(ObjectDB), "Awake", nameof(HornPatches.OnObjectDbAwakePostfix));
				TryPatchPostfix(typeof(ObjectDB), "CopyOtherDB", nameof(HornPatches.OnObjectDbCopyPostfix));
				TryPatchPostfix(typeof(ZNetScene), "Awake", nameof(HornPatches.OnZNetSceneAwakePostfix));
				TryPatchPostfix(typeof(Player), "FixedUpdate", nameof(HornPatches.OnPlayerFixedUpdatePostfix));
				TryPatchPostfix(typeof(InventoryGui), "Hide", nameof(HornPatches.OnInventoryGuiHidePostfix));
				TryPatchMethod(
					AccessTools.Method(typeof(Container), "IsOwner"),
					"Container.IsOwner",
					prefix: nameof(HornPatches.OnContainerIsOwnerPrefix));
				TryPatchMethod(
					AccessTools.Method(typeof(Container), "SetInUse"),
					"Container.SetInUse",
					prefix: nameof(HornPatches.OnContainerSetInUsePrefix));
				TryPatchMethod(
					AccessTools.Method(typeof(Container), "Awake"),
					"Container.Awake",
					prefix: nameof(HornPatches.OnContainerAwakePrefix));
				TryPatchMethod(
					AccessTools.Method(typeof(Container), "StackAll"),
					"Container.StackAll",
					prefix: nameof(HornPatches.OnContainerStackAllPrefix));

				var humanoidStartAttack = AccessTools.FirstMethod(
					typeof(Humanoid),
					m => m.Name == "StartAttack" && m.GetParameters().Length >= 2);
				TryPatchMethod(
					humanoidStartAttack,
					"Humanoid.StartAttack",
					prefix: nameof(HornPatches.OnHumanoidStartAttackPrefix));

				var characterDamage = AccessTools.FirstMethod(
					typeof(Character),
					m => m.Name == "Damage" && m.GetParameters().Length == 1);
				TryPatchMethod(
					characterDamage,
					"Character.Damage",
					prefix: nameof(HornPatches.OnCharacterDamagePrefix),
					postfix: nameof(HornPatches.OnCharacterDamagePostfix));

				Logger.LogInfo($"{PluginName} v{PluginVersion} loaded.");
			}
			catch (Exception exception)
			{
				Logger.LogError($"Failed to initialize {PluginName}: {exception}");
			}
		}

		private void TryPatchPostfix(Type targetType, string methodName, string postfixName)
		{
			var method = AccessTools.Method(targetType, methodName);
			TryPatchMethod(method, $"{targetType.Name}.{methodName}", postfix: postfixName);
		}

		private void TryPatchMethod(
			System.Reflection.MethodInfo targetMethod,
			string label,
			string prefix = null,
			string postfix = null)
		{
			if (targetMethod == null)
			{
				Logger.LogWarning($"Target method not found for patch: {label}");
				return;
			}

			var prefixMethod = prefix != null
				? new HarmonyMethod(AccessTools.Method(typeof(HornPatches), prefix))
				: null;
			var postfixMethod = postfix != null
				? new HarmonyMethod(AccessTools.Method(typeof(HornPatches), postfix))
				: null;

			var patched = harmony.Patch(targetMethod, prefix: prefixMethod, postfix: postfixMethod);
			if (patched == null)
			{
				Logger.LogWarning($"Harmony patch returned null for: {label}");
			}
			else
			{
				Logger.LogInfo($"Patched {label} ({targetMethod}).");
			}
		}

		private void OnDestroy()
		{
			if (harmony != null)
			{
				harmony.UnpatchSelf();
				harmony = null;
			}

			ModLogger = null;
			Instance = null;
		}
	}

	internal enum CompanionBehaviorMode
	{
		Aggressive = 0,
		Defensive = 1,
		Scout = 2,
		Heel = 3,
		Eat = 4
	}

	internal sealed class ActiveFoodBuffState
	{
		public float RemainingSeconds;
		public float BonusMaxHealth;
		public float SpeedMultiplier;
		public float BonusFrostDamage;
	}

	internal static class HornPatches
	{
		private const string HornPrefabName = "CompanionHorn";
		private const string HornRecipeName = "Recipe_CompanionHorn";
		private const string HornNameToken = "$item_companion_horn";
		private const string HornDisplayName = "Kísérő kürt";
		private const string WorkbenchPrefabName = "piece_workbench";

		private static readonly string[] HornSourcePrefabNames =
		{
			"TankardAnniversary",
			"Tankard",
			"Tankard_dvergr"
		};

		private const string CustomDataFoodPrefabKey = "CompanionHorn_FoodPrefab";
		private const string CustomDataFoodCountKey = "CompanionHorn_FoodCount";
		private const string CustomDataFoodHpKey = "CompanionHorn_FoodHp";
		private const string CustomDataFoodStaminaKey = "CompanionHorn_FoodStamina";
		private const string CustomDataFoodEitrKey = "CompanionHorn_FoodEitr";

		private const int MaxHornFoodCapacity = 20;

		private const float BuffDurationSeconds = 600f;
		private const float BehaviorTickSeconds = 0.5f;
		private const float ModeApplyDelaySeconds = 3f;
		private const float HeelTeleportDelaySeconds = 15f;
		private const float HeelArriveDistanceMeters = 2.5f;
		private const float EmptyFoodMessageCooldownSeconds = 15f;

		private const float ScoutScanRadiusMeters = 20f;
		private const float ScoutEvadeDistanceMeters = 6.5f;
		private const float ScoutEnemyMemorySeconds = 60f;
		private const float StrongEnemyHealthThreshold = 250f;

		private static readonly CompanionBehaviorMode[] ModeOrder =
		{
			CompanionBehaviorMode.Aggressive,
			CompanionBehaviorMode.Defensive,
			CompanionBehaviorMode.Scout,
			CompanionBehaviorMode.Heel,
			CompanionBehaviorMode.Eat
		};

		private static readonly Dictionary<int, CompanionBehaviorMode> CreatureModes = new Dictionary<int, CompanionBehaviorMode>();
		private static readonly Dictionary<int, CompanionBehaviorMode> PendingModes = new Dictionary<int, CompanionBehaviorMode>();
		private static readonly Dictionary<int, float> PendingModeReadyTimes = new Dictionary<int, float>();
		private static readonly Dictionary<int, CompanionBehaviorMode> ModesBeforeContainerEat = new Dictionary<int, CompanionBehaviorMode>();
		private static bool containerForcesEat;
		private static readonly Dictionary<int, float> HeelOutOfRangeSince = new Dictionary<int, float>();
		private static readonly Dictionary<int, ActiveFoodBuffState> ActiveBuffs = new Dictionary<int, ActiveFoodBuffState>();
		private static readonly Dictionary<int, float> BaseMaxHealths = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> BaseRunSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> BaseWalkSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> LastEatAttemptTimes = new Dictionary<int, float>();

		private static readonly Dictionary<int, Dictionary<int, float>> ScoutSeenEnemies = new Dictionary<int, Dictionary<int, float>>();
		private static readonly Dictionary<int, int> ScoutAuthorizedTargetIds = new Dictionary<int, int>();

		private static GameObject clonedHornPrefab;
		private static Recipe clonedHornRecipe;
		private static bool loggedHornReady;
		private static bool loggedMissingSource;
		private static bool localizationHooked;
		private static float behaviorElapsed;

		private static ItemDrop.ItemData activeHornItem;
		private static Container hornContainer;
		private static bool containerSyncing;
		private static bool primaryAttackLatched;
		private static bool secondaryAttackLatched;

		private static int lastLoggedTamedCount = -1;
		private static int lastLoggedFollowingCount = -1;

		private static string lastTopLeftMessage = string.Empty;
		private static float lastTopLeftMessageTime = -999f;
		private static float lastEmptyHornMessageTime = -999f;

		private static void LogDebug(string message)
		{
			CompanionHornPlugin.ModLogger?.LogInfo($"[CompanionHorn] {message}");
		}

		private static void SendNonRepetitiveMessage(Player player, string message, float minRepeatIntervalSeconds = 4f)
		{
			if (player == null || string.IsNullOrWhiteSpace(message))
			{
				return;
			}

			float now = Time.time;
			if (string.Equals(lastTopLeftMessage, message, StringComparison.Ordinal) &&
				now - lastTopLeftMessageTime < minRepeatIntervalSeconds)
			{
				return;
			}

			lastTopLeftMessage = message;
			lastTopLeftMessageTime = now;
			player.Message(MessageHud.MessageType.TopLeft, message);
		}

		internal static void OnObjectDbAwakePostfix(ObjectDB __instance)
		{
			EnsureHornRegisteredInObjectDb(__instance);
		}

		internal static void OnObjectDbCopyPostfix(ObjectDB __instance)
		{
			EnsureHornRegisteredInObjectDb(__instance);
		}

		internal static void OnZNetSceneAwakePostfix(ZNetScene __instance)
		{
			if (__instance == null)
			{
				return;
			}

			EnsureHornPrefabBuilt();
			RegisterHornInZNetScene(__instance);

			if (ObjectDB.instance != null)
			{
				EnsureHornRegisteredInObjectDb(ObjectDB.instance);
			}
		}

		private static void EnsureHornPrefabBuilt()
		{
			if (clonedHornPrefab != null)
			{
				return;
			}

			if (ObjectDB.instance == null)
			{
				return;
			}

			GameObject sourcePrefab = FindHornSourcePrefab();
			if (sourcePrefab == null)
			{
				if (!loggedMissingSource)
				{
					loggedMissingSource = true;
					CompanionHornPlugin.ModLogger?.LogWarning(
						"[CompanionHorn] Source item prefab missing. Tried TankardAnniversary, Tankard, Tankard_dvergr.");
				}

				return;
			}

			bool wasActive = sourcePrefab.activeSelf;
			if (wasActive)
			{
				sourcePrefab.SetActive(false);
			}

			bool previousForceDisable = ZNetView.m_forceDisableInit;
			ZNetView.m_forceDisableInit = true;
			GameObject instance;
			try
			{
				instance = UnityEngine.Object.Instantiate(sourcePrefab);
			}
			finally
			{
				ZNetView.m_forceDisableInit = previousForceDisable;
				if (wasActive)
				{
					sourcePrefab.SetActive(true);
				}
			}

			if (instance == null)
			{
				return;
			}

			instance.SetActive(false);
			instance.name = HornPrefabName;
			UnityEngine.Object.DontDestroyOnLoad(instance);

			var extraBehaviours = instance.GetComponents<MonoBehaviour>();
			for (int i = 0; i < extraBehaviours.Length; i++)
			{
				MonoBehaviour mb = extraBehaviours[i];
				if (mb == null || mb is ItemDrop || mb is ZNetView)
				{
					continue;
				}

				UnityEngine.Object.DestroyImmediate(mb);
			}

			ItemDrop itemDrop = instance.GetComponent<ItemDrop>();
			if (itemDrop == null || itemDrop.m_itemData == null || itemDrop.m_itemData.m_shared == null)
			{
				UnityEngine.Object.Destroy(instance);
				return;
			}

			ItemDrop.ItemData.SharedData shared = ShallowCopy(itemDrop.m_itemData.m_shared);
			shared.m_attack = ShallowCopy(shared.m_attack);
			shared.m_secondaryAttack = ShallowCopy(shared.m_secondaryAttack);
			itemDrop.m_itemData.m_shared = shared;
			itemDrop.m_itemData.m_dropPrefab = instance;
			itemDrop.m_itemData.m_stack = 1;
			itemDrop.m_itemData.m_quality = 1;

			shared.m_name = HornNameToken;
			shared.m_description = "Támadás: egy módváltás. Nagy támadás: ételláda. Munkapad: 1 bronz + 1 szarvasbőr.";
			shared.m_dlc = string.Empty;
			shared.m_questItem = false;
			shared.m_isDrink = false;
			shared.m_ammoType = string.Empty;
			shared.m_maxStackSize = 1;
			shared.m_maxQuality = 1;
			shared.m_food = 0f;
			shared.m_foodStamina = 0f;
			shared.m_foodEitr = 0f;
			shared.m_blockPower = 0f;
			shared.m_deflectionForce = 0f;
			shared.m_timedBlockBonus = 1f;

			if (!IsAttackItemType(shared.m_itemType))
			{
				shared.m_itemType = ItemDrop.ItemData.ItemType.OneHandedWeapon;
				shared.m_animationState = ItemDrop.ItemData.AnimationState.OneHanded;
			}

			if (shared.m_attack != null)
			{
				shared.m_attack.m_attackStamina = 0f;
				shared.m_attack.m_attackEitr = 0f;
				shared.m_attack.m_attackRange = 0f;
			}

			clonedHornPrefab = instance;
			CompanionHornPlugin.ModLogger?.LogInfo($"[CompanionHorn] Built prefab from {sourcePrefab.name}.");
		}

		private static void EnsureHornRegisteredInObjectDb(ObjectDB objectDb)
		{
			if (objectDb == null)
			{
				return;
			}

			EnsureHornPrefabBuilt();
			RegisterHornLocalization();
			if (clonedHornPrefab == null)
			{
				return;
			}

			ItemDrop hornItemDrop = clonedHornPrefab.GetComponent<ItemDrop>();
			if (hornItemDrop == null || hornItemDrop.m_itemData == null || hornItemDrop.m_itemData.m_shared == null)
			{
				return;
			}

			if (!objectDb.m_items.Contains(clonedHornPrefab))
			{
				objectDb.m_items.Add(clonedHornPrefab);
			}

			int prefabHash = HornPrefabName.GetStableHashCode();
			Dictionary<int, GameObject> itemByHash = Traverse.Create(objectDb)
				.Field("m_itemByHash")
				.GetValue<Dictionary<int, GameObject>>();
			Dictionary<ItemDrop.ItemData.SharedData, GameObject> itemByData = Traverse.Create(objectDb)
				.Field("m_itemByData")
				.GetValue<Dictionary<ItemDrop.ItemData.SharedData, GameObject>>();
			if (itemByHash != null)
			{
				itemByHash[prefabHash] = clonedHornPrefab;
			}

			if (itemByData != null)
			{
				itemByData[hornItemDrop.m_itemData.m_shared] = clonedHornPrefab;
			}

			if (ZNetScene.instance != null)
			{
				RegisterHornInZNetScene(ZNetScene.instance);
			}

			if (clonedHornRecipe == null)
			{
				GameObject bronzePrefab = objectDb.GetItemPrefab("Bronze");
				GameObject deerHidePrefab = objectDb.GetItemPrefab("DeerHide");
				ItemDrop bronzeItem = bronzePrefab != null ? bronzePrefab.GetComponent<ItemDrop>() : null;
				ItemDrop deerHideItem = deerHidePrefab != null ? deerHidePrefab.GetComponent<ItemDrop>() : null;
				if (bronzeItem == null || deerHideItem == null)
				{
					CompanionHornPlugin.ModLogger?.LogWarning(
						$"[CompanionHorn] Recipe waiting for materials. Bronze={(bronzeItem != null)} DeerHide={(deerHideItem != null)}.");
				}
				else
				{
					Recipe recipe = ScriptableObject.CreateInstance<Recipe>();
					recipe.name = HornRecipeName;
					UnityEngine.Object.DontDestroyOnLoad(recipe);
					recipe.m_item = hornItemDrop;
					recipe.m_amount = 1;
					recipe.m_enabled = true;
					recipe.m_minStationLevel = 1;
					recipe.m_resources = new[]
					{
						new Piece.Requirement
						{
							m_resItem = bronzeItem,
							m_amount = 1,
							m_amountPerLevel = 0,
							m_recover = true
						},
						new Piece.Requirement
						{
							m_resItem = deerHideItem,
							m_amount = 1,
							m_amountPerLevel = 0,
							m_recover = true
						}
					};
					clonedHornRecipe = recipe;
				}
			}

			if (clonedHornRecipe == null)
			{
				return;
			}

			clonedHornRecipe.m_item = hornItemDrop;
			clonedHornRecipe.m_enabled = true;
			CraftingStation workbench = FindWorkbenchStation();
			if (workbench != null)
			{
				clonedHornRecipe.m_craftingStation = workbench;
				clonedHornRecipe.m_repairStation = workbench;
			}

			if (!objectDb.m_recipes.Contains(clonedHornRecipe))
			{
				objectDb.m_recipes.Add(clonedHornRecipe);
			}

			RefreshLocalPlayerRecipes();

			bool lookupReady = objectDb.GetItemPrefab(HornPrefabName) != null;
			if (!loggedHornReady && lookupReady && clonedHornRecipe.m_craftingStation != null)
			{
				loggedHornReady = true;
				CompanionHornPlugin.ModLogger?.LogInfo(
					$"[CompanionHorn] Recipe registered. Station={clonedHornRecipe.m_craftingStation.m_name}. Cost=1 Bronze + 1 DeerHide.");
			}
			else if (!loggedHornReady && lookupReady && ZNetScene.instance != null && clonedHornRecipe.m_craftingStation == null)
			{
				loggedHornReady = true;
				CompanionHornPlugin.ModLogger?.LogWarning(
					"[CompanionHorn] Recipe registered without workbench. It only shows at stations that list basic recipes.");
			}
		}

		private static GameObject FindHornSourcePrefab()
		{
			for (int i = 0; i < HornSourcePrefabNames.Length; i++)
			{
				string prefabName = HornSourcePrefabNames[i];
				GameObject found = null;
				if (ZNetScene.instance != null)
				{
					found = ZNetScene.instance.GetPrefab(prefabName);
				}

				if (found == null && ObjectDB.instance != null)
				{
					found = ObjectDB.instance.GetItemPrefab(prefabName);
				}

				if (found == null)
				{
					GameObject[] allObjects = Resources.FindObjectsOfTypeAll<GameObject>();
					for (int j = 0; j < allObjects.Length; j++)
					{
						GameObject candidate = allObjects[j];
						if (candidate != null && string.Equals(candidate.name, prefabName, StringComparison.Ordinal))
						{
							found = candidate;
							break;
						}
					}
				}

				if (found != null)
				{
					return found;
				}
			}

			return null;
		}

		private static void RegisterHornInZNetScene(ZNetScene scene)
		{
			if (scene == null || clonedHornPrefab == null)
			{
				return;
			}

			if (!scene.m_prefabs.Contains(clonedHornPrefab))
			{
				scene.m_prefabs.Add(clonedHornPrefab);
			}

			Dictionary<int, GameObject> namedPrefabs = Traverse.Create(scene)
				.Field("m_namedPrefabs")
				.GetValue<Dictionary<int, GameObject>>();
			if (namedPrefabs == null)
			{
				return;
			}

			namedPrefabs[HornPrefabName.GetStableHashCode()] = clonedHornPrefab;
		}

		private static CraftingStation FindWorkbenchStation()
		{
			GameObject workbenchPrefab = null;
			if (ZNetScene.instance != null)
			{
				workbenchPrefab = ZNetScene.instance.GetPrefab(WorkbenchPrefabName);
			}

			if (workbenchPrefab == null)
			{
				ZNetScene[] scenes = Resources.FindObjectsOfTypeAll<ZNetScene>();
				for (int i = 0; i < scenes.Length && workbenchPrefab == null; i++)
				{
					ZNetScene scene = scenes[i];
					if (scene == null || scene.m_prefabs == null)
					{
						continue;
					}

					for (int j = 0; j < scene.m_prefabs.Count; j++)
					{
						GameObject prefab = scene.m_prefabs[j];
						if (prefab != null && prefab.name == WorkbenchPrefabName)
						{
							workbenchPrefab = prefab;
							break;
						}
					}
				}
			}

			if (workbenchPrefab == null)
			{
				return null;
			}

			CraftingStation station = workbenchPrefab.GetComponent<CraftingStation>();
			if (station == null)
			{
				station = workbenchPrefab.GetComponentInChildren<CraftingStation>(true);
			}

			return station;
		}

		private static void RegisterHornLocalization()
		{
			Type localizationType = AccessTools.TypeByName("Localization");
			if (localizationType == null)
			{
				return;
			}

			// Read the field. The instance getter creates a new Localization, and its constructor calls SetupLanguage.
			object localization = AccessTools.Field(localizationType, "m_instance")?.GetValue(null);
			if (localization == null)
			{
				return;
			}

			System.Reflection.MethodInfo addWord = AccessTools.Method(localizationType, "AddWord");
			addWord?.Invoke(localization, new object[] { "item_companion_horn", HornDisplayName });

			if (localizationHooked)
			{
				return;
			}

			System.Reflection.FieldInfo languageChange = AccessTools.Field(localizationType, "OnLanguageChange");
			if (languageChange == null)
			{
				return;
			}

			Action current = languageChange.GetValue(null) as Action;
			Action handler = RegisterHornLocalization;
			languageChange.SetValue(null, (Action)Delegate.Combine(current, handler));
			localizationHooked = true;
		}

		private static void RefreshLocalPlayerRecipes()
		{
			Player player = Player.m_localPlayer;
			if (player == null)
			{
				return;
			}

			System.Reflection.MethodInfo updateKnownRecipes = AccessTools.Method(typeof(Player), "UpdateKnownRecipesList");
			if (updateKnownRecipes == null)
			{
				return;
			}

			updateKnownRecipes.Invoke(player, null);
		}

		private static bool IsAttackItemType(ItemDrop.ItemData.ItemType itemType)
		{
			return itemType == ItemDrop.ItemData.ItemType.OneHandedWeapon ||
				itemType == ItemDrop.ItemData.ItemType.TwoHandedWeapon ||
				itemType == ItemDrop.ItemData.ItemType.TwoHandedWeaponLeft ||
				itemType == ItemDrop.ItemData.ItemType.Bow ||
				itemType == ItemDrop.ItemData.ItemType.Torch ||
				itemType == ItemDrop.ItemData.ItemType.Tool;
		}

		private static T ShallowCopy<T>(T source) where T : class
		{
			if (source == null)
			{
				return null;
			}

			System.Reflection.MethodInfo memberwiseClone = typeof(object).GetMethod(
				"MemberwiseClone",
				System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
			return (T)memberwiseClone.Invoke(source, null);
		}

		internal static bool OnHumanoidStartAttackPrefix(Humanoid __instance, object[] __args)
		{
			Player localPlayer = __instance as Player;
			if (localPlayer == null || localPlayer != Player.m_localPlayer)
			{
				return true;
			}

			ItemDrop.ItemData rightItem = GetPlayerRightItem(localPlayer);
			if (!IsCompanionHorn(rightItem))
			{
				return true;
			}

			bool secondaryAttack = ExtractSecondaryAttackFlag(__args);
			if (secondaryAttack)
			{
				ClearQueuedAttack(localPlayer, secondary: true);
				if (!secondaryAttackLatched)
				{
					secondaryAttackLatched = true;
					OpenHornContainer(localPlayer, rightItem);
				}

				return false;
			}

			ClearQueuedAttack(localPlayer, secondary: false);
			if (!primaryAttackLatched)
			{
				primaryAttackLatched = true;
				CycleBehaviorModeForFollowingTamedCreatures(localPlayer);
			}

			return false;
		}

		private static void ClearQueuedAttack(Player player, bool secondary)
		{
			if (player == null)
			{
				return;
			}

			Traverse traverse = Traverse.Create(player);
			if (secondary)
			{
				traverse.Field("m_queuedSecondAttackTimer").SetValue(0f);
				return;
			}

			traverse.Field("m_queuedAttackTimer").SetValue(0f);
		}

		private static void ReleaseAttackLatches(Player player)
		{
			if (player == null)
			{
				return;
			}

			Traverse traverse = Traverse.Create(player);
			bool primaryHeld = traverse.Field("m_attack").GetValue<bool>() || traverse.Field("m_attackHold").GetValue<bool>();
			bool secondaryHeld = traverse.Field("m_secondaryAttack").GetValue<bool>() || traverse.Field("m_secondaryAttackHold").GetValue<bool>();
			if (!primaryHeld)
			{
				primaryAttackLatched = false;
			}

			if (!secondaryHeld)
			{
				secondaryAttackLatched = false;
			}
		}

		private static bool ExtractSecondaryAttackFlag(object[] args)
		{
			if (args == null)
			{
				return false;
			}

			for (int i = 0; i < args.Length; i++)
			{
				if (args[i] is bool flag)
				{
					return flag;
				}
			}

			return false;
		}

		internal static bool OnContainerAwakePrefix(Container __instance)
		{
			return __instance == null || __instance.gameObject.name != "CompanionHornContainer";
		}

		internal static bool OnContainerStackAllPrefix(Container __instance)
		{
			if (__instance != hornContainer)
			{
				return true;
			}

			Inventory inventory = __instance.GetInventory();
			Player player = Player.m_localPlayer;
			if (inventory != null && player != null)
			{
				inventory.StackAll(player.GetInventory(), true);
			}

			return false;
		}

		internal static bool OnContainerIsOwnerPrefix(Container __instance, ref bool __result)
		{
			if (__instance != hornContainer)
			{
				return true;
			}

			__result = true;
			return false;
		}

		internal static bool OnContainerSetInUsePrefix(Container __instance, bool inUse)
		{
			if (__instance != hornContainer)
			{
				return true;
			}

			Traverse.Create(__instance).Field("m_inUse").SetValue(inUse);
			return false;
		}

		internal static void OnInventoryGuiHidePostfix()
		{
			if (activeHornItem != null && hornContainer != null)
			{
				SyncContainerToHorn(Player.m_localPlayer, hornContainer.GetInventory(), activeHornItem);
			}

			activeHornItem = null;
			RestoreModesAfterContainer();
		}

		private static void OpenHornContainer(Player player, ItemDrop.ItemData hornItem)
		{
			if (player == null || hornItem == null || InventoryGui.instance == null)
			{
				return;
			}

			Container container = EnsureHornContainer();
			activeHornItem = hornItem;
			LoadHornIntoContainer(hornItem, container.GetInventory());
			container.transform.position = player.transform.position;
			InventoryGui.instance.Show(container);
			ForceEatWhileContainerOpen(player);
		}

		private static Container EnsureHornContainer()
		{
			if (hornContainer != null)
			{
				return hornContainer;
			}

			GameObject containerObject = new GameObject("CompanionHornContainer");
			containerObject.SetActive(false);
			UnityEngine.Object.DontDestroyOnLoad(containerObject);

			hornContainer = containerObject.AddComponent<Container>();
			hornContainer.m_name = HornDisplayName;
			hornContainer.m_width = 5;
			hornContainer.m_height = 1;

			Inventory inventory = new Inventory(HornDisplayName, null, 5, 1);
			Traverse.Create(hornContainer).Field("m_inventory").SetValue(inventory);
			inventory.m_onChanged += OnHornContainerChanged;
			return hornContainer;
		}

		private static void OnHornContainerChanged()
		{
			if (containerSyncing || activeHornItem == null || hornContainer == null)
			{
				return;
			}

			SyncContainerToHorn(Player.m_localPlayer, hornContainer.GetInventory(), activeHornItem);
		}

		private static void LoadHornIntoContainer(ItemDrop.ItemData horn, Inventory inventory)
		{
			if (inventory == null)
			{
				return;
			}

			containerSyncing = true;
			try
			{
				inventory.RemoveAll();
				if (!TryGetHornFoodData(horn, out string prefabName, out int count, out _, out _, out _) || ObjectDB.instance == null)
				{
					return;
				}

				int remaining = Math.Min(count, MaxHornFoodCapacity);
				while (remaining > 0)
				{
					ItemDrop.ItemData added = inventory.AddItem(prefabName, remaining, 1, 0, 0L, string.Empty, false);
					if (added == null || added.m_stack <= 0)
					{
						break;
					}

					remaining -= added.m_stack;
				}
			}
			finally
			{
				containerSyncing = false;
			}
		}

		private static void SyncContainerToHorn(Player player, Inventory inventory, ItemDrop.ItemData horn)
		{
			if (containerSyncing || inventory == null || horn == null)
			{
				return;
			}

			containerSyncing = true;
			try
			{
				List<ItemDrop.ItemData> items = inventory.GetAllItems();
				if (items == null)
				{
					ClearHornFoodData(horn);
					return;
				}

				string keptPrefab = null;
				float keptHp = 0f;
				float keptStamina = 0f;
				float keptEitr = 0f;
				int keptCount = 0;
				List<ItemDrop.ItemData> snapshot = new List<ItemDrop.ItemData>(items);
				for (int i = 0; i < snapshot.Count; i++)
				{
					ItemDrop.ItemData item = snapshot[i];
					if (item == null || item.m_shared == null || item.m_stack <= 0)
					{
						continue;
					}

					string prefabName = item.m_dropPrefab != null ? item.m_dropPrefab.name : string.Empty;
					bool isFood = item.m_shared.m_food > 0f && !string.IsNullOrEmpty(prefabName);
					if (!isFood)
					{
						ReturnAmountToPlayer(player, inventory, item, item.m_stack);
						continue;
					}

					if (keptPrefab == null)
					{
						keptPrefab = prefabName;
						keptHp = item.m_shared.m_food;
						keptStamina = item.m_shared.m_foodStamina;
						keptEitr = item.m_shared.m_foodEitr;
					}

					if (!string.Equals(prefabName, keptPrefab, StringComparison.Ordinal))
					{
						ReturnAmountToPlayer(player, inventory, item, item.m_stack);
						continue;
					}

					int room = MaxHornFoodCapacity - keptCount;
					if (room <= 0)
					{
						ReturnAmountToPlayer(player, inventory, item, item.m_stack);
						continue;
					}

					if (item.m_stack > room)
					{
						ReturnAmountToPlayer(player, inventory, item, item.m_stack - room);
						keptCount += room;
					}
					else
					{
						keptCount += item.m_stack;
					}
				}

				if (keptCount <= 0 || string.IsNullOrEmpty(keptPrefab))
				{
					ClearHornFoodData(horn);
				}
				else
				{
					SetHornFoodData(horn, keptPrefab, keptCount, keptHp, keptStamina, keptEitr);
				}
			}
			finally
			{
				containerSyncing = false;
			}
		}

		private static void ReturnAmountToPlayer(Player player, Inventory containerInventory, ItemDrop.ItemData item, int amount)
		{
			if (containerInventory == null || item == null || amount <= 0)
			{
				return;
			}

			string prefabName = item.m_dropPrefab != null ? item.m_dropPrefab.name : string.Empty;
			int quality = item.m_quality;
			int variant = item.m_variant;
			long crafterId = item.m_crafterID;
			string crafterName = item.m_crafterName;
			bool cheated = item.m_cheated;
			containerInventory.RemoveItem(item, amount);

			if (player == null || string.IsNullOrEmpty(prefabName))
			{
				return;
			}

			ItemDrop.ItemData added = player.GetInventory().AddItem(prefabName, amount, quality, variant, crafterId, crafterName, cheated);
			if (added != null || ObjectDB.instance == null)
			{
				return;
			}

			GameObject prefab = ObjectDB.instance.GetItemPrefab(prefabName);
			if (prefab == null)
			{
				return;
			}

			GameObject dropped = UnityEngine.Object.Instantiate(prefab, player.transform.position + Vector3.up, Quaternion.identity);
			ItemDrop drop = dropped.GetComponent<ItemDrop>();
			if (drop != null && drop.m_itemData != null)
			{
				drop.m_itemData.m_stack = amount;
			}
		}

		private static bool IsCompanionHorn(ItemDrop.ItemData item)
		{
			if (item == null)
			{
				return false;
			}

			string name = item.m_dropPrefab != null
				? item.m_dropPrefab.name
				: (item.m_shared != null ? item.m_shared.m_name : string.Empty);

			return string.Equals(name, HornPrefabName, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(name, HornNameToken, StringComparison.OrdinalIgnoreCase);
		}

		private static ItemDrop.ItemData GetPlayerRightItem(Player player)
		{
			if (player == null)
			{
				return null;
			}

			Traverse traverse = Traverse.Create(player);
			if (traverse.Method("GetRightItem").MethodExists())
			{
				return traverse.Method("GetRightItem").GetValue<ItemDrop.ItemData>();
			}

			return null;
		}

		private static ItemDrop.ItemData FindHornWithFood(Player player)
		{
			if (player == null)
			{
				return null;
			}

			ItemDrop.ItemData rightItem = GetPlayerRightItem(player);
			if (IsCompanionHorn(rightItem) &&
				TryGetHornFoodData(rightItem, out _, out int count, out _, out _, out _) &&
				count > 0)
			{
				return rightItem;
			}

			Inventory inv = player.GetInventory();
			List<ItemDrop.ItemData> items = inv != null ? inv.GetAllItems() : null;
			if (items == null)
			{
				return null;
			}

			for (int i = 0; i < items.Count; i++)
			{
				ItemDrop.ItemData item = items[i];
				if (IsCompanionHorn(item) &&
					TryGetHornFoodData(item, out _, out int countInInv, out _, out _, out _) &&
					countInInv > 0)
				{
					return item;
				}
			}

			return null;
		}

		private static void CycleBehaviorModeForFollowingTamedCreatures(Player player)
		{
			List<Character> followers = GetFollowingTamedCreatures(player);
			if (followers.Count == 0)
			{
				SendNonRepetitiveMessage(player, "Nincs téged követő megszelídített élőlény", 6f);
				return;
			}

			float readyAt = Time.time + ModeApplyDelaySeconds;
			CompanionBehaviorMode nextMode = CompanionBehaviorMode.Aggressive;
			for (int i = 0; i < followers.Count; i++)
			{
				int id = followers[i].GetInstanceID();
				CompanionBehaviorMode current;
				if (containerForcesEat && ModesBeforeContainerEat.TryGetValue(id, out CompanionBehaviorMode savedMode))
				{
					current = PendingModes.TryGetValue(id, out CompanionBehaviorMode savedPending)
						? savedPending
						: savedMode;
				}
				else
				{
					current = PendingModes.TryGetValue(id, out CompanionBehaviorMode pending)
						? pending
						: (CreatureModes.TryGetValue(id, out CompanionBehaviorMode active)
							? active
							: CompanionBehaviorMode.Aggressive);
				}

				int nextIndex = (Array.IndexOf(ModeOrder, current) + 1) % ModeOrder.Length;
				nextMode = ModeOrder[nextIndex];
				PendingModes[id] = nextMode;
				PendingModeReadyTimes[id] = readyAt;
			}

			string modeLabel = GetModeHungarianName(nextMode);
			string summary = followers.Count > 1
				? $"Kürtszó: {modeLabel} ({followers.Count} állat, 3 mp múlva)"
				: $"Kürtszó: {modeLabel} (3 mp múlva)";

			SendNonRepetitiveMessage(player, summary, 0.4f);
		}

		private static void ApplyPendingModes(Player player)
		{
			if (PendingModeReadyTimes.Count == 0)
			{
				return;
			}

			float now = Time.time;
			List<int> readyIds = null;
			foreach (KeyValuePair<int, float> pair in PendingModeReadyTimes)
			{
				if (now < pair.Value)
				{
					continue;
				}

				if (readyIds == null)
				{
					readyIds = new List<int>();
				}

				readyIds.Add(pair.Key);
			}

			if (readyIds == null)
			{
				return;
			}

			CompanionBehaviorMode appliedMode = CompanionBehaviorMode.Aggressive;
			bool appliedAny = false;
			for (int i = 0; i < readyIds.Count; i++)
			{
				int id = readyIds[i];
				PendingModeReadyTimes.Remove(id);
				if (!PendingModes.TryGetValue(id, out CompanionBehaviorMode mode))
				{
					continue;
				}

				PendingModes.Remove(id);
				if (containerForcesEat)
				{
					ModesBeforeContainerEat[id] = mode;
					appliedMode = mode;
					appliedAny = true;
					continue;
				}

				CompanionBehaviorMode previous = CreatureModes.TryGetValue(id, out CompanionBehaviorMode existing)
					? existing
					: CompanionBehaviorMode.Aggressive;
				SetFollowerMode(id, mode, previous);
				appliedMode = mode;
				appliedAny = true;
			}

			if (appliedAny && player != null && !containerForcesEat)
			{
				SendNonRepetitiveMessage(player, $"Érvényes: {GetModeHungarianName(appliedMode)}", 1f);
			}
		}

		private static void ForceEatWhileContainerOpen(Player player)
		{
			if (containerForcesEat || player == null)
			{
				return;
			}

			containerForcesEat = true;
			ModesBeforeContainerEat.Clear();
			RememberAndForceEat(player);
			SendNonRepetitiveMessage(player, "Etetés, amíg a láda nyitva", 1f);
		}

		private static void RememberAndForceEat(Player player)
		{
			List<Character> followers = GetFollowingTamedCreatures(player);
			ItemDrop.ItemData hornWithFood = FindHornWithFood(player);
			for (int i = 0; i < followers.Count; i++)
			{
				int id = followers[i].GetInstanceID();
				if (!ModesBeforeContainerEat.ContainsKey(id))
				{
					ModesBeforeContainerEat[id] = CreatureModes.TryGetValue(id, out CompanionBehaviorMode current)
						? current
						: CompanionBehaviorMode.Aggressive;
				}

				if (!CreatureModes.TryGetValue(id, out CompanionBehaviorMode live) || live != CompanionBehaviorMode.Eat)
				{
					SetFollowerMode(id, CompanionBehaviorMode.Eat, ModesBeforeContainerEat[id]);
				}

				Character creature = followers[i];
				float distToPlayer = Vector3.Distance(creature.transform.position, player.transform.position);
				if (distToPlayer > HeelArriveDistanceMeters)
				{
					TeleportFollowerBesidePlayer(creature, player);
					SendNonRepetitiveMessage(player, $"{GetDisplayName(creature)} etetéshez teleportált", 1f);
				}

				if (hornWithFood != null && CreatureNeedsImmediateFeed(creature))
				{
					TryConsumeFoodFromHornForCreature(player, creature, hornWithFood);
				}
			}
		}

		private static void RestoreModesAfterContainer()
		{
			if (!containerForcesEat)
			{
				return;
			}

			containerForcesEat = false;
			CompanionBehaviorMode restored = CompanionBehaviorMode.Aggressive;
			bool any = false;
			foreach (KeyValuePair<int, CompanionBehaviorMode> pair in ModesBeforeContainerEat)
			{
				CompanionBehaviorMode previous = CreatureModes.TryGetValue(pair.Key, out CompanionBehaviorMode live)
					? live
					: CompanionBehaviorMode.Eat;
				SetFollowerMode(pair.Key, pair.Value, previous);
				restored = pair.Value;
				any = true;
			}

			ModesBeforeContainerEat.Clear();
			if (any)
			{
				SendNonRepetitiveMessage(Player.m_localPlayer, $"Vissza: {GetModeHungarianName(restored)}", 1f);
			}
		}

		private static void SetFollowerMode(int id, CompanionBehaviorMode mode, CompanionBehaviorMode previous)
		{
			CreatureModes[id] = mode;
			if (mode != CompanionBehaviorMode.Scout)
			{
				ScoutAuthorizedTargetIds.Remove(id);
			}

			if (mode != CompanionBehaviorMode.Heel || previous != CompanionBehaviorMode.Heel)
			{
				HeelOutOfRangeSince.Remove(id);
			}
		}

		private static string GetModeHungarianName(CompanionBehaviorMode mode)
		{
			switch (mode)
			{
				case CompanionBehaviorMode.Aggressive:
					return "Támadó";
				case CompanionBehaviorMode.Defensive:
					return "Védekező";
				case CompanionBehaviorMode.Scout:
					return "Felderítő";
				case CompanionBehaviorMode.Heel:
					return "Lábhoz";
				case CompanionBehaviorMode.Eat:
					return "Egyél";
				default:
					return mode.ToString();
			}
		}

		internal static void OnPlayerFixedUpdatePostfix(Player __instance)
		{
			if (__instance == null || __instance != Player.m_localPlayer)
			{
				return;
			}

			ReleaseAttackLatches(__instance);
			if (hornContainer != null && activeHornItem != null)
			{
				hornContainer.transform.position = __instance.transform.position;
			}

			ApplyPendingModes(__instance);
			if (containerForcesEat)
			{
				RememberAndForceEat(__instance);
			}

			behaviorElapsed += Time.fixedDeltaTime;
			if (behaviorElapsed < BehaviorTickSeconds)
			{
				return;
			}

			float delta = behaviorElapsed;
			behaviorElapsed = 0f;

			UpdateActiveBuffs(__instance, delta);
			ApplyModesAndEating(__instance, delta);
		}

		private static void UpdateActiveBuffs(Player player, float deltaSeconds)
		{
			if (ActiveBuffs.Count == 0)
			{
				return;
			}

			List<int> expiredIds = null;
			foreach (var pair in ActiveBuffs)
			{
				pair.Value.RemainingSeconds -= deltaSeconds;
				if (pair.Value.RemainingSeconds <= 0f)
				{
					if (expiredIds == null)
					{
						expiredIds = new List<int>();
					}
					expiredIds.Add(pair.Key);
				}
			}

			if (expiredIds == null)
			{
				return;
			}

			List<string> expiredNames = new List<string>();
			for (int i = 0; i < expiredIds.Count; i++)
			{
				int id = expiredIds[i];
				ActiveBuffs.Remove(id);
				string name = RestoreBaseStatsForInstanceId(id);
				if (!string.IsNullOrEmpty(name))
				{
					expiredNames.Add(name);
				}
			}

			if (expiredNames.Count > 0 && player != null)
			{
				string text = expiredNames.Count == 1
					? $"{expiredNames[0]} étel-buffja lejárt"
					: $"{expiredNames.Count} követő étel-buffja lejárt";
				SendNonRepetitiveMessage(player, text, 5f);
			}
		}

		private static void ApplyModesAndEating(Player player, float deltaSeconds)
		{
			List<Character> followers = GetFollowingTamedCreatures(player);
			if (followers.Count == 0)
			{
				return;
			}

			ItemDrop.ItemData hornWithFood = FindHornWithFood(player);
			bool anyEatModeWithoutFood = false;

			for (int i = 0; i < followers.Count; i++)
			{
				Character creature = followers[i];
				int id = creature.GetInstanceID();
				CompanionBehaviorMode mode = CreatureModes.TryGetValue(id, out CompanionBehaviorMode m)
					? m
					: CompanionBehaviorMode.Aggressive;

				MonsterAI ai = creature.GetComponent<MonsterAI>();
				ApplyModeBehavior(player, creature, ai, mode, deltaSeconds);

				if (mode == CompanionBehaviorMode.Eat)
				{
					if (hornWithFood != null)
					{
						TryConsumeFoodFromHornForCreature(player, creature, hornWithFood);
					}
					else
					{
						anyEatModeWithoutFood = true;
					}
				}
			}

			if (anyEatModeWithoutFood)
			{
				float now = Time.time;
				if (now - lastEmptyHornMessageTime >= EmptyFoodMessageCooldownSeconds)
				{
					lastEmptyHornMessageTime = now;
					SendNonRepetitiveMessage(player, "Kürt üres: nincs étel az 'Egyél' módhoz", EmptyFoodMessageCooldownSeconds);
				}
			}
		}

		private static void ApplyModeBehavior(
			Player player,
			Character creature,
			MonsterAI ai,
			CompanionBehaviorMode mode,
			float deltaSeconds)
		{
			if (ai == null)
			{
				return;
			}

			Traverse aiTraverse = Traverse.Create(ai);
			Vector3 playerPos = player.transform.position;
			float distToPlayer = Vector3.Distance(creature.transform.position, playerPos);

			switch (mode)
			{
				case CompanionBehaviorMode.Heel:
				case CompanionBehaviorMode.Eat:
					SetAiTargetCreature(ai, null);
					if (aiTraverse.Field("m_fleeing").FieldExists())
					{
						aiTraverse.Field("m_fleeing").SetValue(false);
					}

					if (mode == CompanionBehaviorMode.Eat
						&& containerForcesEat
						&& distToPlayer > HeelArriveDistanceMeters)
					{
						TeleportFollowerBesidePlayer(creature, player);
						SendNonRepetitiveMessage(player, $"{GetDisplayName(creature)} etetéshez teleportált", 1f);
						break;
					}

					if (mode == CompanionBehaviorMode.Heel && distToPlayer > HeelArriveDistanceMeters)
					{
						int heelId = creature.GetInstanceID();
						if (!HeelOutOfRangeSince.TryGetValue(heelId, out float outSince))
						{
							HeelOutOfRangeSince[heelId] = Time.time;
						}
						else if (Time.time - outSince >= HeelTeleportDelaySeconds)
						{
							TeleportFollowerBesidePlayer(creature, player);
							HeelOutOfRangeSince.Remove(heelId);
							SendNonRepetitiveMessage(player, $"{GetDisplayName(creature)} lábhoz teleportált", 1f);
							break;
						}
					}
					else if (mode == CompanionBehaviorMode.Heel)
					{
						HeelOutOfRangeSince.Remove(creature.GetInstanceID());
					}

					if (distToPlayer > HeelArriveDistanceMeters)
					{
						Vector3 heelPos = playerPos - player.transform.forward * 2.2f;
						MoveAiTowards(ai, deltaSeconds, heelPos, 0.7f, distToPlayer > 7f);
					}
					break;

				case CompanionBehaviorMode.Defensive:
					if (distToPlayer > 8f)
					{
						SetAiTargetCreature(ai, null);
						Vector3 guardPos = playerPos - player.transform.forward * 3.0f;
						MoveAiTowards(ai, deltaSeconds, guardPos, 0.6f, true);
					}
					break;

				case CompanionBehaviorMode.Scout:
					ProcessScoutMode(player, creature, ai, aiTraverse, deltaSeconds, playerPos, distToPlayer);
					break;

				case CompanionBehaviorMode.Aggressive:
				default:
					break;
			}
		}

		private static void ProcessScoutMode(
			Player player,
			Character scout,
			MonsterAI ai,
			Traverse aiTraverse,
			float deltaSeconds,
			Vector3 playerPos,
			float distToPlayer)
		{
			int scoutId = scout.GetInstanceID();
			float now = Time.time;

			ScanForStrongOrStarredEnemies(player, scout, scoutId, now);

			Character authorizedTarget = ResolveScoutAuthorizedTarget(scoutId);
			if (authorizedTarget != null)
			{
				SetAiTargetCreature(ai, authorizedTarget);
				return;
			}

			SetAiTargetCreature(ai, null);
			if (aiTraverse.Field("m_fleeing").FieldExists())
			{
				aiTraverse.Field("m_fleeing").SetValue(false);
			}

			Character nearestEnemy = FindNearestHostileCharacter(scout.transform.position, ScoutEvadeDistanceMeters);
			if (nearestEnemy != null)
			{
				Vector3 awayDir = scout.transform.position - nearestEnemy.transform.position;
				awayDir.y = 0f;
				if (awayDir.sqrMagnitude < 0.001f)
				{
					awayDir = scout.transform.position - playerPos;
					awayDir.y = 0f;
				}
				if (awayDir.sqrMagnitude < 0.001f)
				{
					awayDir = scout.transform.forward;
				}
				awayDir.Normalize();

				Vector3 evadePos = scout.transform.position + awayDir * 5.5f;
				if (Vector3.Distance(evadePos, playerPos) > ScoutScanRadiusMeters)
				{
					evadePos = playerPos + (evadePos - playerPos).normalized * ScoutScanRadiusMeters;
				}

				MoveAiTowards(ai, deltaSeconds, evadePos, 0.8f, true);
				return;
			}

			if (distToPlayer > 16f)
			{
				Vector3 scoutPos = playerPos + player.transform.forward * 10f;
				MoveAiTowards(ai, deltaSeconds, scoutPos, 0.5f, true);
			}
		}

		private static void ScanForStrongOrStarredEnemies(Player player, Character scout, int scoutId, float now)
		{
			if (!ScoutSeenEnemies.TryGetValue(scoutId, out Dictionary<int, float> seenMap))
			{
				seenMap = new Dictionary<int, float>();
				ScoutSeenEnemies[scoutId] = seenMap;
			}

			List<int> expiredEnemyIds = null;
			foreach (var kvp in seenMap)
			{
				if (now - kvp.Value >= ScoutEnemyMemorySeconds)
				{
					if (expiredEnemyIds == null)
					{
						expiredEnemyIds = new List<int>();
					}
					expiredEnemyIds.Add(kvp.Key);
				}
			}

			if (expiredEnemyIds != null)
			{
				for (int i = 0; i < expiredEnemyIds.Count; i++)
				{
					seenMap.Remove(expiredEnemyIds[i]);
				}
			}

			List<Character> all = Character.GetAllCharacters();
			if (all == null)
			{
				return;
			}

			Vector3 scoutPos = scout.transform.position;
			for (int i = 0; i < all.Count; i++)
			{
				Character candidate = all[i];
				if (candidate == null || candidate.IsDead() || candidate.IsPlayer())
				{
					continue;
				}

				if (!IsHostileToFollower(candidate))
				{
					continue;
				}

				if (!IsStarredOrStrongEnemy(candidate))
				{
					continue;
				}

				float dist = Vector3.Distance(scoutPos, candidate.transform.position);
				if (dist > ScoutScanRadiusMeters)
				{
					continue;
				}

				int enemyId = candidate.GetInstanceID();
				if (seenMap.ContainsKey(enemyId))
				{
					continue;
				}

				seenMap[enemyId] = now;

				string scoutName = GetDisplayName(scout);
				string enemyName = GetDisplayName(candidate);
				string starPrefix = candidate.GetLevel() > 1 ? $"{candidate.GetLevel() - 1}★ " : string.Empty;

				SendNonRepetitiveMessage(player, $"{scoutName} felderítette: {starPrefix}{enemyName}", 4f);
			}
		}

		private static Character ResolveScoutAuthorizedTarget(int scoutId)
		{
			if (!ScoutAuthorizedTargetIds.TryGetValue(scoutId, out int targetId))
			{
				return null;
			}

			List<Character> all = Character.GetAllCharacters();
			if (all != null)
			{
				for (int i = 0; i < all.Count; i++)
				{
					Character c = all[i];
					if (c != null && !c.IsDead() && c.GetInstanceID() == targetId)
					{
						return c;
					}
				}
			}

			ScoutAuthorizedTargetIds.Remove(scoutId);
			return null;
		}

		private static Character FindNearestHostileCharacter(Vector3 origin, float maxRadius)
		{
			List<Character> all = Character.GetAllCharacters();
			if (all == null)
			{
				return null;
			}

			Character best = null;
			float bestDist = maxRadius;

			for (int i = 0; i < all.Count; i++)
			{
				Character c = all[i];
				if (c == null || c.IsDead() || c.IsPlayer() || !IsHostileToFollower(c))
				{
					continue;
				}

				float dist = Vector3.Distance(origin, c.transform.position);
				if (dist <= bestDist)
				{
					bestDist = dist;
					best = c;
				}
			}

			return best;
		}

		private static bool IsHostileToFollower(Character candidate)
		{
			if (candidate == null || candidate.IsPlayer())
			{
				return false;
			}

			Tameable tameable = candidate.GetComponent<Tameable>();
			if (tameable != null && tameable.IsTamed())
			{
				return false;
			}

			return candidate.m_faction != Character.Faction.Players;
		}

		private static bool IsStarredOrStrongEnemy(Character enemy)
		{
			if (enemy == null)
			{
				return false;
			}

			if (enemy.GetLevel() > 1)
			{
				return true;
			}

			if (enemy.IsBoss() || enemy.GetMaxHealth() >= StrongEnemyHealthThreshold)
			{
				return true;
			}

			return false;
		}

		private static void TryConsumeFoodFromHornForCreature(Player player, Character creature, ItemDrop.ItemData horn)
		{
			int id = creature.GetInstanceID();
			float now = Time.time;
			if (LastEatAttemptTimes.TryGetValue(id, out float lastTime) && now - lastTime < 3.0f)
			{
				return;
			}

			if (!TryGetHornFoodData(horn, out string foodPrefab, out int count, out float foodHp, out float foodStamina, out float foodEitr))
			{
				return;
			}

			if (count <= 0 || string.IsNullOrEmpty(foodPrefab))
			{
				return;
			}

			bool hasBuff = ActiveBuffs.TryGetValue(id, out ActiveFoodBuffState existingBuff) && existingBuff.RemainingSeconds > 0f;
			Tameable tameable = creature.GetComponent<Tameable>();
			bool hungry = tameable != null && tameable.IsHungry();
			bool injuredWhileFeeding = containerForcesEat && IsCreatureInjured(creature);
			if (!hungry && hasBuff && !injuredWhileFeeding)
			{
				return;
			}

			LastEatAttemptTimes[id] = now;

			int remainingCount = count - 1;
			if (remainingCount <= 0)
			{
				ClearHornFoodData(horn);
			}
			else
			{
				SetHornFoodData(horn, foodPrefab, remainingCount, foodHp, foodStamina, foodEitr);
			}

			MarkCreatureFed(creature);
			ApplySolidFoodBuff(creature, foodHp, foodStamina, foodEitr, out float bonusMaxHp, out float speedPercent, out float frostDamage);

			string creatureName = GetDisplayName(creature);
			string remaining = remainingCount > 0 ? $"maradt: {remainingCount}" : "kürt kiürült";
			SendNonRepetitiveMessage(
				player,
				$"{creatureName} evett: +{bonusMaxHp:0} max HP, +{speedPercent:0}% sebesség, +{frostDamage:0} fagy ({remaining})",
				0f);
		}

		private static void MarkCreatureFed(Character creature)
		{
			if (creature == null || ZNet.instance == null)
			{
				return;
			}

			ZNetView netView = creature.GetComponent<ZNetView>();
			if (netView == null || !netView.IsValid() || netView.GetZDO() == null)
			{
				return;
			}

			if (!netView.IsOwner())
			{
				netView.ClaimOwnership();
			}

			netView.GetZDO().Set(ZDOVars.s_tameLastFeeding, ZNet.instance.GetTime().Ticks);
		}

		private static void ApplySolidFoodBuff(
			Character creature,
			float foodHp,
			float foodStamina,
			float foodEitr,
			out float bonusMaxHp,
			out float speedPercent,
			out float frostDamage)
		{
			int id = creature.GetInstanceID();

			if (!BaseMaxHealths.ContainsKey(id))
			{
				BaseMaxHealths[id] = creature.GetMaxHealth();
			}

			if (!BaseRunSpeeds.ContainsKey(id))
			{
				BaseRunSpeeds[id] = creature.m_runSpeed;
			}

			if (!BaseWalkSpeeds.ContainsKey(id))
			{
				BaseWalkSpeeds[id] = creature.m_speed;
			}

			float baseMaxHp = BaseMaxHealths[id];
			bonusMaxHp = Mathf.Max(0f, foodHp * 1.6f);
			float newMaxHp = baseMaxHp + bonusMaxHp;

			float speedBonus = Mathf.Clamp(foodStamina * 0.005f, 0.1f, 0.40f);
			float speedMultiplier = 1f + speedBonus;
			speedPercent = speedBonus * 100f;
			frostDamage = Mathf.Max(0f, foodEitr * 0.5f);

			creature.SetMaxHealth(newMaxHp);
			creature.Heal(Mathf.Max(10f, bonusMaxHp * 0.5f), true);

			creature.m_runSpeed = BaseRunSpeeds[id] * speedMultiplier;
			creature.m_speed = BaseWalkSpeeds[id] * speedMultiplier;

			ActiveBuffs[id] = new ActiveFoodBuffState
			{
				RemainingSeconds = BuffDurationSeconds,
				BonusMaxHealth = bonusMaxHp,
				SpeedMultiplier = speedMultiplier,
				BonusFrostDamage = frostDamage
			};
		}

		private static string RestoreBaseStatsForInstanceId(int instanceId)
		{
			string creatureName = string.Empty;
			List<Character> all = Character.GetAllCharacters();
			if (all != null)
			{
				for (int i = 0; i < all.Count; i++)
				{
					Character c = all[i];
					if (c != null && c.GetInstanceID() == instanceId)
					{
						creatureName = GetDisplayName(c);

						if (BaseMaxHealths.TryGetValue(instanceId, out float baseHp))
						{
							c.SetMaxHealth(baseHp);
							if (c.GetHealth() > baseHp)
							{
								c.SetHealth(baseHp);
							}
						}

						if (BaseRunSpeeds.TryGetValue(instanceId, out float baseRun))
						{
							c.m_runSpeed = baseRun;
						}

						if (BaseWalkSpeeds.TryGetValue(instanceId, out float baseWalk))
						{
							c.m_speed = baseWalk;
						}

						break;
					}
				}
			}

			BaseMaxHealths.Remove(instanceId);
			BaseRunSpeeds.Remove(instanceId);
			BaseWalkSpeeds.Remove(instanceId);
			return creatureName;
		}

		internal static void OnCharacterDamagePrefix(Character __instance, HitData hit)
		{
			if (__instance == null || hit == null)
			{
				return;
			}

			Character attacker = hit.GetAttacker();
			if (attacker == null || attacker.IsPlayer())
			{
				return;
			}

			int attackerId = attacker.GetInstanceID();
			if (!ActiveBuffs.TryGetValue(attackerId, out ActiveFoodBuffState buff))
			{
				return;
			}

			if (buff.RemainingSeconds > 0f && buff.BonusFrostDamage > 0f)
			{
				hit.m_damage.m_frost += buff.BonusFrostDamage;
			}
		}

		internal static void OnCharacterDamagePostfix(Character __instance, HitData hit)
		{
			if (__instance == null || hit == null)
			{
				return;
			}

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null)
			{
				return;
			}

			Character attacker = hit.GetAttacker();
			if (attacker == null)
			{
				return;
			}

			if (attacker == localPlayer && __instance != localPlayer && IsHostileToFollower(__instance))
			{
				int enemyId = __instance.GetInstanceID();
				List<Character> followers = GetFollowingTamedCreatures(localPlayer);

				for (int i = 0; i < followers.Count; i++)
				{
					Character follower = followers[i];
					int followerId = follower.GetInstanceID();
					CompanionBehaviorMode mode = CreatureModes.TryGetValue(followerId, out CompanionBehaviorMode m)
						? m
						: CompanionBehaviorMode.Aggressive;

					if (mode == CompanionBehaviorMode.Heel || mode == CompanionBehaviorMode.Eat)
					{
						continue;
					}

					if (mode == CompanionBehaviorMode.Scout)
					{
						ScoutAuthorizedTargetIds[followerId] = enemyId;
					}

					MonsterAI ai = follower.GetComponent<MonsterAI>();
					if (ai != null)
					{
						SetAiTargetCreature(ai, __instance);
					}
				}
				return;
			}

			int damagedId = __instance.GetInstanceID();
			if (CreatureModes.TryGetValue(damagedId, out CompanionBehaviorMode damagedMode) &&
				damagedMode == CompanionBehaviorMode.Scout &&
				attacker != localPlayer &&
				!attacker.IsPlayer() &&
				IsHostileToFollower(attacker))
			{
				ScoutAuthorizedTargetIds[damagedId] = attacker.GetInstanceID();
				MonsterAI ai = __instance.GetComponent<MonsterAI>();
				if (ai != null)
				{
					SetAiTargetCreature(ai, attacker);
				}
			}
		}

		private static bool TryGetHornFoodData(
			ItemDrop.ItemData horn,
			out string foodPrefab,
			out int count,
			out float foodHp,
			out float foodStamina,
			out float foodEitr)
		{
			foodPrefab = string.Empty;
			count = 0;
			foodHp = 0f;
			foodStamina = 0f;
			foodEitr = 0f;

			if (horn == null || horn.m_customData == null)
			{
				return false;
			}

			horn.m_customData.TryGetValue(CustomDataFoodPrefabKey, out foodPrefab);
			if (horn.m_customData.TryGetValue(CustomDataFoodCountKey, out string countStr))
			{
				int.TryParse(countStr, out count);
			}
			if (horn.m_customData.TryGetValue(CustomDataFoodHpKey, out string hpStr))
			{
				float.TryParse(hpStr, NumberStyles.Float, CultureInfo.InvariantCulture, out foodHp);
			}
			if (horn.m_customData.TryGetValue(CustomDataFoodStaminaKey, out string staStr))
			{
				float.TryParse(staStr, NumberStyles.Float, CultureInfo.InvariantCulture, out foodStamina);
			}
			if (horn.m_customData.TryGetValue(CustomDataFoodEitrKey, out string eitrStr))
			{
				float.TryParse(eitrStr, NumberStyles.Float, CultureInfo.InvariantCulture, out foodEitr);
			}

			return count > 0 && !string.IsNullOrEmpty(foodPrefab);
		}

		private static void SetHornFoodData(
			ItemDrop.ItemData horn,
			string foodPrefab,
			int count,
			float foodHp,
			float foodStamina,
			float foodEitr)
		{
			if (horn == null)
			{
				return;
			}

			horn.m_customData[CustomDataFoodPrefabKey] = foodPrefab;
			horn.m_customData[CustomDataFoodCountKey] = count.ToString(CultureInfo.InvariantCulture);
			horn.m_customData[CustomDataFoodHpKey] = foodHp.ToString(CultureInfo.InvariantCulture);
			horn.m_customData[CustomDataFoodStaminaKey] = foodStamina.ToString(CultureInfo.InvariantCulture);
			horn.m_customData[CustomDataFoodEitrKey] = foodEitr.ToString(CultureInfo.InvariantCulture);
		}

		private static void ClearHornFoodData(ItemDrop.ItemData horn)
		{
			if (horn == null || horn.m_customData == null)
			{
				return;
			}

			horn.m_customData.Remove(CustomDataFoodPrefabKey);
			horn.m_customData.Remove(CustomDataFoodCountKey);
			horn.m_customData.Remove(CustomDataFoodHpKey);
			horn.m_customData.Remove(CustomDataFoodStaminaKey);
			horn.m_customData.Remove(CustomDataFoodEitrKey);
		}

		private static List<Character> GetFollowingTamedCreatures(Player player)
		{
			List<Character> result = new List<Character>();
			if (player == null)
			{
				return result;
			}

			List<Character> all = Character.GetAllCharacters();
			if (all == null)
			{
				return result;
			}

			int tamedCount = 0;
			for (int i = 0; i < all.Count; i++)
			{
				Character c = all[i];
				if (c == null || c.IsPlayer() || c.IsDead())
				{
					continue;
				}

				Tameable tame = c.GetComponent<Tameable>();
				if (tame == null || !tame.IsTamed())
				{
					continue;
				}

				tamedCount++;
				MonsterAI ai = c.GetComponent<MonsterAI>();
				GameObject followTarget = ai != null ? ai.GetFollowTarget() : null;
				if (followTarget == player.gameObject)
				{
					result.Add(c);
				}
			}

			if (tamedCount != lastLoggedTamedCount || result.Count != lastLoggedFollowingCount)
			{
				lastLoggedTamedCount = tamedCount;
				lastLoggedFollowingCount = result.Count;
				LogDebug($"GetFollowingTamedCreatures: totalCharacters={all.Count}, tamed={tamedCount}, following={result.Count}");
			}

			return result;
		}

		private static void SetAiTargetCreature(MonsterAI ai, Character target)
		{
			if (ai == null)
			{
				return;
			}

			Traverse traverse = Traverse.Create(ai);
			if (traverse.Field("m_targetCreature").FieldExists())
			{
				traverse.Field("m_targetCreature").SetValue(target);
			}
		}

		private static bool CreatureNeedsImmediateFeed(Character creature)
		{
			if (creature == null)
			{
				return false;
			}

			int id = creature.GetInstanceID();
			bool hasBuff = ActiveBuffs.TryGetValue(id, out ActiveFoodBuffState buff) && buff.RemainingSeconds > 0f;
			return !hasBuff || IsCreatureInjured(creature);
		}

		private static bool IsCreatureInjured(Character creature)
		{
			if (creature == null)
			{
				return false;
			}

			return creature.GetHealth() + 0.5f < creature.GetMaxHealth();
		}

		private static void TeleportFollowerBesidePlayer(Character creature, Player player)
		{
			if (creature == null || player == null)
			{
				return;
			}

			Vector3 forward = player.transform.forward;
			forward.y = 0f;
			if (forward.sqrMagnitude < 0.01f)
			{
				forward = Vector3.forward;
			}

			forward.Normalize();
			Vector3 right = Vector3.Cross(Vector3.up, forward);
			float side = ((creature.GetInstanceID() & 1) == 0) ? 1.2f : -1.2f;
			Vector3 destination = player.transform.position - forward * 1.6f + right * side;
			destination.y = player.transform.position.y;

			ZNetView netView = creature.GetComponent<ZNetView>();
			if (netView != null && netView.IsValid())
			{
				if (!netView.IsOwner())
				{
					netView.ClaimOwnership();
				}

				if (netView.GetZDO() != null)
				{
					netView.GetZDO().SetPosition(destination);
				}
			}

			creature.transform.position = destination;
			Rigidbody body = creature.GetComponent<Rigidbody>();
			if (body != null)
			{
				body.position = destination;
				body.linearVelocity = Vector3.zero;
				body.angularVelocity = Vector3.zero;
			}
		}

		private static void MoveAiTowards(MonsterAI ai, float deltaTime, Vector3 targetPos, float priority, bool run)
		{
			if (ai == null)
			{
				return;
			}

			Traverse traverse = Traverse.Create(ai);
			if (traverse.Method("MoveTo", new object[] { deltaTime, targetPos, priority, run }).MethodExists())
			{
				traverse.Method("MoveTo", new object[] { deltaTime, targetPos, priority, run }).GetValue();
			}
		}

		private static string GetDisplayName(Character c)
		{
			string name = c.GetHoverName();
			if (string.IsNullOrWhiteSpace(name))
			{
				name = c.gameObject.name.Replace("(Clone)", string.Empty).Trim();
			}
			return name;
		}
	}
}
