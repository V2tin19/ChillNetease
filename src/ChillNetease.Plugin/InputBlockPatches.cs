using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 面板输入隔离：F6 面板范围内的点击/悬停完全不落到游戏世界。
    ///
    /// ★ 关键背景（IL 反编译结论，上一版方向搞反了）：
    /// 女主交互和光标变化**都不经过 UGUI 事件系统**，游戏是自建的一套射线检测：
    ///
    ///   1) Bulbul.InputController.Update()   ← 每帧
    ///        EventSystem.current.RaycastAll(evtData{mousePosition}, _currentFrameEventSystemRaycastResult)
    ///      这个 list 就是「本帧有哪些 UI 挡在鼠标下」。
    ///
    ///   2) Bulbul.FacilityClickHeroine.UpdateFacility()   ← 每帧，先调 (a) 再调 (b)
    ///      (a) UpdateHeroineClickFlag():
    ///            先置 IsClickedHeroineCurrentFrame = false
    ///            若 Input.GetMouseButtonDown(0) → Camera.main.ScreenPointToRay(mousePosition)
    ///                                          → Physics.Raycast(..., 女主层) → 结果写回该 flag
    ///      (b) ClickHeroine():
    ///            若 !GetMouseButtonDown(0) → return
    ///            若 CurrentFrameEventSystemRaycastResult.Count > 0 → return   ← 游戏自带的"有 UI 挡着"防线
    ///            若 !IsClickedHeroineCurrentFrame → return
    ///            否则继续 → 触发女主反应/对话
    ///
    ///   3) CursorService.UpdateCursor()   ← 每帧
    ///            若 CurrentFrameEventSystemRaycastResult.Count > 0 → ChangeCursorDefault(); return
    ///            否则 Physics.Raycast 女主层 → ChangeCursorTalk()（"鼠标变成可交互样子"就是这里）
    ///
    /// 所以：
    ///   ✗ v1 清空 RaycastAll 的返回值是**反效果**——Count 归零等于替游戏拆掉了
    ///     "有 UI 挡着就别点" 这道自带防线，女主反而更容易被点到。
    ///   ✓ 正确做法是往那条链路上**补一个真实的 UI 命中**。
    ///
    /// 现在的实现分两层（互相独立，任意一层单独成立都能挡住）：
    ///   A. PanelBlocker —— 跟随面板矩形的透明 UGUI 命中体（高 sortingOrder）。
    ///      被游戏自己的 EventSystem.RaycastAll 正常命中后：
    ///        · 上述两处 `Count > 0` 判断全部成立 → 女主不被点、光标保持默认、tooltip 不弹
    ///        · 被面板盖住的游戏原生 UI（原生歌单等）也拿不到点击
    ///      这一层不改游戏任何代码，纯粹复用游戏自己的逻辑，最不容易被游戏更新打破。
    ///   B. 两个 Harmony prefix —— 直接掐断入口，不依赖上层 UI 行为，双保险。
    /// </summary>
    public static class PanelBlocker
    {
        // 盖过游戏所有 Canvas。游戏自己的浮层一般也就几百，32760 足够安全且不撞 Int16 上限。
        private const int SortingOrder = 32760;

        private static GameObject _go;
        private static RectTransform _rt;
        private static bool _failed;

        /// <summary>遮挡层是否处于生效状态（供诊断日志用）。</summary>
        public static bool IsActive => _go != null && _go.activeSelf;

        /// <summary>创建遮挡层。幂等，可每帧调用（由 NeteaseUi.Tick 驱动）。</summary>
        public static void Ensure()
        {
            if (_go != null || _failed) return;
            try
            {
                _go = new GameObject("ChillNetease_InputBlocker");
                UnityEngine.Object.DontDestroyOnLoad(_go);

                var canvas = _go.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder; // 根 Canvas 直接按 sortingOrder 参与排序
                _go.AddComponent<GraphicRaycaster>();

                // ★ 命中体必须是 Canvas 的**子物体**：
                // 根 Canvas 自己的 RectTransform 由 Unity 按屏幕尺寸托管，
                // 在它身上设 sizeDelta / anchoredPosition 每帧都会被 Unity 覆盖掉，
                // 结果就是命中区永远等于整屏（或永远错位）。
                var child = new GameObject("HitArea", typeof(RectTransform));
                child.transform.SetParent(_go.transform, false);

                var img = child.AddComponent<Image>();
                // ★ 不能用纯 0 透明：GraphicRaycaster 会跳过 canvasRenderer.cull 为 true 的图元，
                // 而「全透明网格」有被判 cull 的风险。1/255 肉眼完全看不出，但一定参与渲染与命中。
                img.color = new Color(0f, 0f, 0f, 1f / 255f);
                img.raycastTarget = true;

                _rt = child.GetComponent<RectTransform>();
                _rt.anchorMin = Vector2.zero;
                _rt.anchorMax = Vector2.zero;
                _rt.pivot = Vector2.zero; // 左下角对齐：anchoredPosition 直接等于「距屏幕左下角」

                _go.SetActive(false);
                Plugin.LogInfo("[Netease] 面板输入遮挡层已创建");
            }
            catch (Exception ex)
            {
                _failed = true;
                _go = null;
                _rt = null;
                Plugin.LogWarn("[Netease] 创建面板遮挡层失败（穿透拦截将只依赖补丁）: " + ex.Message);
            }
        }

        /// <summary>每帧同步：面板开着就盖住面板矩形，关着就整体失效（游戏恢复正常交互）。</summary>
        public static void Sync(bool panelOpen, Rect panelRect)
        {
            if (_go == null) return;
            try
            {
                if (_go.activeSelf != panelOpen) _go.SetActive(panelOpen);
                if (!panelOpen || _rt == null) return;
                if (panelRect.width <= 1f || panelRect.height <= 1f) return;

                // IMGUI 坐标原点在左上、UGUI 在左下 → 换算成「距屏幕左下角」的左下角坐标。
                // 子物体 anchor 与 pivot 都是 (0,0)，所以 anchoredPosition 就是面板左下角。
                _rt.anchoredPosition = new Vector2(panelRect.x, Screen.height - panelRect.y - panelRect.height);
                _rt.sizeDelta = new Vector2(panelRect.width, panelRect.height);
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 同步遮挡层失败: " + ex.Message);
            }
        }

        // ---------------- 诊断（验证遮挡层是否真的被游戏射线命中） ----------------

        private static FieldInfo _instanceField;
        private static PropertyInfo _raycastResultProp;
        private static PropertyInfo _hitObjectProp;
        private static float _lastDiag;

        /// <summary>
        /// 每秒打一条：本帧游戏的 UI 命中数 / 命中的对象名。
        /// 面板开着时如果一直显示「命中数=0」，说明遮挡层没被 EventSystem 认到，得改方案。
        /// </summary>
        public static void Diagnose()
        {
            if (Time.unscaledTime - _lastDiag < 1f) return;
            _lastDiag = Time.unscaledTime;
            try
            {
                if (_instanceField == null)
                {
                    var t = AccessTools.TypeByName("Bulbul.InputController");
                    if (t == null) return;
                    _instanceField = t.GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _raycastResultProp = t.GetProperty("CurrentFrameEventSystemRaycastResult");
                    _hitObjectProp = t.GetProperty("CurrentFrameEventSystemRaycastHitObject");
                }
                var inst = _instanceField?.GetValue(null);
                if (inst == null)
                {
                    Plugin.LogInfo("[Netease][diag] InputController 实例为空");
                    return;
                }
                var list = _raycastResultProp?.GetValue(inst) as System.Collections.ICollection;
                var hit = _hitObjectProp?.GetValue(inst) as GameObject;
                Plugin.LogInfo($"[Netease][diag] 面板开 · 遮挡层={(IsActive ? "on" : "off")} · UI命中数={(list != null ? list.Count : -1)} · 命中对象={(hit != null ? hit.name : "<null>")}");
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease][diag] " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 女主点击判定拦截：面板范围内的帧不置位 IsClickedHeroineCurrentFrame，
    /// 同帧稍后执行的 ClickHeroine 就会因 flag 为 false 而提前返回 → 不触发女主对话。
    /// （IL 已确认 UpdateFacility 里 (a) UpdateHeroineClickFlag 先执行、(b) ClickHeroine 后执行）
    /// </summary>
    [HarmonyPatch(typeof(Bulbul.FacilityClickHeroine), "UpdateHeroineClickFlag")]
    public static class HeroineClickFlagPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Bulbul.FacilityClickHeroine __instance)
        {
            if (!NeteaseUi.IsPointerOverPanel()) return true;
            try
            {
                // 原方法第一句也是置 false，跳过它就得自己补上，
                // 否则会残留上一帧的 true，同帧的 ClickHeroine 照样触发对话
                Traverse.Create(__instance).Property("IsClickedHeroineCurrentFrame").SetValue(false);
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// 光标样式拦截：面板范围内保持游戏默认光标，不变"可对话"样式。
    /// </summary>
    [HarmonyPatch(typeof(CursorService), "UpdateCursor")]
    public static class CursorPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CursorService __instance)
        {
            if (!NeteaseUi.IsPointerOverPanel()) return true;
            try
            {
                Traverse.Create(__instance).Method("ChangeCursorDefault").GetValue();
            }
            catch { }
            return false;
        }
    }
}
