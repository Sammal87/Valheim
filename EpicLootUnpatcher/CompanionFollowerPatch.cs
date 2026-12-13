using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CompanionFollowerMod
{
	[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
	public sealed class CompanionFollowerPlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.gabyl.valheim.companionfollower";
		public const string PluginName = "Companion Follower";
		public const string PluginVersion = "1.6.0";

		internal static ManualLogSource ModLogger { get; private set; }
		internal static CompanionFollowerPlugin Instance { get; private set; }
		private Harmony harmony;

		private void Awake()
		{
			Instance = this;
			ModLogger = Logger;
			harmony = new Harmony(PluginGuid);

			try
			{
				var playerFixedUpdateMethod = AccessTools.Method(typeof(Player), "FixedUpdate");
				if (playerFixedUpdateMethod != null)
				{
					var followerPostfix = new HarmonyMethod(AccessTools.Method(
						typeof(CompanionFollowerPatch),
						nameof(CompanionFollowerPatch.OnPlayerFixedUpdatePostfix)));
					harmony.Patch(playerFixedUpdateMethod, postfix: followerPostfix);
				}

				var characterAwakeMethod = AccessTools.Method(typeof(Character), "Awake");
				if (characterAwakeMethod != null)
				{
					var awakePostfix = new HarmonyMethod(AccessTools.Method(
						typeof(CompanionFollowerPatch),
						nameof(CompanionFollowerPatch.OnCharacterAwakePostfix)));
					harmony.Patch(characterAwakeMethod, postfix: awakePostfix);
				}

				var characterDamageMethod = AccessTools.Method(typeof(Character), "Damage", new Type[] { typeof(HitData) });
				if (characterDamageMethod != null)
				{
					var damagePrefix = new HarmonyMethod(AccessTools.Method(
						typeof(CompanionFollowerPatch),
						nameof(CompanionFollowerPatch.OnCharacterDamagePrefix)));
					harmony.Patch(characterDamageMethod, prefix: damagePrefix);
				}

				var characterOnDeathMethod = AccessTools.Method(typeof(Character), "OnDeath");
				if (characterOnDeathMethod != null)
				{
					var deathPrefix = new HarmonyMethod(AccessTools.Method(
						typeof(CompanionFollowerPatch),
						nameof(CompanionFollowerPatch.OnCharacterDeathPrefix)));
					var deathPostfix = new HarmonyMethod(AccessTools.Method(
						typeof(CompanionFollowerPatch),
						nameof(CompanionFollowerPatch.OnCharacterDeathPostfix)));
					harmony.Patch(characterOnDeathMethod, prefix: deathPrefix, postfix: deathPostfix);
				}

				Logger.LogInfo($"{PluginName} v{PluginVersion} loaded.");
			}
			catch (Exception exception)
			{
				Logger.LogError($"Failed to initialize {PluginName}: {exception}");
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

	internal static class CompanionFollowerPatch
	{
		private enum CompanionBuffType
		{
			None = 0,
			Swiftness = 1,
			Vitality = 2,
			Toughness = 3,
			Ferocity = 4
		}

		private const float TeleportDistanceMeters = 75f;
		private const float NormalSpeedRadiusMeters = 10f;
		private const float MaxSpeedScaleDistanceMeters = 75f;
		private const float MaxSpeedMultiplier = 1.5f;
		private const float CheckIntervalSeconds = 1.0f;
		private const float EitrCostPerEat = 5f;
		private const float EitrCostPerTeleport = 10f;
		private const float EitrCostPerRevive = 20f;
		private const float HealAmountOnEat = 15f;
		private const int WoodCostPerFeed = 10;
		private const int WoodCostPerRevive = 10;
		private const int WoodCostForOneStarUpgrade = 20;
		private const int WoodCostForTwoStarUpgrade = 30;
		private const int OneStarLevel = 2;
		private const int TwoStarLevel = 3;
		private const float ReviveDelaySeconds = 10f;
		private const float ReviveCooldownSeconds = 60f;
		private const float RangedPreferredDistanceMeters = 9f;
		private const float RangedRetreatTriggerDistanceMeters = 7.5f;
		private const float CriticalHealthRatio = 0.25f;
		private const float StrongEnemyHealthThreshold = 250f;
		private const float SwiftnessSpeedMultiplier = 1.2f;
		private const float VitalityHealthMultiplier = 1.25f;
		private const float ToughnessIncomingDamageMultiplier = 0.8f;
		private const float FerocityOutgoingDamageMultiplier = 1.2f;
		private const string WoodPrefabName = "Wood";
		private const string WizardryPrefabSuffix = "_TW";

		private static float elapsedSinceCheck;
		private static float lastReviveTimestamp = -999f;
		private static readonly Dictionary<int, float> OriginalRunSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> OriginalWalkSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> OriginalFlyFastSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<int, float> OriginalFlySlowSpeeds = new Dictionary<int, float>();
		private static readonly Dictionary<string, Character> TrackedWizardrySummons = new Dictionary<string, Character>(StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<int, int> LastAlertedThreatBySummon = new Dictionary<int, int>();
		private static readonly Dictionary<int, CompanionBuffType> ActiveBuffsByInstance = new Dictionary<int, CompanionBuffType>();
		private static readonly HashSet<int> VitalityAppliedInstances = new HashSet<int>();
		private static readonly HashSet<int> PendingReviveInstances = new HashSet<int>();
		private static readonly Dictionary<int, int> RevivedCreatureLevelsByInstance = new Dictionary<int, int>();
		private static readonly Dictionary<int, CompanionBuffType> RevivedCreatureBuffsByInstance = new Dictionary<int, CompanionBuffType>();

		internal static void OnPlayerFixedUpdatePostfix(Player __instance)
		{
			if (__instance == null || __instance != Player.m_localPlayer)
			{
				return;
			}

			elapsedSinceCheck += Time.fixedDeltaTime;
			if (elapsedSinceCheck < CheckIntervalSeconds)
			{
				return;
			}

			elapsedSinceCheck = 0f;

			try
			{
				ProcessFollowers(__instance);
			}
			catch (Exception exception)
			{
				CompanionFollowerPlugin.ModLogger?.LogWarning($"CompanionFollowerPatch error: {exception.Message}");
			}
		}

		internal static void OnCharacterAwakePostfix(Character __instance)
		{
			if (__instance == null || __instance.IsPlayer())
			{
				return;
			}

			string prefabName = GetCleanPrefabName(__instance);
			if (!IsWizardryCreature(prefabName))
			{
				return;
			}

			if (CompanionFollowerPlugin.Instance != null)
			{
				CompanionFollowerPlugin.Instance.StartCoroutine(TryInitializeSummonNextFrame(__instance));
			}
		}

		internal static void OnCharacterDamagePrefix(Character __instance, HitData hit)
		{
			if (hit == null)
			{
				return;
			}

			try
			{
				if (__instance != null && !__instance.IsPlayer())
				{
					int victimInstanceId = __instance.GetInstanceID();
					if (ActiveBuffsByInstance.TryGetValue(victimInstanceId, out CompanionBuffType victimBuff) &&
						victimBuff == CompanionBuffType.Toughness)
					{
						hit.m_damage.Modify(ToughnessIncomingDamageMultiplier);
					}
				}

				Character attacker = hit.GetAttacker();
				if (attacker != null && !attacker.IsPlayer())
				{
					int attackerInstanceId = attacker.GetInstanceID();
					if (ActiveBuffsByInstance.TryGetValue(attackerInstanceId, out CompanionBuffType attackerBuff) &&
						attackerBuff == CompanionBuffType.Ferocity)
					{
						hit.m_damage.Modify(FerocityOutgoingDamageMultiplier);
					}
				}
			}
			catch (Exception exception)
			{
				CompanionFollowerPlugin.ModLogger?.LogWarning($"CompanionFollowerPatch damage buff error: {exception.Message}");
			}
		}

		private static IEnumerator TryInitializeSummonNextFrame(Character character)
		{
			yield return null;

			if (character == null || character.IsDead())
			{
				yield break;
			}

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null)
			{
				yield break;
			}

			Tameable tameable = character.GetComponent<Tameable>();
			MonsterAI monsterArtificialIntelligence = character.GetComponent<MonsterAI>();
			bool isOwnedOrFollowing =
				(tameable != null && tameable.IsTamed()) ||
				(monsterArtificialIntelligence != null && monsterArtificialIntelligence.GetFollowTarget() == localPlayer.gameObject) ||
				Vector3.Distance(character.transform.position, localPlayer.transform.position) <= 12f;

			if (!isOwnedOrFollowing)
			{
				yield break;
			}

			EnsureRandomBuffAssigned(localPlayer, character, announceBuff: true);
			TryApplyStarUpgrade(localPlayer, character);
		}

		private static void EnsureRandomBuffAssigned(Player player, Character character, bool announceBuff)
		{
			if (character == null || character.IsDead())
			{
				return;
			}

			int instanceIdentifier = character.GetInstanceID();
			if (ActiveBuffsByInstance.TryGetValue(instanceIdentifier, out CompanionBuffType existingBuff))
			{
				ApplyNonDamageBuffEffects(character, existingBuff);
				return;
			}

			CompanionBuffType[] availableBuffs = new CompanionBuffType[]
			{
				CompanionBuffType.Swiftness,
				CompanionBuffType.Vitality,
				CompanionBuffType.Toughness,
				CompanionBuffType.Ferocity
			};

			int randomIndex = UnityEngine.Random.Range(0, availableBuffs.Length);
			CompanionBuffType selectedBuff = availableBuffs[randomIndex];
			ActiveBuffsByInstance[instanceIdentifier] = selectedBuff;

			ApplyNonDamageBuffEffects(character, selectedBuff);

			if (announceBuff && player != null)
			{
				string creatureName = GetCreatureDisplayName(character);
				string buffDescription = GetBuffDisplayDescription(selectedBuff);
				player.Message(
					MessageHud.MessageType.TopLeft,
					$"{creatureName} buff: {buffDescription}");
			}
		}

		private static void ApplyNonDamageBuffEffects(Character character, CompanionBuffType buffType)
		{
			if (character == null || character.IsDead() || buffType == CompanionBuffType.None)
			{
				return;
			}

			if (buffType == CompanionBuffType.Vitality)
			{
				int instanceIdentifier = character.GetInstanceID();
				if (!VitalityAppliedInstances.Contains(instanceIdentifier))
				{
					float boostedMaxHealth = character.GetMaxHealth() * VitalityHealthMultiplier;
					character.SetMaxHealth(boostedMaxHealth);
					character.SetHealth(boostedMaxHealth);
					VitalityAppliedInstances.Add(instanceIdentifier);
				}
			}
		}

		private static string GetBuffDisplayDescription(CompanionBuffType buffType)
		{
			switch (buffType)
			{
				case CompanionBuffType.Swiftness:
					return "Gyorsaság (+20% sebesség)";
				case CompanionBuffType.Vitality:
					return "Vitalitás (+25% max HP)";
				case CompanionBuffType.Toughness:
					return "Keménység (-20% bejövő sebzés)";
				case CompanionBuffType.Ferocity:
					return "Harci lendület (+20% sebzés)";
				default:
					return "Alap";
			}
		}

		private static void TryApplyStarUpgrade(Player player, Character character)
		{
			if (player == null || character == null || character.IsDead())
			{
				return;
			}

			int currentLevel = Math.Max(1, character.GetLevel());
			if (currentLevel >= TwoStarLevel)
			{
				return;
			}

			int targetLevel;
			int woodCost;

			if (currentLevel == 1)
			{
				targetLevel = OneStarLevel;
				woodCost = WoodCostForOneStarUpgrade;
			}
			else if (currentLevel == OneStarLevel)
			{
				targetLevel = TwoStarLevel;
				woodCost = WoodCostForTwoStarUpgrade;
			}
			else
			{
				return;
			}

			Inventory playerInventory = player.GetInventory();
			if (playerInventory == null || CountWoodInInventory(playerInventory) < woodCost)
			{
				return;
			}

			if (!ConsumeWoodAmountFromInventory(playerInventory, woodCost))
			{
				return;
			}

			ApplyVanillaStarLevel(character, targetLevel);

			if (ActiveBuffsByInstance.TryGetValue(character.GetInstanceID(), out CompanionBuffType buffType) &&
				buffType == CompanionBuffType.Vitality)
			{
				float boostedMaxHealth = character.GetMaxHealth() * VitalityHealthMultiplier;
				character.SetMaxHealth(boostedMaxHealth);
				character.SetHealth(boostedMaxHealth);
				VitalityAppliedInstances.Add(character.GetInstanceID());
			}

			string creatureName = GetCreatureDisplayName(character);
			string starLabel = targetLevel == TwoStarLevel ? "2★" : "1★";
			player.Message(
				MessageHud.MessageType.TopLeft,
				$"{creatureName} {starLabel} szintre fejlesztve (-{woodCost} fa)");
		}

		private static void ApplyVanillaStarLevel(Character character, int targetLevel)
		{
			if (character == null)
			{
				return;
			}

			ZNetView netView = character.GetComponent<ZNetView>();
			if (netView != null && netView.IsValid())
			{
				netView.ClaimOwnership();
			}

			character.SetLevel(targetLevel);
			character.SetHealth(character.GetMaxHealth());
		}

		private static void MarkCharacterAsTamed(Tameable tameable)
		{
			if (tameable == null)
			{
				return;
			}

			Traverse tameTraverse = Traverse.Create(tameable);
			if (tameTraverse.Field("m_tamed").FieldExists())
			{
				tameTraverse.Field("m_tamed").SetValue(true);
			}
		}

		private static void MoveAiTowards(MonsterAI monsterArtificialIntelligence, float deltaTime, Vector3 targetPosition, float priority, bool run)
		{
			if (monsterArtificialIntelligence == null)
			{
				return;
			}

			Traverse aiTraverse = Traverse.Create(monsterArtificialIntelligence);
			if (aiTraverse.Method("MoveTo", new object[] { deltaTime, targetPosition, priority, run }).MethodExists())
			{
				aiTraverse.Method("MoveTo", new object[] { deltaTime, targetPosition, priority, run }).GetValue();
			}
		}

		private static ItemDrop.ItemData GetPlayerRightHandItem(Player player)
		{
			if (player == null)
			{
				return null;
			}

			Traverse playerTraverse = Traverse.Create(player);
			if (playerTraverse.Method("GetRightItem").MethodExists())
			{
				return playerTraverse.Method("GetRightItem").GetValue<ItemDrop.ItemData>();
			}

			return null;
		}

		internal static bool OnCharacterDeathPrefix(Character __instance)
		{
			if (__instance == null || __instance.IsPlayer())
			{
				return true;
			}

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null)
			{
				return true;
			}

			string prefabName = GetCleanPrefabName(__instance);
			if (!IsWizardryCreature(prefabName))
			{
				return true;
			}

			MonsterAI monsterArtificialIntelligence = __instance.GetComponent<MonsterAI>();
			if (monsterArtificialIntelligence == null || monsterArtificialIntelligence.GetFollowTarget() != localPlayer.gameObject)
			{
				return true;
			}

			int instanceId = __instance.GetInstanceID();
			if (PendingReviveInstances.Contains(instanceId))
			{
				return false;
			}

			float now = Time.time;
			if (now - lastReviveTimestamp < ReviveCooldownSeconds)
			{
				return true;
			}

			Inventory inventory = localPlayer.GetInventory();
			if (inventory == null || CountWoodInInventory(inventory) < WoodCostPerRevive)
			{
				return true;
			}

			if (!TryConsumePlayerEitr(localPlayer, EitrCostPerRevive))
			{
				return true;
			}

			if (!ConsumeWoodAmountFromInventory(inventory, WoodCostPerRevive))
			{
				return true;
			}

			lastReviveTimestamp = now;
			PendingReviveInstances.Add(instanceId);
			RestoreSpeedIfModified(__instance);
			LastAlertedThreatBySummon.Remove(instanceId);

			int savedLevel = Math.Max(1, __instance.GetLevel());
			CompanionBuffType savedBuff = ActiveBuffsByInstance.TryGetValue(instanceId, out CompanionBuffType currentBuff)
				? currentBuff
				: CompanionBuffType.None;

			CleanupInstanceTracking(instanceId);

			string creatureName = GetCreatureDisplayName(__instance);
			localPlayer.Message(
				MessageHud.MessageType.TopLeft,
				$"{creatureName} újjáidéződik 10 mp múlva (-{WoodCostPerRevive} fa, -{EitrCostPerRevive:0} Eitr)");

			string summonPrefabName = prefabName;

			if (ZNetScene.instance != null && __instance.gameObject != null)
			{
				ZNetScene.instance.Destroy(__instance.gameObject);
			}

			if (CompanionFollowerPlugin.Instance != null)
			{
				CompanionFollowerPlugin.Instance.StartCoroutine(
					DelayedSummonNextToPlayer(summonPrefabName, creatureName, savedLevel, savedBuff, instanceId));
			}

			return false;
		}

		private static IEnumerator DelayedSummonNextToPlayer(
			string prefabName,
			string displayName,
			int savedLevel,
			CompanionBuffType savedBuff,
			int previousInstanceId)
		{
			yield return new WaitForSeconds(ReviveDelaySeconds);

			PendingReviveInstances.Remove(previousInstanceId);

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null || localPlayer.IsDead() || ZNetScene.instance == null)
			{
				yield break;
			}

			GameObject prefab = ZNetScene.instance.GetPrefab(prefabName);
			if (prefab == null)
			{
				yield break;
			}

			Vector3 spawnPosition = localPlayer.transform.position - localPlayer.transform.forward * 2.5f + Vector3.up * 0.5f;
			GameObject spawnedObject = UnityEngine.Object.Instantiate(prefab, spawnPosition, Quaternion.identity);
			Character spawnedCharacter = spawnedObject.GetComponent<Character>();

			if (spawnedCharacter != null)
			{
				int spawnedInstanceId = spawnedCharacter.GetInstanceID();

				if (savedLevel > 1)
				{
					RevivedCreatureLevelsByInstance[spawnedInstanceId] = savedLevel;
					ApplyVanillaStarLevel(spawnedCharacter, savedLevel);
				}

				if (savedBuff != CompanionBuffType.None)
				{
					RevivedCreatureBuffsByInstance[spawnedInstanceId] = savedBuff;
					ActiveBuffsByInstance[spawnedInstanceId] = savedBuff;
					ApplyNonDamageBuffEffects(spawnedCharacter, savedBuff);
				}

				Tameable tameable = spawnedCharacter.GetComponent<Tameable>();
				if (tameable != null)
				{
					MarkCharacterAsTamed(tameable);
				}

				MonsterAI monsterArtificialIntelligence = spawnedCharacter.GetComponent<MonsterAI>();
				if (monsterArtificialIntelligence != null)
				{
					monsterArtificialIntelligence.SetFollowTarget(localPlayer.gameObject);
				}
			}

			localPlayer.Message(MessageHud.MessageType.TopLeft, $"{displayName} újra melletted");
		}

		internal static void OnCharacterDeathPostfix(Character __instance)
		{
			if (__instance == null || __instance.IsPlayer())
			{
				return;
			}

			int instanceIdentifier = __instance.GetInstanceID();
			RestoreSpeedIfModified(__instance);
			CleanupInstanceTracking(instanceIdentifier);

			Player localPlayer = Player.m_localPlayer;
			if (localPlayer == null)
			{
				return;
			}

			try
			{
				Tameable tameable = __instance.GetComponent<Tameable>();
				if (tameable == null || !tameable.IsTamed())
				{
					return;
				}

				MonsterAI monsterAi = __instance.GetComponent<MonsterAI>();
				if (monsterAi == null || monsterAi.GetFollowTarget() != localPlayer.gameObject)
				{
					return;
				}

				string creatureName = GetCreatureDisplayName(__instance);
				localPlayer.Message(MessageHud.MessageType.TopLeft, $"{creatureName} elesett");
			}
			catch (Exception exception)
			{
				CompanionFollowerPlugin.ModLogger?.LogWarning($"CompanionFollowerPatch death error: {exception.Message}");
			}
		}

		private static void ProcessFollowers(Player player)
		{
			List<Character> allCharacters = Character.GetAllCharacters();
			if (allCharacters == null || allCharacters.Count == 0)
			{
				return;
			}

			TrackedWizardrySummons.Clear();

			Vector3 playerPosition = player.transform.position;
			Vector3 behindOffset = -player.transform.forward * 2.5f + Vector3.up * 0.5f;
			Vector3 targetPosition = playerPosition + behindOffset;

			for (int index = 0; index < allCharacters.Count; index++)
			{
				Character character = allCharacters[index];
				if (character == null || character.IsPlayer() || character.IsDead())
				{
					continue;
				}

				Tameable tameable = character.GetComponent<Tameable>();
				if (tameable == null || !tameable.IsTamed())
				{
					RestoreSpeedIfModified(character);
					continue;
				}

				MonsterAI monsterArtificialIntelligence = character.GetComponent<MonsterAI>();
				if (monsterArtificialIntelligence == null)
				{
					RestoreSpeedIfModified(character);
					continue;
				}

				GameObject followTarget = monsterArtificialIntelligence.GetFollowTarget();
				bool isFollowingLocalPlayer = followTarget == player.gameObject;

				if (!isFollowingLocalPlayer)
				{
					RestoreSpeedIfModified(character);
					continue;
				}

				string prefabName = GetCleanPrefabName(character);
				bool isWizardrySummon = IsWizardryCreature(prefabName);

				if (isWizardrySummon)
				{
					if (TrackedWizardrySummons.TryGetValue(prefabName, out Character previousCharacter) &&
						previousCharacter != null &&
						previousCharacter != character)
					{
						DespawnPreviousSummon(previousCharacter);
					}

					TrackedWizardrySummons[prefabName] = character;

					EnsureRandomBuffAssigned(player, character, announceBuff: true);
					TryApplyStarUpgrade(player, character);
					TuneRangedSummonBehavior(player, character, monsterArtificialIntelligence);
					CheckAndNotifyThreat(player, character, monsterArtificialIntelligence);
				}

				float distance = Vector3.Distance(character.transform.position, playerPosition);
				float currentMultiplier = CalculateSpeedMultiplier(character, distance);

				ApplyScaledSpeed(character, currentMultiplier);

				if (distance > TeleportDistanceMeters)
				{
					TryTeleportFollowerWithEitr(player, character, targetPosition);
				}

				TryFeedWoodWithEitr(player, character, monsterArtificialIntelligence);
			}
		}

		private static void TuneRangedSummonBehavior(
			Player player,
			Character summon,
			MonsterAI monsterArtificialIntelligence)
		{
			Traverse aiTraverse = Traverse.Create(monsterArtificialIntelligence);
			float healthRatio = summon.GetMaxHealth() > 0f
				? summon.GetHealth() / summon.GetMaxHealth()
				: 1f;

			if (healthRatio > CriticalHealthRatio && aiTraverse.Field("m_fleeing").FieldExists())
			{
				aiTraverse.Field("m_fleeing").SetValue(false);
			}

			Character targetCreature = monsterArtificialIntelligence.GetTargetCreature();
			if (targetCreature == null || targetCreature.IsDead())
			{
				return;
			}

			Vector3 summonPosition = summon.transform.position;
			Vector3 enemyPosition = targetCreature.transform.position;
			float enemyDistance = Vector3.Distance(summonPosition, enemyPosition);

			if (enemyDistance < RangedRetreatTriggerDistanceMeters)
			{
				Vector3 awayFromEnemy = (summonPosition - enemyPosition).normalized;
				awayFromEnemy.y = 0f;
				if (awayFromEnemy.sqrMagnitude < 0.001f)
				{
					awayFromEnemy = -summon.transform.forward;
				}
				awayFromEnemy.Normalize();

				Vector3 desiredPosition = enemyPosition + awayFromEnemy * RangedPreferredDistanceMeters;
				float distanceFromPlayer = Vector3.Distance(desiredPosition, player.transform.position);

				if (distanceFromPlayer <= TeleportDistanceMeters * 0.6f)
				{
					MoveAiTowards(monsterArtificialIntelligence, Time.fixedDeltaTime, desiredPosition, 0.5f, true);
				}
			}
		}

		private static void CheckAndNotifyThreat(
			Player player,
			Character summon,
			MonsterAI monsterArtificialIntelligence)
		{
			int summonId = summon.GetInstanceID();
			Character targetCreature = monsterArtificialIntelligence.GetTargetCreature();

			if (targetCreature == null || targetCreature.IsDead())
			{
				LastAlertedThreatBySummon.Remove(summonId);
				return;
			}

			if (!IsPlayerHoldingHammerOrPickaxe(player))
			{
				return;
			}

			if (!IsStarredOrStrongEnemy(targetCreature))
			{
				return;
			}

			int threatId = targetCreature.GetInstanceID();
			if (LastAlertedThreatBySummon.TryGetValue(summonId, out int previousThreatId) && previousThreatId == threatId)
			{
				return;
			}

			LastAlertedThreatBySummon[summonId] = threatId;

			string summonName = GetCreatureDisplayName(summon);
			string enemyName = GetCreatureDisplayName(targetCreature);
			string starPrefix = targetCreature.GetLevel() > 1 ? $"{targetCreature.GetLevel() - 1}★ " : string.Empty;

			player.Message(
				MessageHud.MessageType.TopLeft,
				$"{summonName} őrségben: {starPrefix}{enemyName} észlelve");
		}

		private static bool IsPlayerHoldingHammerOrPickaxe(Player player)
		{
			ItemDrop.ItemData rightItem = GetPlayerRightHandItem(player);
			if (rightItem == null || rightItem.m_shared == null)
			{
				return false;
			}

			string prefabName = rightItem.m_dropPrefab != null
				? GetCleanName(rightItem.m_dropPrefab.name)
				: string.Empty;

			if (string.Equals(prefabName, "Hammer", StringComparison.OrdinalIgnoreCase) ||
				prefabName.IndexOf("Pickaxe", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}

			return rightItem.m_shared.m_skillType == Skills.SkillType.Pickaxes;
		}

		private static bool IsStarredOrStrongEnemy(Character enemy)
		{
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

		private static string GetCleanPrefabName(Character character)
		{
			if (character == null || character.gameObject == null)
			{
				return string.Empty;
			}

			return GetCleanName(character.gameObject.name);
		}

		private static string GetCleanName(string rawName)
		{
			if (string.IsNullOrWhiteSpace(rawName))
			{
				return string.Empty;
			}

			return rawName.Replace("(Clone)", string.Empty).Trim();
		}

		private static bool IsWizardryCreature(string cleanPrefabName)
		{
			if (string.IsNullOrEmpty(cleanPrefabName))
			{
				return false;
			}

			return cleanPrefabName.EndsWith(WizardryPrefabSuffix, StringComparison.OrdinalIgnoreCase);
		}

		private static void DespawnPreviousSummon(Character previousCharacter)
		{
			if (previousCharacter == null)
			{
				return;
			}

			RestoreSpeedIfModified(previousCharacter);
			CleanupInstanceTracking(previousCharacter.GetInstanceID());

			ZNetView netView = previousCharacter.GetComponent<ZNetView>();
			if (netView != null && netView.IsValid())
			{
				netView.ClaimOwnership();
				if (ZNetScene.instance != null)
				{
					ZNetScene.instance.Destroy(previousCharacter.gameObject);
					return;
				}
			}

			UnityEngine.Object.Destroy(previousCharacter.gameObject);
		}

		private static void CleanupInstanceTracking(int instanceIdentifier)
		{
			LastAlertedThreatBySummon.Remove(instanceIdentifier);
			ActiveBuffsByInstance.Remove(instanceIdentifier);
			VitalityAppliedInstances.Remove(instanceIdentifier);
			RevivedCreatureLevelsByInstance.Remove(instanceIdentifier);
			RevivedCreatureBuffsByInstance.Remove(instanceIdentifier);
		}

		private static void TryTeleportFollowerWithEitr(Player player, Character character, Vector3 targetPosition)
		{
			if (!TryConsumePlayerEitr(player, EitrCostPerTeleport))
			{
				return;
			}

			TeleportCharacterToPosition(character, targetPosition);

			string creatureName = GetCreatureDisplayName(character);
			player.Message(
				MessageHud.MessageType.TopLeft,
				$"{creatureName} teleportált (-{EitrCostPerTeleport:0} Eitr)");
		}

		private static float CalculateSpeedMultiplier(Character character, float distance)
		{
			float multiplier;
			if (distance <= NormalSpeedRadiusMeters)
			{
				multiplier = 1.0f;
			}
			else
			{
				float scaleSpan = Mathf.Max(0.01f, MaxSpeedScaleDistanceMeters - NormalSpeedRadiusMeters);
				float progress = Mathf.Clamp01((distance - NormalSpeedRadiusMeters) / scaleSpan);
				multiplier = Mathf.Lerp(1.0f, MaxSpeedMultiplier, progress);
			}

			if (character != null &&
				ActiveBuffsByInstance.TryGetValue(character.GetInstanceID(), out CompanionBuffType buffType) &&
				buffType == CompanionBuffType.Swiftness)
			{
				multiplier *= SwiftnessSpeedMultiplier;
			}

			return multiplier;
		}

		private static bool IsCreatureBusyOrScared(MonsterAI monsterAi)
		{
			if (monsterAi == null)
			{
				return false;
			}

			if (monsterAi.IsAlerted() || monsterAi.GetTargetCreature() != null)
			{
				return true;
			}

			Traverse aiTraverse = Traverse.Create(monsterAi);
			if (aiTraverse.Field("m_fleeing").FieldExists() && aiTraverse.Field("m_fleeing").GetValue<bool>())
			{
				return true;
			}

			if (aiTraverse.Field("m_alerted").FieldExists() && aiTraverse.Field("m_alerted").GetValue<bool>())
			{
				return true;
			}

			return false;
		}

		private static void TryFeedWoodWithEitr(Player player, Character character, MonsterAI monsterAi)
		{
			if (character.GetHealth() >= character.GetMaxHealth() || IsCreatureBusyOrScared(monsterAi))
			{
				return;
			}

			Inventory playerInventory = player.GetInventory();
			if (playerInventory == null)
			{
				return;
			}

			int availableWood = CountWoodInInventory(playerInventory);
			if (availableWood < WoodCostPerFeed)
			{
				return;
			}

			ItemDrop.ItemData iconSource = FindFirstWoodInInventory(playerInventory);
			Sprite woodIcon = iconSource != null ? iconSource.GetIcon() : null;

			if (!TryConsumePlayerEitr(player, EitrCostPerEat))
			{
				return;
			}

			if (!ConsumeWoodAmountFromInventory(playerInventory, WoodCostPerFeed))
			{
				return;
			}

			character.Heal(HealAmountOnEat, true);

			string creatureName = GetCreatureDisplayName(character);
			player.Message(
				MessageHud.MessageType.TopLeft,
				$"{creatureName} evett {WoodCostPerFeed} fát (-{EitrCostPerEat:0} Eitr)",
				WoodCostPerFeed,
				woodIcon);
		}

		private static int CountWoodInInventory(Inventory inventory)
		{
			List<ItemDrop.ItemData> allItems = inventory.GetAllItems();
			if (allItems == null || allItems.Count == 0)
			{
				return 0;
			}

			int total = 0;
			for (int index = 0; index < allItems.Count; index++)
			{
				ItemDrop.ItemData item = allItems[index];
				if (item != null && item.m_stack > 0 && IsWoodItem(item))
				{
					total += item.m_stack;
				}
			}

			return total;
		}

		private static ItemDrop.ItemData FindFirstWoodInInventory(Inventory inventory)
		{
			List<ItemDrop.ItemData> allItems = inventory.GetAllItems();
			if (allItems == null || allItems.Count == 0)
			{
				return null;
			}

			for (int index = 0; index < allItems.Count; index++)
			{
				ItemDrop.ItemData item = allItems[index];
				if (item != null && item.m_stack > 0 && IsWoodItem(item))
				{
					return item;
				}
			}

			return null;
		}

		private static bool ConsumeWoodAmountFromInventory(Inventory inventory, int amountToConsume)
		{
			if (CountWoodInInventory(inventory) < amountToConsume)
			{
				return false;
			}

			int remaining = amountToConsume;
			List<ItemDrop.ItemData> allItems = inventory.GetAllItems();

			for (int index = 0; index < allItems.Count && remaining > 0; index++)
			{
				ItemDrop.ItemData item = allItems[index];
				if (item == null || item.m_stack <= 0 || !IsWoodItem(item))
				{
					continue;
				}

				int take = Math.Min(item.m_stack, remaining);
				inventory.RemoveItem(item, take);
				remaining -= take;
			}

			return remaining == 0;
		}

		private static bool IsWoodItem(ItemDrop.ItemData item)
		{
			string prefabName = item.m_dropPrefab != null
				? GetCleanName(item.m_dropPrefab.name)
				: string.Empty;

			return string.Equals(prefabName, WoodPrefabName, StringComparison.OrdinalIgnoreCase);
		}

		private static string GetCreatureDisplayName(Character character)
		{
			string creatureName = character.GetHoverName();
			if (string.IsNullOrWhiteSpace(creatureName))
			{
				creatureName = GetCleanName(character.gameObject.name);
			}
			return creatureName;
		}

		private static bool TryConsumePlayerEitr(Player player, float amountToRemove)
		{
			if (player == null || amountToRemove <= 0f)
			{
				return false;
			}

			Traverse playerTraverse = Traverse.Create(player);
			float currentEitr = 0f;

			if (playerTraverse.Method("GetEitr").MethodExists())
			{
				currentEitr = playerTraverse.Method("GetEitr").GetValue<float>();
			}
			else if (playerTraverse.Field("m_eitr").FieldExists())
			{
				currentEitr = playerTraverse.Field("m_eitr").GetValue<float>();
			}

			if (currentEitr < amountToRemove)
			{
				return false;
			}

			if (playerTraverse.Method("UseEitr", new object[] { amountToRemove }).MethodExists())
			{
				playerTraverse.Method("UseEitr", new object[] { amountToRemove }).GetValue();
				return true;
			}

			if (playerTraverse.Method("SetEitr", new object[] { currentEitr - amountToRemove }).MethodExists())
			{
				playerTraverse.Method("SetEitr", new object[] { currentEitr - amountToRemove }).GetValue();
				return true;
			}

			if (playerTraverse.Field("m_eitr").FieldExists())
			{
				playerTraverse.Field("m_eitr").SetValue(Mathf.Max(0f, currentEitr - amountToRemove));
				return true;
			}

			return false;
		}

		private static void EnsureOriginalSpeedsCaptured(Character character)
		{
			int instanceIdentifier = character.GetInstanceID();

			if (!OriginalRunSpeeds.ContainsKey(instanceIdentifier))
			{
				OriginalRunSpeeds[instanceIdentifier] = character.m_runSpeed;
			}

			if (!OriginalWalkSpeeds.ContainsKey(instanceIdentifier))
			{
				OriginalWalkSpeeds[instanceIdentifier] = character.m_speed;
			}

			if (!OriginalFlyFastSpeeds.ContainsKey(instanceIdentifier))
			{
				OriginalFlyFastSpeeds[instanceIdentifier] = character.m_flyFastSpeed;
			}

			if (!OriginalFlySlowSpeeds.ContainsKey(instanceIdentifier))
			{
				OriginalFlySlowSpeeds[instanceIdentifier] = character.m_flySlowSpeed;
			}
		}

		private static void ApplyScaledSpeed(Character character, float multiplier)
		{
			EnsureOriginalSpeedsCaptured(character);
			int instanceIdentifier = character.GetInstanceID();

			character.m_runSpeed = OriginalRunSpeeds[instanceIdentifier] * multiplier;
			character.m_speed = OriginalWalkSpeeds[instanceIdentifier] * multiplier;
			character.m_flyFastSpeed = OriginalFlyFastSpeeds[instanceIdentifier] * multiplier;
			character.m_flySlowSpeed = OriginalFlySlowSpeeds[instanceIdentifier] * multiplier;
		}

		private static void RestoreSpeedIfModified(Character character)
		{
			int instanceIdentifier = character.GetInstanceID();

			if (OriginalRunSpeeds.TryGetValue(instanceIdentifier, out float runSpeed))
			{
				character.m_runSpeed = runSpeed;
				OriginalRunSpeeds.Remove(instanceIdentifier);
			}

			if (OriginalWalkSpeeds.TryGetValue(instanceIdentifier, out float walkSpeed))
			{
				character.m_speed = walkSpeed;
				OriginalWalkSpeeds.Remove(instanceIdentifier);
			}

			if (OriginalFlyFastSpeeds.TryGetValue(instanceIdentifier, out float flyFastSpeed))
			{
				character.m_flyFastSpeed = flyFastSpeed;
				OriginalFlyFastSpeeds.Remove(instanceIdentifier);
			}

			if (OriginalFlySlowSpeeds.TryGetValue(instanceIdentifier, out float flySlowSpeed))
			{
				character.m_flySlowSpeed = flySlowSpeed;
				OriginalFlySlowSpeeds.Remove(instanceIdentifier);
			}
		}

		private static void TeleportCharacterToPosition(Character character, Vector3 destination)
		{
			ZNetView netView = character.GetComponent<ZNetView>();
			if (netView != null && netView.IsValid())
			{
				netView.ClaimOwnership();
				ZDO zdoObject = netView.GetZDO();
				if (zdoObject != null)
				{
					zdoObject.SetPosition(destination);
				}
			}

			character.transform.position = destination;
		}
	}
}