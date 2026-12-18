using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 剧情 / 对话期间隐藏歌词浮层。
    /// 游戏里所有对话（主线剧情、点女主的反应、语音文本）都走 IStorySystemUI.Begin → Finish，
    /// 所以 patch 实现类的这两个方法即可。兜底：记录的 UI 对象被销毁或失活时视为剧情已结束，
    /// 避免某条结束路径没走 Finish 时歌词永久消失。
    /// </summary>
    internal static class StoryOverlayGuard
    {
        private static MonoBehaviour active;
        private static float resumeAt;
        private static float beganAt;
        private static GameObject mainText, normalText; // Begin 时按类型激活其一的两个文本容器

        internal static bool Hidden
        {
            get
            {
                if (active != null && !active.isActiveAndEnabled)
                {
                    active = null;
                    resumeAt = Time.unscaledTime + .4f;
                }
                // Unity 的 == 会把已销毁对象当 null；用 ReferenceEquals 区分"从没进过剧情"
                if (!ReferenceEquals(active, null) && active == null)
                {
                    active = null;
                    resumeAt = Time.unscaledTime + .4f;
                }
                // 兜底：两个文本容器都不可见（整块 UI 被关掉等）也视为剧情结束。
                // 注意主线文本容器在 Finish 后仍保持激活，所以这里只能作补充，主信号仍是 Begin/Finish。
                // Begin 后留 0.5 秒宽限，避免异步激活容器前首帧被误判为已结束。
                if (!ReferenceEquals(active, null) && Time.unscaledTime - beganAt > .5f &&
                    (mainText != null || normalText != null) &&
                    !(mainText != null && mainText.activeInHierarchy) && !(normalText != null && normalText.activeInHierarchy))
                {
                    active = null;
                    resumeAt = Time.unscaledTime + .4f;
                }
                return !ReferenceEquals(active, null) || Time.unscaledTime < resumeAt;
            }
        }

        internal static void Install(Harmony harmony)
        {
            int patched = 0;
            foreach (var name in new[] { "Bulbul.StorySystemUI", "Bulbul.Mobile.StorySystemUIForMobile" })
            {
                try
                {
                    var type = AccessTools.TypeByName(name);
                    if (type == null) continue;
                    var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                    var begin = type.GetMethod("Begin", flags);
                    var finish = type.GetMethod("Finish", flags);
                    if (begin == null || finish == null)
                    {
                        Plugin.LogWarn("[Story] " + name + ".Begin/Finish not found");
                        continue;
                    }
                    harmony.Patch(begin, postfix: new HarmonyMethod(typeof(StoryOverlayGuard).GetMethod(nameof(Began), BindingFlags.Static | BindingFlags.NonPublic)));
                    harmony.Patch(finish, postfix: new HarmonyMethod(typeof(StoryOverlayGuard).GetMethod(nameof(Finished), BindingFlags.Static | BindingFlags.NonPublic)));
                    patched++;
                }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Story] Patch " + name + " skipped: " + ex.Message);
                }
            }
            if (patched == 0) Plugin.LogWarn("[Story] No story UI patched; lyrics will not hide during story scenes");
        }

        private static void Began(object __instance)
        {
            if (ReferenceEquals(active, null)) Plugin.LogInfo("[Story] Story text began; hiding lyrics");
            active = __instance as MonoBehaviour;
            beganAt = Time.unscaledTime;
            mainText = ReadObject(__instance, "_mainStoryTextParent");
            normalText = ReadObject(__instance, "_normalTextParent");
        }

        private static GameObject ReadObject(object instance, string field)
        {
            try { return AccessTools.Field(instance.GetType(), field)?.GetValue(instance) as GameObject; }
            catch { return null; }
        }

        private static void Finished(object __instance)
        {
            if (!ReferenceEquals(active, __instance)) return;
            active = null;
            // 对话框淡出动画期间别让歌词抢先出现
            resumeAt = Time.unscaledTime + .4f;
            Plugin.LogInfo("[Story] Story text finished; showing lyrics");
        }
    }
}
