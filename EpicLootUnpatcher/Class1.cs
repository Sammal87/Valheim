using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace CustomEpicLootFix
{
	[BepInPlugin(PluginGUID, PluginName, PluginVersion)]
	[BepInDependency("randyknapp.mods.epicloot", BepInDependency.DependencyFlags.HardDependency)]
	public class CustomEpicLootFixPlugin : BaseUnityPlugin
	{
		public const string PluginGUID = "com.gabyl.epicloot.customfix";
		public const string PluginName = "Custom EpicLoot Fixes";
		public const string PluginVersion = "1.4.4";

		public static ManualLogSource? PluginLogger { get; private set; }

		private void Awake()
		{
			PluginLogger = Logger;

			try
			{
				var harmony = new Harmony(PluginGUID);

				var dropResourcesMethod = typeof(Piece).GetMethod(nameof(Piece.DropResources));
				if (dropResourcesMethod != null)
				{
					harmony.Unpatch(dropResourcesMethod, HarmonyPatchType.All, "randyknapp.mods.epicloot");
					Logger.LogInfo("Removed EpicLoot Piece.DropResources patch.");
				}

				var stashUiUpdateMethod = AccessTools.Method("EpicLoot_UnityLib.StashUI:Update");
				if (stashUiUpdateMethod != null)
				{
					var prefix = new HarmonyMethod(AccessTools.Method(typeof(StashUiFixPatch), nameof(StashUiFixPatch.Prefix)));
					harmony.Patch(stashUiUpdateMethod, prefix: prefix);
					Logger.LogInfo("Applied StashUI.Update protection patch.");
				}

				var pickupMethod = typeof(Humanoid).GetMethod(nameof(Humanoid.Pickup));
				if (pickupMethod != null)
				{
					var prefix = new HarmonyMethod(AccessTools.Method(typeof(DirectPickupPatch), nameof(DirectPickupPatch.Prefix)));
					harmony.Patch(pickupMethod, prefix: prefix);
					Logger.LogInfo("Applied DirectPickup patch for EpicLoot shards.");
				}

				var getButtonDownMethod = AccessTools.Method("ZInput:GetButtonDown", new[] { typeof(string) });
				if (getButtonDownMethod != null)
				{
					var prefix = new HarmonyMethod(AccessTools.Method(typeof(DisableControllerSitPatch), nameof(DisableControllerSitPatch.Prefix)));
					harmony.Patch(getButtonDownMethod, prefix: prefix);
					Logger.LogInfo("Applied DisableControllerSit GetButtonDown patch.");
				}

				var getButtonMethod = AccessTools.Method("ZInput:GetButton", new[] { typeof(string) });
				if (getButtonMethod != null)
				{
					var prefix = new HarmonyMethod(AccessTools.Method(typeof(DisableControllerSitPatch), nameof(DisableControllerSitPatch.Prefix)));
					harmony.Patch(getButtonMethod, prefix: prefix);
					Logger.LogInfo("Applied DisableControllerSit GetButton patch.");
				}

				var playerFixedUpdateMethod = AccessTools.Method(typeof(Player), "FixedUpdate");
				if (playerFixedUpdateMethod != null)
				{
					var comfortPostfix = new HarmonyMethod(AccessTools.Method(typeof(ComfortAndSleepExtrasPatch), nameof(ComfortAndSleepExtrasPatch.Postfix)));
					harmony.Patch(playerFixedUpdateMethod, postfix: comfortPostfix);
					Logger.LogInfo("Applied ComfortAndSleepExtras patch (comfort > 10 -> 5x HP regen, sleep resets Forsaken power).");
				}

				var gameSleepStartMethod = AccessTools.Method(typeof(Game), "SleepStart");
				if (gameSleepStartMethod != null)
				{
					var sleepPostfix = new HarmonyMethod(AccessTools.Method(typeof(ComfortAndSleepExtrasPatch), nameof(ComfortAndSleepExtrasPatch.OnSleepStartPostfix)));
					harmony.Patch(gameSleepStartMethod, postfix: sleepPostfix);
					Logger.LogInfo("Applied Game.SleepStart patch for Forsaken power cooldown reset.");
				}

				var pickableInteractMethod = AccessTools.Method(typeof(Pickable), nameof(Pickable.Interact), new[] { typeof(Humanoid), typeof(bool), typeof(bool) });
				if (pickableInteractMethod != null)
				{
					var postfix = new HarmonyMethod(AccessTools.Method(typeof(AreaHarvestPatch), nameof(AreaHarvestPatch.Postfix)));
					harmony.Patch(pickableInteractMethod, postfix: postfix);
					Logger.LogInfo("Applied AreaHarvest patch (5m strict same-type harvest on interact).");
				}
			}
			catch (Exception exception)
			{
				Logger.LogError($"Error applying Harmony patches: {exception}");
			}
		}
	}

	public static class StashUiFixPatch
	{
		public static bool Prefix(object __instance)
		{
			try
			{
				if (__instance is MonoBehaviour monoBehaviour && !monoBehaviour.gameObject.activeInHierarchy)
				{
					return false;
				}
				return true;
			}
			catch
			{
				return false;
			}
		}
	}

	public static class DisableControllerSitPatch
	{
		public static bool Prefix(string name, ref bool __result)
		{
			if (name == "JoySit")
			{
				__result = false;
				return false;
			}

			return true;
		}
	}

	public static class DirectPickupPatch
	{
		public static bool Prefix(Humanoid __instance, GameObject go)
		{
			if (go == null || __instance == null)
			{
				return true;
			}

			ItemDrop itemDrop = go.GetComponent<ItemDrop>();
			if (itemDrop != null && itemDrop.m_itemData != null && itemDrop.m_itemData.m_shared != null)
			{
				string prefabName = itemDrop.gameObject.name.Replace("(Clone)", "").Trim();
				string dropName = itemDrop.m_itemData.m_shared.m_name ?? string.Empty;

				bool isEpicLootShard = prefabName.StartsWith("Shard") ||
									   prefabName.StartsWith("MagicShard") ||
									   dropName.Contains("Szilánkkő") ||
									   dropName.Contains("Shard");

				if (isEpicLootShard)
				{
					ItemDrop.ItemData clonedItem = itemDrop.m_itemData.Clone();

					if (__instance.GetInventory().AddItem(clonedItem))
					{
						__instance.Message(MessageHud.MessageType.TopLeft, $"$msg_added {clonedItem.m_shared.m_name}", clonedItem.m_stack, clonedItem.GetIcon());

						ZNetView netView = go.GetComponent<ZNetView>();
						if (netView != null && netView.IsValid())
						{
							netView.ClaimOwnership();
							ZNetScene.instance.Destroy(go);
						}
						else
						{
							UnityEngine.Object.Destroy(go);
						}

						return false;
					}
				}
			}

			return true;
		}
	}

	public static class AreaHarvestPatch
	{
		private const float HarvestRadiusMeters = 5f;
		private static bool _isHarvesting;

		public static void Postfix(Pickable __instance, Humanoid character, bool repeat, bool alt)
		{
			if (_isHarvesting || __instance == null || character == null)
			{
				return;
			}

			Player? player = character as Player;
			if (player == null || player != Player.m_localPlayer)
			{
				return;
			}

			string sourceTypeKey = GetStrictPickableTypeKey(__instance);
			if (string.IsNullOrEmpty(sourceTypeKey))
			{
				return;
			}

			_isHarvesting = true;
			try
			{
				HarvestMatchingNearby(__instance, player, sourceTypeKey, repeat, alt);
			}
			catch (Exception exception)
			{
				CustomEpicLootFixPlugin.PluginLogger?.LogWarning($"AreaHarvest error: {exception.Message}");
			}
			finally
			{
				_isHarvesting = false;
			}
		}

		private static void HarvestMatchingNearby(
			Pickable sourcePickable,
			Player player,
			string sourceTypeKey,
			bool repeat,
			bool alt)
		{
			Pickable[] allPickables = UnityEngine.Object.FindObjectsOfType<Pickable>();
			if (allPickables == null || allPickables.Length == 0)
			{
				return;
			}

			Vector3 origin = sourcePickable.transform.position;

			for (int index = 0; index < allPickables.Length; index++)
			{
				Pickable candidate = allPickables[index];
				if (candidate == null || candidate == sourcePickable)
				{
					continue;
				}

				if (candidate.GetPicked() || !candidate.gameObject.activeInHierarchy)
				{
					continue;
				}

				float distance = Vector3.Distance(origin, candidate.transform.position);
				if (distance > HarvestRadiusMeters)
				{
					continue;
				}

				string candidateTypeKey = GetStrictPickableTypeKey(candidate);
				if (!string.Equals(candidateTypeKey, sourceTypeKey, StringComparison.Ordinal))
				{
					continue;
				}

				ZNetView netView = candidate.GetComponent<ZNetView>();
				if (netView != null && netView.IsValid())
				{
					netView.ClaimOwnership();
				}

				candidate.Interact(player, repeat, alt);
			}
		}

		private static string GetStrictPickableTypeKey(Pickable pickable)
		{
			string pickablePrefabName = NormalizePrefabName(pickable.gameObject.name);
			if (string.IsNullOrEmpty(pickablePrefabName))
			{
				return string.Empty;
			}

			string itemPrefabName = pickable.m_itemPrefab != null
				? NormalizePrefabName(pickable.m_itemPrefab.name)
				: "<none>";

			string spawnPrefabName = "<none>";
			Traverse pickableTraverse = Traverse.Create(pickable);
			if (pickableTraverse.Field("m_spawnPrefab").FieldExists())
			{
				GameObject? spawnPrefab = pickableTraverse.Field("m_spawnPrefab").GetValue<GameObject>();
				if (spawnPrefab != null)
				{
					spawnPrefabName = NormalizePrefabName(spawnPrefab.name);
				}
			}

			return $"{pickablePrefabName}::{itemPrefabName}::{spawnPrefabName}";
		}

		private static string NormalizePrefabName(string rawName)
		{
			if (string.IsNullOrWhiteSpace(rawName))
			{
				return string.Empty;
			}

			int cloneIndex = rawName.IndexOf("(Clone)", StringComparison.Ordinal);
			string cleaned = cloneIndex >= 0 ? rawName.Substring(0, cloneIndex) : rawName;
			return cleaned.Trim();
		}
	}

	public static class ComfortAndSleepExtrasPatch
	{
		private const int HighComfortThreshold = 10;
		private const float ExtraRegenMultiplierWhenHighComfort = 4f;
		private static bool _wasSleepingLastTick;

		public static void Postfix(Player __instance)
		{
			if (__instance == null || __instance != Player.m_localPlayer || __instance.IsDead())
			{
				return;
			}

			try
			{
				ApplyHighComfortHealthRegen(__instance);
				HandleSleepForsakenPowerReset(__instance);
			}
			catch (Exception exception)
			{
				CustomEpicLootFixPlugin.PluginLogger?.LogWarning($"ComfortAndSleepExtras error: {exception.Message}");
			}
		}

		public static void OnSleepStartPostfix()
		{
			Player? localPlayer = Player.m_localPlayer;
			if (localPlayer == null)
			{
				return;
			}

			try
			{
				ResetGuardianPowerCooldown(localPlayer);
			}
			catch (Exception exception)
			{
				CustomEpicLootFixPlugin.PluginLogger?.LogWarning($"SleepStart Forsaken reset error: {exception.Message}");
			}
		}

		private static void ApplyHighComfortHealthRegen(Player player)
		{
			int comfortLevel = player.GetComfortLevel();
			if (comfortLevel <= HighComfortThreshold)
			{
				return;
			}

			float currentHealth = player.GetHealth();
			float maxHealth = player.GetMaxHealth();
			if (currentHealth <= 0f || currentHealth >= maxHealth)
			{
				return;
			}

			Traverse playerTraverse = Traverse.Create(player);
			if (!playerTraverse.Field("m_healthRegen").FieldExists())
			{
				return;
			}

			float baseHealthRegen = playerTraverse.Field("m_healthRegen").GetValue<float>();
			if (baseHealthRegen <= 0f)
			{
				return;
			}

			float bonusHealth = baseHealthRegen * ExtraRegenMultiplierWhenHighComfort * Time.fixedDeltaTime;
			if (bonusHealth > 0f)
			{
				player.SetHealth(Mathf.Min(maxHealth, currentHealth + bonusHealth));
			}
		}

		private static void HandleSleepForsakenPowerReset(Player player)
		{
			bool isSleeping = player.IsSleeping();

			if (isSleeping && !_wasSleepingLastTick)
			{
				ResetGuardianPowerCooldown(player);
			}

			_wasSleepingLastTick = isSleeping;
		}

		private static void ResetGuardianPowerCooldown(Player player)
		{
			Traverse playerTraverse = Traverse.Create(player);
			if (playerTraverse.Field("m_guardianPowerCooldown").FieldExists())
			{
				float currentCooldown = playerTraverse.Field("m_guardianPowerCooldown").GetValue<float>();
				if (currentCooldown > 0f)
				{
					playerTraverse.Field("m_guardianPowerCooldown").SetValue(0f);
					player.Message(MessageHud.MessageType.TopLeft, "Forsaken erő újratöltve (alvás)");
				}
			}
		}
	}
}