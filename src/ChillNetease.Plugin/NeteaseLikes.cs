using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 「喜欢」与「收藏到歌单」。
    /// - 喜欢：F6 歌曲行尾的 ♥ 与游戏播放列表里的星星双向同步。
    ///   ♥ → 网易云 + 星星：ToggleLike（直接调网易云，乐观更新本地集合与 Favorite 位）。
    ///   星星 → 网易云：NeteaseFavoriteSync（Register/UnregisterFavoriteMusic 补丁）。
    ///   网易云 → 星星：按账号定期拉「我喜欢」id 列表，给注入曲目打/去 Favorite 位（PlaylistLink.ApplyLikedFlags）。
    /// - 收藏到歌单：F6 歌曲 / 搜索结果行上右键，面板内弹出自建歌单列表。
    /// </summary>
    public static partial class NeteaseUi
    {
        // ---------------- 「我喜欢」状态（驱动游戏星星） ----------------

        private static long _likesUser;
        private static bool _likesLoading;
        private static int _likesVersion;
        private static float _likesNextFetch;

        /// <summary>该歌曲是否在网易云「我喜欢」里（主线程调用）。</summary>
        internal static bool IsLiked(long songId) => _likedIds.Contains(songId);

        /// <summary>立即重新拉取「我喜欢」（星星同步成功后调用；主线程）。</summary>
        internal static void RefreshLikes()
        {
            _likesVersion++;
            _likesLoading = false;
            _likesNextFetch = 0;
        }

        /// <summary>每帧：账号切换时清空；到点就后台拉一次（成功 5 分钟一次，失败 30 秒后重试）。</summary>
        private static void TickLikes()
        {
            long uid = Plugin.Bridge?.IsLoggedIn == true ? Plugin.OwnUserId : 0;
            if (uid != _likesUser)
            {
                _likesUser = uid;
                _likedIds.Clear();
                _likesLoaded = false;
                _likePending.Clear();
                PlaylistLink.ApplyLikedFlags(_likedIds);
                CloseCollectMenu();
                RefreshLikes();
            }
            if (uid <= 0 || _likesLoading || Time.unscaledTime < _likesNextFetch) return;

            int version = ++_likesVersion;
            _likesLoading = true;
            Task.Run(() => Plugin.Bridge.GetHeartIds()).ContinueWith(t =>
            {
                var ids = t.IsFaulted ? null : t.Result;
                if (t.IsFaulted) Plugin.LogWarn("[Likes] " + t.Exception.GetBaseException().Message);
                RunOnMain(() =>
                {
                    if (version != _likesVersion || uid != _likesUser) return;
                    _likesLoading = false;
                    _likesNextFetch = Time.unscaledTime + (ids == null ? 30f : 300f);
                    if (ids == null) return;
                    _likedIds.Clear();
                    _likedIds.UnionWith(ids);
                    _likesLoaded = true;
                    PlaylistLink.ApplyLikedFlags(_likedIds);
                });
            });
        }

        // ---------------- F6 歌曲行尾的 ♥（与游戏星星双向同步） ----------------

        private static bool _likesLoaded;   // 当前账号的「我喜欢」至少成功拉取过一次
        private static readonly HashSet<long> _likePending = new HashSet<long>();
        private static Texture2D _heartFill, _heartLine;
        private static readonly Color ColHeart = new Color(0.94f, 0.36f, 0.40f);

        /// <summary>歌曲行最右侧的红心热区。</summary>
        private static Rect RHeart(Rect row) => new Rect(row.xMax - 34f, row.y, 30f, row.height);
        private const float HeartSlotW = 30f;

        /// <summary>画行尾红心：已喜欢 = 实心红；未喜欢 = 空心灰（悬停提亮）；请求中半透明。「我喜欢」还没拉到时不画。</summary>
        private static void DrawHeart(Rect row, SongInfo song)
        {
            if (!_likesLoaded || song == null) return;
            EnsureHeartTextures();
            var slot = RHeart(row);
            bool liked = _likedIds.Contains(song.Id);
            bool hot = Hover(slot);
            float size = 14f;
            var r = new Rect(Mathf.Round(slot.center.x - size / 2f), Mathf.Round(slot.center.y - size / 2f), size, size);
            var prev = GUI.color;
            Color c = liked ? ColHeart : hot ? ColText : ColFaint;
            if (_likePending.Contains(song.Id)) c.a *= 0.45f;
            GUI.color = c;
            GUI.DrawTexture(r, liked ? _heartFill : _heartLine, ScaleMode.StretchToFill, true);
            GUI.color = prev;
        }

        /// <summary>点行尾红心：乐观更新 → 后台调网易云；失败回滚并提示。</summary>
        private static void ToggleLike(SongInfo song)
        {
            if (song == null || song.Id <= 0 || !_likesLoaded || Plugin.Bridge == null) return;
            long id = song.Id;
            if (!_likePending.Add(id)) return; // 上一次还没返回
            bool like = !_likedIds.Contains(id);
            SetLikedLocal(id, like);
            // 作废正在进行的整表拉取，避免它带着旧数据回来把刚点的红心又覆盖掉
            _likesVersion++;
            _likesLoading = false;
            _likesNextFetch = Mathf.Max(_likesNextFetch, Time.unscaledTime + 10f);
            long uid = _likesUser;
            var bridge = Plugin.Bridge;
            Task.Run(() =>
            {
                bool ok = false;
                string err = null;
                try { ok = bridge.SetLike(id, like); if (!ok) err = bridge.LastError(); }
                catch (Exception ex) { err = ex.Message; }
                Plugin.LogInfo($"[Likes] F6 {(like ? "like" : "unlike")} {id}: {(ok ? "ok" : "failed " + err)}");
                RunOnMain(() =>
                {
                    _likePending.Remove(id);
                    if (uid != _likesUser) return; // 期间切换了账号
                    if (ok)
                    {
                        ShowToast(like ? "已喜欢" : "已取消喜欢");
                        return;
                    }
                    SetLikedLocal(id, !like);
                    ShowToast((like ? "喜欢失败" : "取消喜欢失败") + "，请稍后重试");
                });
            });
        }

        /// <summary>改本地「我喜欢」集合，并同步游戏星星（Favorite 位，只改内存）。</summary>
        private static void SetLikedLocal(long id, bool liked)
        {
            if (liked) _likedIds.Add(id); else _likedIds.Remove(id);
            PlaylistLink.ApplyLikedFlags(_likedIds);
        }

        private static void EnsureHeartTextures()
        {
            if (_heartFill != null && _heartLine != null) return;
            _heartFill = BuildHeartTexture(false);
            _heartLine = BuildHeartTexture(true);
        }

        /// <summary>
        /// 白色红心贴图（用 GUI.color 着色）。隐式曲线 (x²+y²−1)³ − x²y³ ≤ 0，4×4 超采样抗锯齿；
        /// 空心 = 外轮廓减去按中心缩小的内轮廓。
        /// </summary>
        private static Texture2D BuildHeartTexture(bool outline)
        {
            const int n = 64, ss = 4;
            const float inner = 0.70f, cy = 0.12f;
            bool Inside(float x, float y)
            {
                float a = x * x + y * y - 1f;
                return a * a * a - x * x * y * y * y <= 0f;
            }
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, true)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.HideAndDontSave,
            };
            var px = new Color[n * n];
            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    int hit = 0;
                    for (int sy = 0; sy < ss; sy++)
                    {
                        for (int sx = 0; sx < ss; sx++)
                        {
                            // 纹理第 0 行在底部，y 向上，和曲线坐标一致
                            float x = ((i + (sx + 0.5f) / ss) / n) * 2.6f - 1.3f;
                            float y = ((j + (sy + 0.5f) / ss) / n) * 2.6f - 1.22f;
                            if (!Inside(x, y)) continue;
                            if (outline && Inside(x / inner, (y - cy) / inner + cy)) continue;
                            hit++;
                        }
                    }
                    px[j * n + i] = new Color(1f, 1f, 1f, hit / (float)(ss * ss));
                }
            }
            tex.SetPixels(px);
            tex.Apply(true);
            return tex;
        }

        // ---------------- 右键「收藏到歌单」菜单 ----------------

        private static bool _collectOpen;
        private static SongInfo _collectSong;
        private static readonly List<PlaylistInfo> _collectChoices = new List<PlaylistInfo>();
        private static int _collectScroll;
        private static Vector2 _collectAnchor;
        private static bool _collectBusy;
        private const int CollectVisibleRows = 8;
        private const float CollectRowH = 28f;
        private const float CollectHeaderH = 30f;

        private static void CloseCollectMenu()
        {
            _collectOpen = false;
            _collectSong = null;
            _collectChoices.Clear();
        }

        /// <summary>在歌曲行上右键：弹出自建歌单列表（排除「我喜欢的音乐」）。</summary>
        private static void OpenCollectMenu(SongInfo song, Vector2 at)
        {
            if (song == null || song.Id <= 0) return;
            long uid = Plugin.Bridge?.IsLoggedIn == true ? Plugin.OwnUserId : 0;
            if (uid <= 0) { ShowToast("请先登录网易云"); return; }
            if (_collectBusy) { ShowToast("正在收藏，请稍候…"); return; }

            _collectChoices.Clear();
            lock (_mine)
            {
                // 优先按 specialType==5 精确识别「我喜欢的音乐」；
                // 旧版桥接 DLL 不返回 specialType 时，退回"跳过第一个自建歌单"（接口惯例它排第一）
                bool hasSpecialType = false;
                foreach (var pl in _mine) if (pl.SpecialType == 5) { hasSpecialType = true; break; }
                bool skippedFirst = false;
                foreach (var pl in _mine)
                {
                    if (pl.CreatorId != uid || !pl.IsMine || pl.Id <= 0 || string.IsNullOrEmpty(pl.Name)) continue;
                    if (hasSpecialType) { if (pl.SpecialType == 5) continue; }
                    else if (!skippedFirst) { skippedFirst = true; continue; }
                    _collectChoices.Add(pl);
                }
            }
            if (_collectChoices.Count == 0) { ShowToast("暂无可添加的自建歌单"); return; }

            _menuOpen = false;
            _collectSong = song;
            _collectScroll = 0;
            _collectAnchor = at;
            _collectOpen = true;
        }

        private static int CollectRows => Mathf.Min(CollectVisibleRows, _collectChoices.Count);

        private static Rect RCollect()
        {
            float w = 220f;
            float h = CollectHeaderH + CollectRows * CollectRowH + 8f;
            float x = Mathf.Clamp(_collectAnchor.x - w / 2f, Wx + 8f, Wx + Ww - w - 8f);
            float y = Mathf.Clamp(_collectAnchor.y + 6f, Wy + 50f, Wy + Wh - FooterH - h - 4f);
            return new Rect(x, y, w, h);
        }

        private static Rect RCollectItem(int visibleIndex)
        {
            var r = RCollect();
            return new Rect(r.x + 4f, r.y + CollectHeaderH + visibleIndex * CollectRowH, r.width - 8f, CollectRowH);
        }

        private static void DrawCollectMenu()
        {
            if (!_collectOpen) return;
            var r = RCollect();
            GUI.Box(r, GUIContent.none, _menuBg);
            _smallStyle.normal.textColor = ColFaint;
            string title = "收藏到歌单：" + Truncate(_collectSong?.Name ?? "", 9);
            if (_collectChoices.Count > CollectVisibleRows)
                title += $"  {_collectScroll + 1}-{_collectScroll + CollectRows}/{_collectChoices.Count}";
            GUI.Label(new Rect(r.x + 14f, r.y + 4f, r.width - 20f, CollectHeaderH - 6f), title, _smallStyle);
            for (int i = 0; i < CollectRows; i++)
            {
                int k = _collectScroll + i;
                if (k >= _collectChoices.Count) break;
                var item = RCollectItem(i);
                bool hot = Hover(item);
                if (hot) GUI.Box(item, GUIContent.none, _hoverBg);
                _rowStyle.normal.textColor = hot ? ColText : ColSub;
                GUI.Label(new Rect(item.x + 10f, item.y, item.width - 14f, item.height), _collectChoices[k].Name, _rowStyle);
            }
        }

        /// <summary>菜单打开时的滚轮：返回 true = 已处理。</summary>
        private static bool ScrollCollectMenu(Vector2 p, int dir)
        {
            if (!_collectOpen || !RCollect().Contains(p)) return false;
            int max = Mathf.Max(0, _collectChoices.Count - CollectVisibleRows);
            _collectScroll = Mathf.Clamp(_collectScroll + dir, 0, max);
            return true;
        }

        /// <summary>菜单打开时的左键：点歌单 = 收藏；点其他地方 = 收起（这一击不再穿透）。</summary>
        private static void HandleCollectClick(Vector2 p)
        {
            for (int i = 0; i < CollectRows; i++)
            {
                int k = _collectScroll + i;
                if (k < _collectChoices.Count && RCollectItem(i).Contains(p))
                {
                    SubmitCollect(_collectSong, _collectChoices[k]);
                    break;
                }
            }
            CloseCollectMenu();
        }

        private static void SubmitCollect(SongInfo song, PlaylistInfo target)
        {
            if (song == null || target == null) return;
            long user = Plugin.OwnUserId;
            _collectBusy = true;
            Task.Run(() =>
            {
                if (Plugin.OwnUserId != user || Plugin.Bridge == null || !Plugin.Bridge.IsLoggedIn) return 301;
                try { return Plugin.Bridge.AddToPlaylist(user, target.Id, song.Id); }
                catch (EntryPointNotFoundException) { return -2; } // 旧版 ChillNetease.dll 没有该导出
            }).ContinueWith(t =>
            {
                int code = t.IsFaulted ? -1 : t.Result;
                if (t.IsFaulted) Plugin.LogWarn("[Collect] " + t.Exception.GetBaseException().Message);
                Plugin.LogInfo($"[Collect] {song.Name} → {target.Name}: code={code}");
                RunOnMain(() =>
                {
                    _collectBusy = false;
                    ShowToast(code == 200 ? $"已收藏到「{Truncate(target.Name, 12)}」"
                        : code == -2 ? "请同时更新 ChillNetease.dll"
                        : code == 301 ? "登录已失效，请重新登录"
                        : code == 502 ? "这首歌已经在该歌单里了"
                        : "收藏失败，请重试");
                });
            });
        }

        /// <summary>F6 歌曲/搜索视图中，指定行对应的歌曲（无则 null）。</summary>
        private static SongInfo SongAtRow(int idx)
        {
            if (_view == View.Songs)
            {
                lock (_songs) return idx >= 0 && idx < _songs.Count ? _songs[idx] : null;
            }
            if (_view == View.Search && !_importingLink)
            {
                return idx >= 0 && idx < _searchResults.Count ? _searchResults[idx] : null;
            }
            return null;
        }

        /// <summary>右键：落在歌曲行上 → 打开收藏菜单；菜单已开 → 收起。</summary>
        private static void HandleRightClick(Vector2 p)
        {
            if (_collectOpen) { CloseCollectMenu(); return; }
            if (!WindowRect.Contains(p)) return;
            if (_view != View.Songs && _view != View.Search) return;
            float rowsTop = ListTop();
            if (p.y < rowsTop || p.y >= ListBottom()) return;
            int row = (int)((p.y - rowsTop) / LineH);
            if (row < 0 || row >= ListVisibleLines()) return;
            var song = SongAtRow(_scrollOffset + row);
            if (song == null) return;
            _selected = _scrollOffset + row;
            OpenCollectMenu(song, p);
        }
    }
}
