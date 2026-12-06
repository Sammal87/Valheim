using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CompanionHornAndPortalMod
{
	[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
	[BepInDependency("com.gabyl.valheim.companionfollower", BepInDependency.DependencyFlags.SoftDependency)]
	public sealed class CompanionHornAndPortalPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.gabyl.valheim.companionhornandportal";
		public const string PluginName = "Companion Horn and Portal";
		public const string PluginVersion = "1.0.4";

		internal static ManualLogSource ModLogger { get; private set; }
		internal static CompanionHornAndPortalPlugin Instance { get; private set; }
		private Harmony harmony;

		private void Awake()
		{
			Instance = this;
			ModLogger = Logger;
			harmony = new Harmony(PluginGuid);

			try
			{
				var objectDbAwake = AccessTools.Method(typeof(ObjectDB), "Awake");
				if (objectDbAwake != null)
				{
					harmony.Patch(
						objectDbAwake,
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnObjectDbAwakePostfix))));
				}

				var objectDbCopy = AccessTools.Method(typeof(ObjectDB), "CopyOtherDB");
				if (objectDbCopy != null)
				{
					harmony.Patch(
						objectDbCopy,
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnObjectDbCopyPostfix))));
				}

				var zNetSceneAwake = AccessTools.Method(typeof(ZNetScene), "Awake");
				if (zNetSceneAwake != null)
				{
					harmony.Patch(
						zNetSceneAwake,
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnZNetSceneAwakePostfix))));
				}

				var playerFixedUpdate = AccessTools.Method(typeof(Player), "FixedUpdate");
				if (playerFixedUpdate != null)
				{
					harmony.Patch(
						playerFixedUpdate,
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnPlayerFixedUpdatePostfix))));
				}

				var humanoidStartAttack = AccessTools.FirstMethod(typeof(Humanoid), m => m.Name == "StartAttack");
				if (humanoidStartAttack != null)
				{
					harmony.Patch(
						humanoidStartAttack,
						prefix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnHumanoidStartAttackPrefix))));
				}

				var inventoryGuiHide = AccessTools.Method(typeof(InventoryGui), "Hide");
				if (inventoryGuiHide != null)
				{
					harmony.Patch(
						inventoryGuiHide,
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnInventoryGuiHidePostfix))));
				}

				var playerTeleportTo = AccessTools.Method(typeof(Player), "TeleportTo");
				if (playerTeleportTo != null)
				{
					harmony.Patch(
						playerTeleportTo,
						prefix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnPlayerTeleportToPrefix))),
						postfix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnPlayerTeleportToPostfix))));
				}

				var characterDamage = AccessTools.Method(typeof(Character), "Damage");
				if (characterDamage != null)
				{
					harmony.Patch(
						characterDamage,
						prefix: new HarmonyMethod(AccessTools.Method(typeof(HornAndPortalPatches), nameof(HornAndPortalPatches.OnCharacterDamagePrefix))));
				}

				Logger.LogInfo($"{PluginName} v{PluginVersion} loaded.");
			}
			catch (Exception exception)
			{
				Logger.LogError($"Failed to initialize {PluginName}: {exception}");
			}
		}

		private void OnGUI()
		{
			HornAndPortalPatches.DrawHornSocketWindow();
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

	internal static class HornAndPortalPatches
	{
		private const string HornPrefabName = "CompanionHorn";
		private const string SourceTankardPrefabName = "TankardAnniversary";
		private const string HornRecipeName = "Recipe_CompanionHorn";

		private const string CustomDataFoodPrefabKey = "CompanionHorn_FoodPrefab";
		private const string CustomDataFoodCountKey = "CompanionHorn_FoodCount";
		private const string CustomDataFoodHpKey = "CompanionHorn_FoodHp";
		private const string CustomDataFoodStaminaKey = "CompanionHorn_FoodStamina";
		private const string CustomDataFoodEitrKey = "CompanionHorn_FoodEitr";

		private const float BuffDurationSeconds = 600f;
		private const float PortalGatherRadiusMeters = 25f;
		private const float BehaviorTickSeconds = 0.5f;
		private const float EmptyFoodMessageCooldownSeconds = 15f;

		private static readonly CompanionBehaviorMode[] ModeOrder =
		{
			CompanionBehaviorMode.Aggressive,
			CompanionBehaviorMode.Defensive,
			CompanionBehaviorMode.Scout,
			CompanionBehaviorMode.Heel,
			CompanionBehaviorMode.Eat
		};

		private static readonly Dictionary<int, CompanionBehaviorMode> CreatureModes = new Dictionary<int, CompanionBehaviorMode>();
		private static readonly Dictionary<int, ActiveFoodBuffState> ActiveBuffs = new Dictionary<int, ActiveFoodBuffState>();
		private static readonly Dictionary<int, float> BaseMaxHealths = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> BaseRunSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> BaseWalkSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> LastEatAttemptTimes = new Dictionary<int, float>();

		private static GameObject clonedHornPrefab;
		private static Recipe clonedHornRecipe;
		private static float behaviorElapsed;

		private static bool socketWindowOpen;
		private static ItemDrop.ItemData activeHornItem;
		private static Rect socketWindowRect = new Rect(460f, 140f, 340f, 280f);

		private static readonly List<Character> pendingPortalFollowers = new List<Character>();
		private static bool portalTeleportInProgress;

		private static string lastTopLeftMessage = string.Empty;
		private static float lastTopLeftMessageTime = -999f;
		private static float lastEmptyHornMessageTime = -999f;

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
			if (clonedHornPrefab != null && !__instance.m_prefabs.Contains(clonedHornPrefab))
			{
				__instance.m_prefabs.Add(clonedHornPrefab);
			}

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

			GameObject sourcePrefab = null;
			if (ZNetScene.instance != null)
			{
				sourcePrefab = ZNetScene.instance.GetPrefab(SourceTankardPrefabName);
			}

			if (sourcePrefab == null && ObjectDB.instance != null)
			{
				sourcePrefab = ObjectDB.instance.GetItemPrefab(SourceTankardPrefabName);
			}

			if (sourcePrefab == null)
			{
				GameObject[] allObjects = Resources.FindObjectsOfTypeAll<GameObject>();
				for (int i = 0; i < allObjects.Length; i++)
				{
					if (string.Equals(allObjects[i].name, SourceTankardPrefabName, StringComparison.OrdinalIgnoreCase))
					{
						sourcePrefab = allObjects[i];
						break;
					}
				}
			}

			if (sourcePrefab == null)
			{
				return;
			}

			clonedHornPrefab = UnityEngine.Object.Instantiate(sourcePrefab);
			clonedHornPrefab.name = HornPrefabName;
			UnityEngine.Object.DontDestroyOnLoad(clonedHornPrefab);

			ItemDrop itemDrop = clonedHornPrefab.GetComponent<ItemDrop>();
			if (itemDrop != null && itemDrop.m_itemData != null && itemDrop.m_itemData.m_shared != null)
			{
				var shared = itemDrop.m_itemData.m_shared;
				shared.m_name = "$item_companion_horn";
				shared.m_description = "Bal: módváltás. Jobb/nagy támadás: ételfoglalat és táska.";
				shared.m_ammoType = string.Empty;
				shared.m_maxStackSize = 1;
				shared.m_blockPower = 0f;
				shared.m_deflectionForce = 0f;
				shared.m_timedBlockBonus = 1f;

				if (shared.m_attack != null)
				{
					shared.m_attack.m_attackStamina = 0f;
					shared.m_attack.m_attackEitr = 0f;
					shared.m_attack.m_attackRange = 0f;
				}
			}
		}

		private static void EnsureHornRegisteredInObjectDb(ObjectDB objectDb)
		{
			if (objectDb == null)
			{
				return;
			}

			EnsureHornPrefabBuilt();
			if (clonedHornPrefab == null)
			{
				return;
			}

			if (!objectDb.m_items.Contains(clonedHornPrefab))
			{
				objectDb.m_items.Add(clonedHornPrefab);
			}

			Traverse dbTraverse = Traverse.Create(objectDb);
			if (dbTraverse.Method("UpdateItemHashes").MethodExists())
			{
				dbTraverse.Method("UpdateItemHashes").GetValue();
			}

			if (clonedHornRecipe == null)
			{
				GameObject bronzePrefab = objectDb.GetItemPrefab("Bronze");
				GameObject deerHidePrefab = objectDb.GetItemPrefab("DeerHide");
				if (bronzePrefab != null && deerHidePrefab != null)
				{
					Recipe recipe = ScriptableObject.CreateInstance<Recipe>();
					recipe.name = HornRecipeName;
					UnityEngine.Object.DontDestroyOnLoad(recipe);
					recipe.m_item = clonedHornPrefab.GetComponent<ItemDrop>();
					recipe.m_amount = 1;
					recipe.m_enabled = true;
					recipe.m_resources = new[]
					{
						new Piece.Requirement
						{
							m_resItem = bronzePrefab.GetComponent<ItemDrop>(),
							m_amount = 1,
							m_amountPerLevel = 0,
							m_recover = true
						},
						new Piece.Requirement
						{
							m_resItem = deerHidePrefab.GetComponent<ItemDrop>(),
							m_amount = 1,
							m_amountPerLevel = 0,
							m_recover = true
						}
					};
					clonedHornRecipe = recipe;
				}
			}

			if (clonedHornRecipe != null && !objectDb.m_recipes.Contains(clonedHornRecipe))
			{
				objectDb.m_recipes.Add(clonedHornRecipe);
			}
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
				OpenHornSocketAndInventory(localPlayer, rightItem);
				return false;
			}

			CycleBehaviorModeForFollowingTamedCreatures(localPlayer);
			return false;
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

		internal static void OnInventoryGuiHidePostfix()
		{
			socketWindowOpen = false;
			activeHornItem = null;
		}

		private static void OpenHornSocketAndInventory(Player player, ItemDrop.ItemData hornItem)
		{
			activeHornItem = hornItem;
			socketWindowOpen = true;

			if (InventoryGui.instance != null && !InventoryGui.IsVisible())
			{
				InventoryGui.instance.Show(null);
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
				string.Equals(name, "$item_companion_horn", StringComparison.OrdinalIgnoreCase);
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

			CompanionBehaviorMode nextMode = CompanionBehaviorMode.Aggressive;
			for (int i = 0; i < followers.Count; i++)
			{
				int id = followers[i].GetInstanceID();
				CompanionBehaviorMode current = CreatureModes.TryGetValue(id, out CompanionBehaviorMode existing)
					? existing
					: CompanionBehaviorMode.Aggressive;

				int nextIndex = (Array.IndexOf(ModeOrder, current) + 1) % ModeOrder.Length;
				nextMode = ModeOrder[nextIndex];
				CreatureModes[id] = nextMode;
			}

			string modeLabel = GetModeHungarianName(nextMode);
			string summary = followers.Count > 1
				? $"Kürtszó: {modeLabel} ({followers.Count} állat)"
				: $"Kürtszó: {modeLabel}";

			SendNonRepetitiveMessage(player, summary, 2f);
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

					if (distToPlayer > 2.5f)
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
					if (distToPlayer > 16f)
					{
						Vector3 scoutPos = playerPos + player.transform.forward * 10f;
						MoveAiTowards(ai, deltaSeconds, scoutPos, 0.5f, true);
					}
					break;

				case CompanionBehaviorMode.Aggressive:
				default:
					break;
			}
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

			ApplySolidFoodBuff(creature, foodHp, foodStamina, foodEitr);

			string creatureName = GetDisplayName(creature);
			string message = remainingCount > 0
				? $"{creatureName} evett (10p buff, maradt: {remainingCount})"
				: $"{creatureName} evett (10p buff, kürt kiürült)";

			SendNonRepetitiveMessage(player, message, 3f);
		}

		private static void ApplySolidFoodBuff(Character creature, float foodHp, float foodStamina, float foodEitr)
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
			float bonusMaxHp = Mathf.Max(0f, foodHp * 1.5f);
			float newMaxHp = baseMaxHp + bonusMaxHp;

			float speedBonus = Mathf.Clamp(foodStamina * 0.003f, 0f, 0.25f);
			float speedMultiplier = 1f + speedBonus;
			float frostDamage = Mathf.Max(0f, foodEitr * 0.5f);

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

		internal static void OnPlayerTeleportToPrefix(Player __instance)
		{
			if (__instance == null || __instance != Player.m_localPlayer || portalTeleportInProgress)
			{
				return;
			}

			pendingPortalFollowers.Clear();
			List<Character> followers = GetFollowingTamedCreatures(__instance);
			Vector3 origin = __instance.transform.position;

			for (int i = 0; i < followers.Count; i++)
			{
				Character c = followers[i];
				if (Vector3.Distance(c.transform.position, origin) <= PortalGatherRadiusMeters)
				{
					pendingPortalFollowers.Add(c);
				}
			}

			if (pendingPortalFollowers.Count > 0)
			{
				portalTeleportInProgress = true;
			}
		}

		internal static void OnPlayerTeleportToPostfix(Player __instance, bool __result)
		{
			if (!portalTeleportInProgress)
			{
				return;
			}

			if (__instance == null || __instance != Player.m_localPlayer || !__result)
			{
				portalTeleportInProgress = false;
				pendingPortalFollowers.Clear();
				return;
			}

			if (CompanionHornAndPortalPlugin.Instance != null)
			{
				CompanionHornAndPortalPlugin.Instance.StartCoroutine(PlacePortalFollowersAfterArrival(__instance));
			}
			else
			{
				portalTeleportInProgress = false;
				pendingPortalFollowers.Clear();
			}
		}

		private static IEnumerator PlacePortalFollowersAfterArrival(Player player)
		{
			yield return new WaitForSeconds(0.5f);

			if (player != null && !player.IsDead())
			{
				Vector3 baseDest = player.transform.position - player.transform.forward * 2.5f + Vector3.up * 0.5f;
				int movedCount = 0;

				for (int i = 0; i < pendingPortalFollowers.Count; i++)
				{
					Character follower = pendingPortalFollowers[i];
					if (follower == null || follower.IsDead())
					{
						continue;
					}

					Vector3 offset = new Vector3((i % 3 - 1) * 1.3f, 0.2f, (i / 3) * -1.3f);
					TeleportCharacterToPosition(follower, baseDest + offset);
					movedCount++;
				}

				if (movedCount > 0)
				{
					SendNonRepetitiveMessage(player, $"{movedCount} követő átjött a térkapun", 5f);
				}
			}

			pendingPortalFollowers.Clear();
			portalTeleportInProgress = false;
		}

		internal static void DrawHornSocketWindow()
		{
			if (!socketWindowOpen || !InventoryGui.IsVisible())
			{
				return;
			}

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null || activeHornItem == null)
			{
				return;
			}

			Cursor.lockState = CursorLockMode.None;
			Cursor.visible = true;

			socketWindowRect = GUI.Window(
				982451,
				socketWindowRect,
				id => DrawSocketWindowContent(localPlayer, activeHornItem),
				"Kürt ételfoglalat");
		}

		private static void DrawSocketWindowContent(Player player, ItemDrop.ItemData horn)
		{
			TryGetHornFoodData(horn, out string foodPrefab, out int count, out float foodHp, out float foodStamina, out float foodEitr);

			GUILayout.Label($"Foglalat: {(string.IsNullOrEmpty(foodPrefab) || count <= 0 ? "Üres" : $"{foodPrefab} x{count}")}");
			if (count > 0)
			{
				GUILayout.Label($"Értékek: HP {foodHp:0} | Sta {foodStamina:0} | Eitr {foodEitr:0}");
			}

			GUILayout.Space(8f);
			GUILayout.Label("Táskában lévő ételek (1 db betétele):");

			Inventory inv = player.GetInventory();
			List<ItemDrop.ItemData> items = inv != null ? inv.GetAllItems() : null;
			bool foundAnyFood = false;

			if (items != null)
			{
				for (int i = 0; i < items.Count; i++)
				{
					ItemDrop.ItemData item = items[i];
					if (item == null || item.m_shared == null || item.m_shared.m_food <= 0f || item.m_stack <= 0)
					{
						continue;
					}

					foundAnyFood = true;
					string prefabName = item.m_dropPrefab != null ? item.m_dropPrefab.name : item.m_shared.m_name;
					string label = $"{prefabName} ({item.m_stack}) [+{item.m_shared.m_food:0} HP]";

					if (GUILayout.Button(label))
					{
						DepositOneFoodToHorn(player, inv, item, horn, prefabName);
					}
				}
			}

			if (!foundAnyFood)
			{
				GUILayout.Label("Nincs étel a táskában.");
			}

			GUILayout.Space(8f);
			if (count > 0 && GUILayout.Button("1 db kivétele a táskába"))
			{
				WithdrawOneFoodFromHorn(player, inv, horn, foodPrefab, count, foodHp, foodStamina, foodEitr);
			}

			if (GUILayout.Button("Bezárás"))
			{
				socketWindowOpen = false;
				activeHornItem = null;
			}

			GUI.DragWindow(new Rect(0f, 0f, 10000f, 24f));
		}

		private static void DepositOneFoodToHorn(
			Player player,
			Inventory inv,
			ItemDrop.ItemData foodItem,
			ItemDrop.ItemData horn,
			string prefabName)
		{
			TryGetHornFoodData(horn, out string currentPrefab, out int currentCount, out float currentHp, out float currentSta, out float currentEitr);

			if (currentCount > 0 && !string.IsNullOrEmpty(currentPrefab) &&
				!string.Equals(currentPrefab, prefabName, StringComparison.OrdinalIgnoreCase))
			{
				WithdrawOneFoodFromHorn(player, inv, horn, currentPrefab, currentCount, currentHp, currentSta, currentEitr);
				TryGetHornFoodData(horn, out currentPrefab, out currentCount, out currentHp, out currentSta, out currentEitr);
			}

			float hp = foodItem.m_shared.m_food;
			float stamina = foodItem.m_shared.m_foodStamina;
			float eitr = foodItem.m_shared.m_foodEitr;

			inv.RemoveItem(foodItem, 1);
			SetHornFoodData(horn, prefabName, currentCount + 1, hp, stamina, eitr);
			SendNonRepetitiveMessage(player, $"Betéve a kürtbe: {prefabName}", 2f);
		}

		private static void WithdrawOneFoodFromHorn(
			Player player,
			Inventory inv,
			ItemDrop.ItemData horn,
			string foodPrefab,
			int count,
			float foodHp,
			float foodStamina,
			float foodEitr)
		{
			if (count <= 0 || string.IsNullOrEmpty(foodPrefab) || inv == null || ObjectDB.instance == null)
			{
				return;
			}

			GameObject prefab = ObjectDB.instance.GetItemPrefab(foodPrefab);
			if (prefab == null)
			{
				return;
			}

			ItemDrop.ItemData clone = prefab.GetComponent<ItemDrop>()?.m_itemData?.Clone();
			if (clone == null)
			{
				return;
			}

			clone.m_stack = 1;
			if (!inv.AddItem(clone))
			{
				SendNonRepetitiveMessage(player, "Nincs elég hely a táskában", 4f);
				return;
			}

			int nextCount = count - 1;
			if (nextCount <= 0)
			{
				ClearHornFoodData(horn);
			}
			else
			{
				SetHornFoodData(horn, foodPrefab, nextCount, foodHp, foodStamina, foodEitr);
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

				MonsterAI ai = c.GetComponent<MonsterAI>();
				if (ai != null && ai.GetFollowTarget() == player.gameObject)
				{
					result.Add(c);
				}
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

		private static void TeleportCharacterToPosition(Character character, Vector3 destination)
		{
			ZNetView netView = character.GetComponent<ZNetView>();
			if (netView != null && netView.IsValid())
			{
				netView.ClaimOwnership();
				ZDO zdo = netView.GetZDO();
				if (zdo != null)
				{
					zdo.SetPosition(destination);
				}
			}

			character.transform.position = destination;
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