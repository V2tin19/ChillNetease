using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Bulbul;

namespace ChillNetease.Plugin
{
    internal static class ExitOverlayGuard
    {
        private static ExitConfirmationUI active;
        private static float resumeAt;
        private static float openedAt;

        internal static bool Hidden
        {
            get
            {
                // 兜底：弹窗靠动画开关、GameObject 通常一直是激活的，所以除了"对象失活"
                // 还要看游戏自己的 IsActive。万一某条关闭路径（点弹窗外面等）没走 Deactivate，
                // 也不会让插件永久处于隐藏状态（F6、输入、歌词、红心全失效）。
                // 打开后留 0.5 秒宽限，避免 Activate 还没置 IsActive 时被误判为已关闭。
                if (active != null &&
                    (!active.isActiveAndEnabled || (!active.IsActive && Time.unscaledTime - openedAt > .5f)))
                {
                    active = null;
                    resumeAt = Mathf.Max(resumeAt, Time.unscaledTime + .45f);
                }
                return active != null || Time.unscaledTime < resumeAt;
            }
        }

        internal static void Install(Harmony harmony)
        {
            try
            {
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var type = typeof(ExitConfirmationUI);
                var activate = type.GetMethod("Activate", flags);
                var deactivate = type.GetMethod("Deactivate", flags);
                if (activate == null || deactivate == null)
                {
                    Plugin.LogWarn("[Exit] ExitConfirmationUI.Activate/Deactivate not found; skip exit overlay guard");
                    return;
                }
                harmony.Patch(activate, prefix: new HarmonyMethod(typeof(ExitOverlayGuard).GetMethod(nameof(Opening), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(deactivate, prefix: new HarmonyMethod(typeof(ExitOverlayGuard).GetMethod(nameof(Closing), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Exit] Exit overlay guard patch skipped: " + ex.Message);
            }
        }

        private static void Opening(ExitConfirmationUI __instance)
        {
            active = __instance;
            openedAt = Time.unscaledTime;
            NeteaseUi.HideForExit();
            Plugin.LogInfo("[Exit] Exit confirmation opened");
        }

        private static void Closing(ExitConfirmationUI __instance)
        {
            if (active != __instance) return;
            active = null;
            // The game clears IsActive before the close animation finishes.
            resumeAt = Time.unscaledTime + .45f;
        }
    }
}
