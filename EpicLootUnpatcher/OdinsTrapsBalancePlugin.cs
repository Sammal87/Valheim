using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace OdinsTrapsBalance
{
	[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
	[BepInDependency("com.odinplus.odinstraps", BepInDependency.DependencyFlags.HardDependency)]
	public sealed class OdinsTrapsBalancePlugin : BaseUnityPlugin
	{
		public const string PluginGuid = "com.gabyl.valheim.odinstrapsbalance";
		public const string PluginName = "OdinsTraps Balance";
		public const string PluginVersion = "1.0.3";

		internal static ManualLogSource Log { get; private set; }

		private void Awake()
		{
			Log = Logger;
			var harmony = new Harmony(PluginGuid);
			harmony.PatchAll(typeof(DisableLureRecipesOnAwake));
			harmony.PatchAll(typeof(DisableLureRecipesOnCopy));
			harmony.PatchAll(typeof(TuneMetalTrapPrefabs));
			harmony.PatchAll(typeof(BlockTrapTriggeredStatus));
			harmony.PatchAll(typeof(BlockTrappedStatusEffect));
			harmony.PatchAll(typeof(StripTrappedAfterAoeAwake));
			harmony.PatchAll(typeof(GateMetalTrapHits));
			harmony.PatchAll(typeof(SkipTamedTrapActivation));
			harmony.PatchAll(typeof(SkipTamedAoeTrigger));
			harmony.PatchAll(typeof(TuneHandTrapItem));
			harmony.PatchAll(typeof(ReapplyHandTrapWeight));
			harmony.PatchAll(typeof(NoRefundOnOneShot));
			harmony.PatchAll(typeof(DestroyAfterTrapTrigger));

			var write = AccessTools.Method(AccessTools.TypeByName("OdinsTraps.TrapDamage"), "Write");
			if (write != null)
			{
				harmony.Patch(write, postfix: new HarmonyMethod(typeof(MetalTrapFamily), nameof(MetalTrapFamily.AfterDamageWrite)));
				Log.LogInfo("Patched TrapDamage.Write for metal trap family.");
			}
			else
			{
				Log.LogWarning("OdinsTraps.TrapDamage.Write was not found. Config reapply will not restrip Trapped.");
			}

			var registerRecipes = AccessTools.Method(AccessTools.TypeByName("ItemManager.Item"), "registerRecipesInObjectDB");
			if (registerRecipes != null)
			{
				harmony.Patch(registerRecipes, postfix: new HarmonyMethod(typeof(LureRecipeStrip), nameof(LureRecipeStrip.AfterItemRecipesRegistered)));
				Log.LogInfo("Patched Item recipe registration.");
			}
			else
			{
				Log.LogWarning("ItemManager.Item.registerRecipesInObjectDB was not found.");
			}
		}
	}

	internal static class LureRecipeStrip
	{
		// 1.2.1 has two craftable weapons for the damage-less harpoon, webbing crossbow, and mini crossbow.
		// OdinsLureBlade is the meat harpoon. OdinsLureCannon is the crossbow.
		private static readonly HashSet<string> PrefabNames = new HashSet<string>(StringComparer.Ordinal)
		{
			"OdinsLureBlade",
			"OdinsLureCannon"
		};

		internal static void AfterItemRecipesRegistered(object __instance, ObjectDB objectDB)
		{
			if (__instance == null)
			{
				return;
			}

			HandTrapStack.ForceAmount(objectDB);
			var prefab = AccessTools.Field(__instance.GetType(), "Prefab")?.GetValue(__instance) as GameObject;
			if (prefab == null || !PrefabNames.Contains(Utils.GetPrefabName(prefab)))
			{
				return;
			}

			Strip(objectDB);
		}

		internal static void Strip(ObjectDB objectDB)
		{
			if (objectDB?.m_recipes == null)
			{
				return;
			}

			int removed = objectDB.m_recipes.RemoveAll(recipe =>
			{
				if (recipe == null || recipe.m_item == null)
				{
					return false;
				}

				if (!PrefabNames.Contains(Utils.GetPrefabName(recipe.m_item.gameObject)))
				{
					return false;
				}

				recipe.m_enabled = false;
				return true;
			});

			if (removed > 0)
			{
				OdinsTrapsBalancePlugin.Log.LogInfo("Removed " + removed + " OdinsTraps lure weapon recipe(s).");
			}
		}
	}

	[HarmonyPatch(typeof(ObjectDB), "Awake")]
	internal static class DisableLureRecipesOnAwake
	{
		[HarmonyPriority(Priority.Last)]
		private static void Postfix(ObjectDB __instance)
		{
			LureRecipeStrip.Strip(__instance);
			HandTrapStack.ForceAmount(__instance);
		}
	}

	[HarmonyPatch(typeof(ObjectDB), nameof(ObjectDB.CopyOtherDB))]
	internal static class DisableLureRecipesOnCopy
	{
		[HarmonyPriority(Priority.Last)]
		private static void Postfix(ObjectDB __instance)
		{
			LureRecipeStrip.Strip(__instance);
			HandTrapStack.ForceAmount(__instance);
		}
	}

	internal static class MetalTrapFamily
	{
		internal const float CooldownSeconds = 10f;
		private const float SameShotWindowSeconds = 0.75f;
		private const string NextKey = "gabyl_mt_next";
		private const string WindowKey = "gabyl_mt_window";

		// Pieces crafted from Unplaced_Metal_Trap.
		internal static readonly string[] PrefabNames =
		{
			"Odins_Metal_Trap",
			"Odins_Fire_Trap",
			"Odins_Frost_Trap",
			"Odins_Lightning_Trap",
			"Odins_Poison_Trap"
		};

		internal static bool IsListedPrefab(GameObject prefab)
		{
			if (prefab == null)
			{
				return false;
			}

			return IsListedName(Utils.GetPrefabName(prefab));
		}

		internal static bool IsFamily(Component component)
		{
			Transform current = component.transform;
			while (current != null)
			{
				if (IsListedName(Utils.GetPrefabName(current.gameObject)))
				{
					return true;
				}

				current = current.parent;
			}

			return false;
		}

		internal static void ApplyRoot(GameObject root)
		{
			Aoe[] aoes = root.GetComponentsInChildren<Aoe>(true);
			for (int i = 0; i < aoes.Length; i++)
			{
				ApplyAoe(aoes[i]);
			}

			Trap[] traps = root.GetComponentsInChildren<Trap>(true);
			for (int i = 0; i < traps.Length; i++)
			{
				traps[i].m_rearmCooldown = (int)CooldownSeconds;
				traps[i].m_forceStagger = false;
			}

			if (root.GetComponent<OneShotTrap>() == null)
			{
				root.AddComponent<OneShotTrap>();
			}
		}

		internal static void ApplyAoe(Aoe aoe)
		{
			ClearTrapped(aoe, ref aoe.m_statusEffect, "m_statusEffectHash");
			ClearTrapped(aoe, ref aoe.m_statusEffectIfPlayer, "m_statusEffectIfPlayerHash");
			ClearTrapped(aoe, ref aoe.m_statusEffectIfBoss, "m_statusEffectIfBossHash");
			aoe.m_attackForce = 0f;
			aoe.m_knockBackForce = 0f;
			aoe.m_launchCharacters = false;
			aoe.m_hitInterval = CooldownSeconds;

			Trap trap = aoe.GetComponentInParent<Trap>();
			if (trap != null)
			{
				trap.m_rearmCooldown = (int)CooldownSeconds;
				trap.m_forceStagger = false;
			}
		}

		internal static void AfterDamageWrite(Aoe aoe)
		{
			if (aoe != null && IsFamily(aoe))
			{
				ApplyAoe(aoe);
			}
		}

		internal static bool AllowHit(Aoe aoe)
		{
			if (aoe == null || !IsFamily(aoe))
			{
				return true;
			}

			ZNetView netView = aoe.GetComponentInParent<ZNetView>();
			if (netView == null || !netView.IsValid() || ZNet.instance == null)
			{
				return true;
			}

			ZDO zdo = netView.GetZDO();
			if (zdo == null)
			{
				return true;
			}

			float now = (float)ZNet.instance.GetTimeSeconds();
			float window = zdo.GetFloat(WindowKey, 0f);
			float next = zdo.GetFloat(NextKey, 0f);
			if (now < window)
			{
				return true;
			}

			if (now < next)
			{
				return false;
			}

			if (netView.IsOwner())
			{
				zdo.Set(WindowKey, now + SameShotWindowSeconds);
				zdo.Set(NextKey, now + CooldownSeconds);
			}

			return true;
		}

		private static bool IsListedName(string name)
		{
			for (int i = 0; i < PrefabNames.Length; i++)
			{
				if (name == PrefabNames[i])
				{
					return true;
				}
			}

			return false;
		}

		private static void ClearTrapped(Aoe aoe, ref string effectName, string hashField)
		{
			if (!BlockTrappedStatusEffect.IsTrappedName(effectName))
			{
				return;
			}

			effectName = string.Empty;
			AccessTools.Field(typeof(Aoe), hashField)?.SetValue(aoe, 0);
		}
	}

	[HarmonyPatch(typeof(ZNetScene), "Awake")]
	internal static class TuneMetalTrapPrefabs
	{
		[HarmonyPriority(Priority.Last)]
		private static void Prefix(ZNetScene __instance)
		{
			if (__instance?.m_prefabs == null)
			{
				return;
			}

			int tuned = 0;
			for (int i = 0; i < __instance.m_prefabs.Count; i++)
			{
				GameObject prefab = __instance.m_prefabs[i];
				if (!MetalTrapFamily.IsListedPrefab(prefab))
				{
					continue;
				}

				MetalTrapFamily.ApplyRoot(prefab);
				tuned++;
			}

			if (tuned > 0)
			{
				OdinsTrapsBalancePlugin.Log.LogInfo("Tuned " + tuned + " metal trap prefab(s): no Trapped, no knockback, 10s cooldown.");
			}
		}
	}

	[HarmonyPatch(typeof(OdinsTraps.TrapTriggered), "OnTriggerEnter")]
	internal static class BlockTrapTriggeredStatus
	{
		private static bool Prefix()
		{
			return false;
		}
	}

	[HarmonyPatch(typeof(SEMan))]
	internal static class BlockTrappedStatusEffect
	{
		private static readonly int TrappedHash = "Trapped".GetStableHashCode();
		private static readonly int SeTrappedHash = "SE_Trapped".GetStableHashCode();

		internal static bool IsTrappedName(string effectName)
		{
			return !string.IsNullOrEmpty(effectName)
				&& effectName.IndexOf("trapped", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		[HarmonyPatch(nameof(SEMan.AddStatusEffect), new System.Type[] { typeof(int), typeof(bool), typeof(int), typeof(float), typeof(short) })]
		[HarmonyPrefix]
		private static bool BlockHash(int nameHash)
		{
			return nameHash != TrappedHash && nameHash != SeTrappedHash;
		}

		[HarmonyPatch(nameof(SEMan.AddStatusEffect), new System.Type[] { typeof(StatusEffect), typeof(bool), typeof(int), typeof(float), typeof(short) })]
		[HarmonyPrefix]
		private static bool BlockEffect(StatusEffect statusEffect)
		{
			if (statusEffect == null)
			{
				return true;
			}

			return !IsTrappedName(statusEffect.m_name) && !IsTrappedName(statusEffect.name);
		}
	}

	[HarmonyPatch(typeof(Aoe), "Awake")]
	internal static class StripTrappedAfterAoeAwake
	{
		private static void Postfix(Aoe __instance)
		{
			if (__instance != null && MetalTrapFamily.IsFamily(__instance))
			{
				MetalTrapFamily.ApplyAoe(__instance);
			}
		}
	}

	[HarmonyPatch(typeof(Aoe), "OnHit")]
	internal static class GateMetalTrapHits
	{
		private static bool Prefix(Aoe __instance, Collider collider)
		{
			if (__instance == null || !MetalTrapFamily.IsFamily(__instance))
			{
				return true;
			}

			if (TamedCreatures.IsTamed(collider))
			{
				return false;
			}

			if (!MetalTrapFamily.AllowHit(__instance))
			{
				return false;
			}

			__instance.GetComponentInParent<OneShotTrap>()?.ArmDestruction();
			return true;
		}
	}

	[HarmonyPatch(typeof(Trap), "OnTriggerEnter")]
	internal static class SkipTamedTrapActivation
	{
		private static bool Prefix(Trap __instance, Collider collider)
		{
			if (__instance == null || !MetalTrapFamily.IsFamily(__instance))
			{
				return true;
			}

			return !TamedCreatures.IsTamed(collider);
		}
	}

	[HarmonyPatch(typeof(Aoe))]
	internal static class SkipTamedAoeTrigger
	{
		[HarmonyPatch("OnTriggerEnter")]
		[HarmonyPrefix]
		private static bool OnTriggerEnter(Aoe __instance, Collider collider)
		{
			if (__instance != null && MetalTrapFamily.IsFamily(__instance) && TamedCreatures.IsActivator(collider))
			{
				__instance.GetComponentInParent<OneShotTrap>()?.ArmDestruction();
			}

			return AllowTrigger(__instance, collider);
		}

		[HarmonyPatch("OnTriggerStay")]
		[HarmonyPrefix]
		private static bool OnTriggerStay(Aoe __instance, Collider collider)
		{
			return AllowTrigger(__instance, collider);
		}

		private static bool AllowTrigger(Aoe aoe, Collider collider)
		{
			if (aoe == null || !MetalTrapFamily.IsFamily(aoe))
			{
				return true;
			}

			return !TamedCreatures.IsTamed(collider);
		}
	}

	internal static class TamedCreatures
	{
		internal static bool IsTamed(Collider collider)
		{
			if (collider == null)
			{
				return false;
			}

			Tameable tameable = collider.GetComponentInParent<Tameable>();
			if (tameable == null)
			{
				Character character = collider.GetComponentInParent<Character>();
				if (character != null)
				{
					tameable = character.GetComponent<Tameable>();
				}
			}

			return tameable != null && tameable.IsTamed();
		}

		internal static bool IsActivator(Collider collider)
		{
			if (collider == null || IsTamed(collider))
			{
				return false;
			}

			return collider.GetComponentInParent<Character>() != null;
		}
	}

	internal static class HandTrapStack
	{
		internal const string ItemName = "Unplaced_Metal_Trap";
		internal const int CraftAmount = 10;

		private static float baseWeight = -1f;

		internal static void ApplyItem()
		{
			var field = AccessTools.Field(typeof(OdinsTraps.OdinsTraps), "UnplacedMetalTrap");
			object item = field?.GetValue(null);
			if (item == null)
			{
				return;
			}

			AccessTools.Property(item.GetType(), "CraftAmount")?.SetValue(item, CraftAmount);
			var prefab = AccessTools.Field(item.GetType(), "Prefab")?.GetValue(item) as GameObject;
			ApplyWeight(prefab != null ? prefab.GetComponent<ItemDrop>() : null);
		}

		internal static void ApplyWeight(ItemDrop drop)
		{
			if (drop == null || drop.m_itemData == null || drop.m_itemData.m_shared == null)
			{
				return;
			}

			if (baseWeight < 0f)
			{
				baseWeight = drop.m_itemData.m_shared.m_weight;
			}

			drop.m_itemData.m_shared.m_weight = baseWeight * 0.5f;
		}

		internal static void ForceAmount(ObjectDB objectDB)
		{
			if (objectDB?.m_recipes == null)
			{
				return;
			}

			for (int i = 0; i < objectDB.m_recipes.Count; i++)
			{
				Recipe recipe = objectDB.m_recipes[i];
				if (recipe == null || recipe.m_item == null)
				{
					continue;
				}

				if (Utils.GetPrefabName(recipe.m_item.gameObject) == ItemName)
				{
					recipe.m_amount = CraftAmount;
				}
			}
		}
	}

	[HarmonyPatch(typeof(OdinsTraps.OdinsTraps), "Awake")]
	internal static class TuneHandTrapItem
	{
		private static void Postfix()
		{
			HandTrapStack.ApplyItem();
		}
	}

	[HarmonyPatch(typeof(FejdStartup), "Awake")]
	internal static class ReapplyHandTrapWeight
	{
		[HarmonyPriority(Priority.Last)]
		private static void Postfix()
		{
			HandTrapStack.ApplyItem();
		}
	}

	[HarmonyPatch(typeof(Piece), nameof(Piece.DropResources))]
	internal static class NoRefundOnOneShot
	{
		private static bool Prefix(Piece __instance)
		{
			OneShotTrap shot = __instance != null ? __instance.GetComponent<OneShotTrap>() : null;
			return shot == null || !shot.SuppressDrops;
		}
	}

	[HarmonyPatch(typeof(Trap), "TriggerTrap")]
	internal static class DestroyAfterTrapTrigger
	{
		private static void Postfix(Trap __instance)
		{
			if (__instance != null && MetalTrapFamily.IsFamily(__instance))
			{
				__instance.GetComponent<OneShotTrap>()?.ArmDestruction();
			}
		}
	}

	public sealed class OneShotTrap : MonoBehaviour
	{
		private const string RpcName = "gabyl_mt_destroy";

		internal bool SuppressDrops { get; private set; }

		private ZNetView netView;
		private bool registered;
		private bool armed;
		private bool destroyed;

		private void Awake()
		{
			netView = GetComponent<ZNetView>();
			TryRegister();
		}

		private void Start()
		{
			TryRegister();
		}

		internal void ArmDestruction()
		{
			if (armed || destroyed)
			{
				return;
			}

			armed = true;
			StartCoroutine(DestroyNextFrame());
		}

		private IEnumerator DestroyNextFrame()
		{
			yield return null;
			if (destroyed || netView == null || !netView.IsValid())
			{
				yield break;
			}

			if (netView.IsOwner())
			{
				RPC_Destroy(0L);
			}
			else
			{
				netView.InvokeRPC(RpcName);
			}
		}

		private void TryRegister()
		{
			if (registered)
			{
				return;
			}

			if (netView == null)
			{
				netView = GetComponent<ZNetView>();
			}

			if (netView == null)
			{
				return;
			}

			netView.Register(RpcName, (Action<long>)RPC_Destroy);
			registered = true;
		}

		private void RPC_Destroy(long sender)
		{
			if (destroyed || netView == null || !netView.IsOwner())
			{
				return;
			}

			destroyed = true;
			SuppressDrops = true;
			Piece piece = GetComponent<Piece>();
			if (piece != null)
			{
				piece.m_resources = Array.Empty<Piece.Requirement>();
			}

			if (ZNetScene.instance != null)
			{
				ZNetScene.instance.Destroy(gameObject);
			}
		}
	}
}
