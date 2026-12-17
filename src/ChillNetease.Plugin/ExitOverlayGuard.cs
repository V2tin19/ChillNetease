using HarmonyLib;
using UnityEngine;
using Bulbul;

namespace ChillNetease.Plugin
{
    [HarmonyPatch(typeof(ExitConfirmationUI))]
    internal static class ExitOverlayGuard
    {
        private static ExitConfirmationUI active;
        private static float resumeAt;

        internal static bool Hidden => active != null || Time.unscaledTime < resumeAt;

        [HarmonyPrefix, HarmonyPatch("Activate")]
        private static void Opening(ExitConfirmationUI __instance)
        {
            active = __instance;
            NeteaseUi.HideForExit();
            Plugin.LogInfo("[Heart] Exit confirmation opened");
        }

        [HarmonyPrefix, HarmonyPatch("Deactivate")]
        private static void Closing(ExitConfirmationUI __instance)
        {
            if (active != __instance) return;
            active = null;
            // The game clears IsActive before the close animation finishes.
            resumeAt = Time.unscaledTime + .45f;
        }
    }
}
