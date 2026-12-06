using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using VikingRevival;
using VikingRevival.Core;
using static ItemDrop;

namespace VikingRevivalAutoRevive
{
	[BepInPlugin("com.vikingrevival.autorevive", "Viking Revival Auto Revive", "1.3.2")]
	[BepInDependency("com.vikingrevival", "1.1.2")]
	public sealed class AutoRevivePlugin : BaseUnityPlugin
	{
		internal static AutoRevivePlugin Instance;
		internal static ManualLogSource ModLogger;
		internal static string RemainingNearbyText = "";

		internal static readonly HashSet<long> RevivedTargetIdsThisSleep = new HashSet<long>();
		internal static readonly HashSet<string> RevivedEventsThisSleep = new HashSet<string>();

		private Harmony harmony;

		private void Awake()
		{
			Instance = this;
			ModLogger = Logger;
			ResetSleepMemory();
			harmony = new Harmony("com.vikingrevival.autorevive");
			harmony.PatchAll(typeof(AutoRevivePlugin).Assembly);
		}

		private void OnDestroy()
		{
			ResetSleepMemory();
			if (harmony != null)
			{
				harmony.UnpatchSelf();
			}
			ModLogger = null;
			Instance = null;
		}

		internal static void ResetSleepMemory()
		{
			RevivedTargetIdsThisSleep.Clear();
			RevivedEventsThisSleep.Clear();
		}

		internal static bool AlreadyRevivedInSleep(long targetId, string evt)
		{
			if (targetId != 0L && RevivedTargetIdsThisSleep.Contains(targetId))
			{
				return true;
			}
			if (!string.IsNullOrEmpty(evt) && RevivedEventsThisSleep.Contains(evt))
			{
				return true;
			}
			return false;
		}

		internal static void MarkRevivedInSleep(long targetId, string evt)
		{
			if (targetId != 0L)
			{
				RevivedTargetIdsThisSleep.Add(targetId);
			}
			if (!string.IsNullOrEmpty(evt))
			{
				RevivedEventsThisSleep.Add(evt);
			}
		}
	}

	[HarmonyPatch(typeof(Game), "SleepStart")]
	internal static class SleepCycleResetPatch
	{
		private static void Prefix()
		{
			AutoRevivePlugin.ResetSleepMemory();
		}
	}

	[HarmonyPatch(typeof(RevivalEngine), "Commit")]
	internal static class CommitMemoryPatch
	{
		private static void Postfix(RevivalEngine __instance, string id, bool __result)
		{
			if (!__result || __instance == null || string.IsNullOrEmpty(id))
			{
				return;
			}

			if (__instance.Attempts.TryGetValue(id, out Attempt attempt) && attempt != null)
			{
				AutoRevivePlugin.MarkRevivedInSleep(attempt.Target, attempt.Event);
			}
		}
	}

	[HarmonyPatch(typeof(Plugin), "Holding")]
	internal static class AutoReviveHoldingPatch
	{
		private static readonly FieldInfo ViewField = AccessTools.Field(typeof(Plugin), "View");
		private static readonly FieldInfo RulesField = AccessTools.Field(typeof(Plugin), "Rules");
		private static readonly FieldInfo SelectedField = AccessTools.Field(typeof(Plugin), "selected");
		private static readonly FieldInfo HeldAttemptField = AccessTools.Field(typeof(Plugin), "heldAttempt");
		private static readonly FieldInfo ReviveKeyField = AccessTools.Field(typeof(Plugin), "reviveKey");

		private static readonly MethodInfo LockedPlayerMethod = AccessTools.Method(typeof(Plugin), "Locked", new Type[] { typeof(Player) });
		private static readonly MethodInfo InputAvailableMethod = AccessTools.Method(typeof(Plugin), "InputAvailable", Type.EmptyTypes);
		private static readonly MethodInfo NearbyMethod = AccessTools.Method(typeof(Plugin), "Nearby", new Type[] { typeof(Player) });
		private static readonly MethodInfo IdMethod = AccessTools.Method(typeof(Plugin), "Id", new Type[] { typeof(Player) });
		private static readonly MethodInfo StateMethod = AccessTools.Method(typeof(Plugin), "State", new Type[] { typeof(long) });
		private static readonly MethodInfo FindMeadMethod = AccessTools.Method(typeof(Plugin), "FindMead", new Type[] { typeof(Player), typeof(Tier) });

		private static readonly Tier[] MeadOrder = new Tier[]
		{
			Tier.Minor,
			Tier.Medium,
			Tier.Major
		};

		private static void Prefix(Plugin __instance, ref bool __result, ref bool __state)
		{
			__state = false;

			Player p = Player.m_localPlayer;
			if (__instance == null || p == null || p.IsDead() || ViewField == null || RulesField == null)
			{
				return;
			}

			if (LockedPlayerMethod != null && (bool)LockedPlayerMethod.Invoke(__instance, new object[] { p }))
			{
				return;
			}

			if (InputAvailableMethod != null && !(bool)InputAvailableMethod.Invoke(__instance, null))
			{
				return;
			}

			Snapshot view = ViewField.GetValue(__instance) as Snapshot;
			Rules rules = RulesField.GetValue(__instance) as Rules;
			if (view == null || rules == null)
			{
				return;
			}

			Player targetPlayer = NearbyMethod?.Invoke(__instance, new object[] { p }) as Player;
			if (targetPlayer == null)
			{
				return;
			}

			long targetId = IdMethod != null ? (long)IdMethod.Invoke(null, new object[] { targetPlayer }) : 0L;
			PlayerState targetState = StateMethod != null ? StateMethod.Invoke(__instance, new object[] { targetId }) as PlayerState : null;
			if (targetState == null || string.IsNullOrEmpty(targetState.Event) || targetState.Life != Life.Downed)
			{
				return;
			}

			if (AutoRevivePlugin.AlreadyRevivedInSleep(targetId, targetState.Event))
			{
				return;
			}

			string heldAttempt = HeldAttemptField?.GetValue(__instance) as string ?? "";
			bool hasEscrow = p.m_customData != null && p.m_customData.ContainsKey("VikingRevival.escrow");
			Tier selected = SelectedField != null ? (Tier)SelectedField.GetValue(__instance) : Tier.Minor;

			if (!hasEscrow && string.IsNullOrEmpty(heldAttempt))
			{
				bool currentValid = selected != Tier.None && FindMeadMethod?.Invoke(__instance, new object[] { p, selected }) != null;
				if (!currentValid)
				{
					bool found = false;
					for (int i = 0; i < MeadOrder.Length; i++)
					{
						Tier candidate = MeadOrder[i];
						if (FindMeadMethod?.Invoke(__instance, new object[] { p, candidate }) != null)
						{
							selected = candidate;
							SelectedField?.SetValue(__instance, selected);
							found = true;
							break;
						}
					}

					if (!found)
					{
						return;
					}
				}
			}

			__state = true;
		}

		private static void Postfix(Plugin __instance, ref bool __result, bool __state)
		{
			if (__state)
			{
				__result = true;
			}
			else if (__instance != null && ReviveKeyField != null)
			{
				ConfigEntry<KeyboardShortcut> shortcutEntry = ReviveKeyField.GetValue(__instance) as ConfigEntry<KeyboardShortcut>;
				if (shortcutEntry != null)
				{
					KeyboardShortcut shortcut = shortcutEntry.Value;
					if (shortcut.IsPressed())
					{
						__result = true;
					}
				}
			}
		}
	}

	[HarmonyPatch(typeof(Plugin), "UpdateReviveInput")]
	internal static class AutoReviveHudStatusPatch
	{
		private static readonly FieldInfo ViewField = AccessTools.Field(typeof(Plugin), "View");
		private static readonly FieldInfo RulesField = AccessTools.Field(typeof(Plugin), "Rules");
		private static readonly FieldInfo HeldAttemptField = AccessTools.Field(typeof(Plugin), "heldAttempt");
		private static readonly PropertyInfo NowProperty = AccessTools.Property(typeof(Plugin), "Now");
		private static readonly MethodInfo NearbyMethod = AccessTools.Method(typeof(Plugin), "Nearby", new Type[] { typeof(Player) });
		private static readonly MethodInfo IdMethod = AccessTools.Method(typeof(Plugin), "Id", new Type[] { typeof(Player) });
		private static readonly MethodInfo StateMethod = AccessTools.Method(typeof(Plugin), "State", new Type[] { typeof(long) });

		private static void Postfix(Plugin __instance, Player p)
		{
			AutoRevivePlugin.RemainingNearbyText = "";

			if (__instance == null || p == null || ViewField == null || RulesField == null || NowProperty == null)
			{
				return;
			}

			Snapshot view = ViewField.GetValue(__instance) as Snapshot;
			Rules rules = RulesField.GetValue(__instance) as Rules;
			if (view == null || rules == null)
			{
				return;
			}

			Player targetPlayer = NearbyMethod?.Invoke(__instance, new object[] { p }) as Player;
			if (targetPlayer == null)
			{
				return;
			}

			long targetId = IdMethod != null ? (long)IdMethod.Invoke(null, new object[] { targetPlayer }) : 0L;
			PlayerState targetState = StateMethod != null ? StateMethod.Invoke(__instance, new object[] { targetId }) as PlayerState : null;
			if (targetState != null && AutoRevivePlugin.AlreadyRevivedInSleep(targetId, targetState.Event))
			{
				AutoRevivePlugin.RemainingNearbyText = "Ebben az alvásban már felélesztve (1/1)";
				return;
			}

			string heldAttempt = HeldAttemptField?.GetValue(__instance) as string ?? "";
			if (string.IsNullOrEmpty(heldAttempt))
			{
				return;
			}

			Attempt activeAttempt = view.Attempts?.FirstOrDefault(x => x.Id == heldAttempt && RevivalEngine.Active(x));
			if (activeAttempt != null)
			{
				double now = (double)NowProperty.GetValue(__instance);
				double totalSeconds = rules.Seconds(activeAttempt.Tier);
				double remainingSeconds = Math.Max(0.0, totalSeconds - (now - activeAttempt.Started));
				int roundedSec = (int)Math.Ceiling(remainingSeconds);
				AutoRevivePlugin.RemainingNearbyText = $"Maradj a közelben: {roundedSec} mp hátra";
			}
		}
	}

	[HarmonyPatch]
	internal static class RemainingNearbyHudPatch
	{
		private static FieldInfo rescueTextField;

		private static MethodBase TargetMethod()
		{
			Type nativeInterfaceType = AccessTools.Inner(typeof(Plugin), "NativeInterface");
			rescueTextField = AccessTools.Field(nativeInterfaceType, "rescueText");
			return AccessTools.Method(nativeInterfaceType, "Tick", Type.EmptyTypes);
		}

		private static void Postfix(object __instance)
		{
			if (string.IsNullOrEmpty(AutoRevivePlugin.RemainingNearbyText) || __instance == null || rescueTextField == null)
			{
				return;
			}

			Text rescueText = rescueTextField.GetValue(__instance) as Text;
			if (rescueText != null && rescueText.gameObject.activeInHierarchy)
			{
				rescueText.text = rescueText.text + "\n" + AutoRevivePlugin.RemainingNearbyText;
			}
		}
	}
}