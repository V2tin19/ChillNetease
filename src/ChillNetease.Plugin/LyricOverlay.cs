using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace ChillNetease.Plugin
{
    internal static class LyricOverlay
    {
        static readonly Regex Stamp = new Regex(@"\[(\d{1,4}):([0-5]?\d)(?:[.:](\d{1,4}))?\]");
        static readonly GUIContent Content = new GUIContent();

        internal static bool Enabled
        {
            get => Plugin.EnableLyrics == null || Plugin.EnableLyrics.Value;
            set { if (Plugin.EnableLyrics != null) Plugin.EnableLyrics.Value = value; }
        }

        /// <summary>翻译：外语歌在当前句下方附加中文译文（与"上下句"设置同时生效）。</summary>
        internal static bool Translate
        {
            get => Plugin.LyricsBilingual == null || Plugin.LyricsBilingual.Value;
            set { if (Plugin.LyricsBilingual != null) Plugin.LyricsBilingual.Value = value; }
        }

        /// <summary>显示上一句 / 下一句（否则只显示当前句）。</summary>
        internal static bool ShowContext
        {
            get => Plugin.LyricsShowContext == null || Plugin.LyricsShowContext.Value;
            set { if (Plugin.LyricsShowContext != null) Plugin.LyricsShowContext.Value = value; }
        }

        /// <summary>字号档位 0 小 / 1 中 / 2 大。</summary>
        internal static int Size
        {
            get => Plugin.LyricsSize == null ? 1 : Mathf.Clamp(Plugin.LyricsSize.Value, 0, 2);
            set { if (Plugin.LyricsSize != null) Plugin.LyricsSize.Value = Mathf.Clamp(value, 0, 2); }
        }

        static float SizeScale => Size == 0 ? .82f : Size == 2 ? 1.22f : 1f;

        /// <summary>一首歌的歌词：原文 + 译文（译文可能为空）。</summary>
        internal sealed class LyricData
        {
            public SortedList<int,string> Lines;
            public SortedList<int,string> Trans;
        }

        internal static SortedList<int,string> Parse(string raw)
        {
            var result = new SortedList<int,string>();
            if (string.IsNullOrEmpty(raw)) return result;
            int.TryParse(Regex.Match(raw, @"(?i)\[offset:\s*([+-]?\d+)\]").Groups[1].Value, out int offset);
            foreach (var row in raw.Split('\n'))
            {
                var stamps = Stamp.Matches(row);
                if (stamps.Count == 0) continue;
                var last = stamps[stamps.Count - 1];
                var text = row.Substring(last.Index + last.Length).Trim();
                foreach (Match tag in stamps)
                {
                    var g = tag.Groups;
                    string frac = g[3].Value;
                    if (frac.Length > 3) frac = frac.Substring(0, 3);
                    int ms = (int.Parse(g[1].Value)*60 + int.Parse(g[2].Value))*1000
                        + int.Parse(frac.PadRight(3,'0')) - offset;
                    if (text.Length > 0 || !result.ContainsKey(ms)) result[ms] = text;
                }
            }
            return result;
        }

        /// <summary>
        /// 纯音乐：网易云会返回一行 "[00:00.00] 纯音乐，请欣赏" 这类占位歌词，按"无歌词"处理（回退显示歌名）。
        /// </summary>
        static bool IsInstrumentalNotice(SortedList<int,string> lines)
        {
            int textLines = 0;
            bool notice = false;
            foreach (var text in lines.Values)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                textLines++;
                if (text.Contains("纯音乐")) notice = true;
            }
            return notice && textLines <= 2;
        }

        internal static int Index(SortedList<int,string> lines, int ms)
        {
            int lo = 0, hi = lines.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (lines.Keys[mid] <= ms) lo = mid + 1;
                else hi = mid;
            }
            return lo - 1;
        }

        static long songId;
        static Task<LyricData> request;
        static GUIStyle style;
        static bool reported;
        static float retry;
        static float fetchRetryAt;
        static int fetchFailures;
        static float emptyNoticeUntil;
        static int previous = -2;
        static float changed;
        static string state;

        static void Report(string value)
        {
            if (state == value) return;
            state = value;
            Plugin.LogInfo("[Lyrics] " + value);
        }

        public static void Draw()
        {
            if (!Enabled || StoryOverlayGuard.Hidden) return;
            if (Event.current.type != EventType.Repaint || Time.unscaledTime < retry) return;
            try { Render(); }
            catch (Exception e)
            {
                retry = Time.unscaledTime + 5;
                Report(e.ToString());
            }
        }

        static void Render()
        {
            var service = MusicServicePatches.CurrentInstance;
            var song = service?.PlayingMusic;
            if (song == null || song.AudioClip == null || Plugin.Bridge == null) return;
            long id = 0;
            if (PlaylistLink.IsNetease(song)) long.TryParse(song.UUID.Substring(8), out id);
            if (id <= 0 && !MusicImporter.LyricIds.TryGetValue(song.AudioClip, out id))
            {
                Report("No NetEase ID for current clip");
                return;
            }
            if (style == null)
                style = new GUIStyle {
                    font = Font.CreateDynamicFontFromOSFont(new[]{"Microsoft YaHei UI","Microsoft YaHei","Yu Gothic","Segoe UI"},24),
                    alignment = TextAnchor.MiddleCenter, wordWrap = false, richText = false,
                    clipping = TextClipping.Clip
                };
            if (id != songId)
            {
                songId = id;
                request = null;
                previous = -2;
                reported = false;
                fetchFailures = 0;
                fetchRetryAt = 0;
                emptyNoticeUntil = 0;
            }
            if (request == null && Time.unscaledTime >= fetchRetryAt)
            {
                long targetId = id;
                Report("Request " + targetId);
                request = Task.Run(() =>
                {
                    // 桥接约定：失败（返回 false）→ 抛出，走下面的重试；成功但为空 = 这首歌确实没有歌词
                    if (!Plugin.Bridge.TryGetSongLyrics(targetId, out var lrc, out var tlyric))
                        throw new Exception("歌词请求失败: " + (Plugin.Bridge.LastError() ?? "unknown"));
                    var parsed = Parse(lrc);
                    if (IsInstrumentalNotice(parsed)) parsed = new SortedList<int,string>();
                    return new LyricData { Lines = parsed, Trans = Parse(tlyric) };
                });
            }
            if (request == null)
            {
                if (Time.unscaledTime < emptyNoticeUntil) Label("歌词加载失败，稍后重试",0,false);
                else if (!string.IsNullOrWhiteSpace(song.Title)) Label(song.Title,0,true);
                return;
            }
            if (!request.IsCompleted) { Label("正在加载歌词…",0,false); return; }
            if (request.IsFaulted)
            {
                Report(request.Exception.GetBaseException().Message);
                if (fetchFailures < 3)
                {
                    fetchFailures++;
                    fetchRetryAt = Time.unscaledTime + 15f;
                    request = null;
                    emptyNoticeUntil = Time.unscaledTime + 3.5f;
                }
                if (Time.unscaledTime < emptyNoticeUntil) Label("歌词加载失败，稍后重试",0,false);
                else if (!string.IsNullOrWhiteSpace(song.Title)) Label(song.Title,0,true);
                return;
            }
            var data = request.Result;
            if (data?.Lines == null || data.Lines.Count == 0)
            {
                if (!reported)
                {
                    Report("No timed lyrics for " + id);
                    reported = true;
                    emptyNoticeUntil = Time.unscaledTime + 3.5f;
                }
                if (!string.IsNullOrWhiteSpace(song.Title)) Label(song.Title,0,true);
                else if (Time.unscaledTime < emptyNoticeUntil) Label("暂无同步歌词",0,false);
                return;
            }
            var lines = data.Lines;
            int ms = (int)(service.GetCurrentMusicProgress() * song.AudioClip.length * 1000);
            int current = Index(lines,ms);
            if (!reported)
            {
                Report("Loaded " + lines.Count + " timestamps (" + (data.Trans?.Count ?? 0) + " translated), position " + ms + " ms");
                reported = true;
            }

            // 排版按"整首歌有没有翻译"决定，不按当前句：部分句子没有译文（空行 / "//"）时
            // 只是译文那行留空，原文位置不变，避免逐句在两种排版间跳动。
            bool showTrans = Translate && data.Trans != null && data.Trans.Count > 0;
            bool context = ShowContext;
            string trans = showTrans && current >= 0 ? TranslationAt(data.Trans, lines.Keys[current]) : null;

            if (current != previous)
            {
                changed = previous >= 0 && current == previous+1 ? Time.unscaledTime : -1;
                previous = current;
            }
            float s = 1 - Mathf.SmoothStep(0,1,(Time.unscaledTime-changed)/.28f); // 换句动画进度：1 → 0

            // 上下句 + 无翻译：三行等距，整体上滚一行（原有动画）
            if (context && !showTrans)
            {
                for (int i=-1; i<=1; ++i)
                {
                    int k = current+i;
                    if (k>=0 && k<lines.Count) Label(lines.Values[k],i+s,i==0);
                }
                return;
            }

            if (current < 0) return; // 前奏：还没到第一句

            // 其余排版行距不均，整体滚动会让某些行跳位；改为整块轻微上浮 + 淡入
            float d = s * .25f, fade = 1 - s * .7f;
            if (showTrans)
            {
                // 有翻译：[上一句] / 当前句 / 当前句译文 / [下一句]
                if (context && current - 1 >= 0) Label(lines.Values[current - 1], -1.35f + d, false, .72f * fade);
                Label(lines.Values[current], -.35f + d, true, fade);
                if (trans != null) Label(trans, .52f + d, false, .92f * fade);
                if (context && current + 1 < lines.Count) Label(lines.Values[current + 1], 1.35f + d, false, .72f * fade);
                return;
            }
            // 不显示上下句、无翻译：只画当前句
            Label(lines.Values[current], d, true, fade);
        }

        /// <summary>
        /// 找与原文时间戳对应的译文：网易云译文时间戳与原文基本一致，允许 ±150ms 误差；
        /// 空行或 "//"（网易云对无需翻译行的占位）视为没有译文。
        /// </summary>
        static string TranslationAt(SortedList<int,string> trans, int key)
        {
            const int Tolerance = 150;
            int i = Index(trans, key + Tolerance);
            if (i < 0 || key - trans.Keys[i] > Tolerance) return null;
            var text = trans.Values[i];
            if (string.IsNullOrWhiteSpace(text) || text.Trim() == "//") return null;
            return text;
        }

        static void Label(string text,float row,bool active,float alpha=-1f)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            float h=Screen.height, w=Screen.width;
            float scale=SizeScale;
            float step=Mathf.Round(Mathf.Max(22,h*.034f*scale));
            float bw=Mathf.Round(w*.76f);
            float bx=Mathf.Round((w-bw)*.5f);
            float by=Mathf.Round(h*.807f+(row-.5f)*step);
            var box=new Rect(bx,by,bw,step);
            style.fontStyle=FontStyle.Normal;
            style.fontSize=Mathf.Clamp(Mathf.RoundToInt(h*(active?.023f:.0175f)*scale),13,64);
            Content.text = text;
            float width=style.CalcSize(Content).x;
            if(width>box.width) style.fontSize=Mathf.Max(10,(int)(style.fontSize*box.width/width));
            float textAlpha = alpha >= 0f ? alpha : (active ? 1f : .72f);
            var shadow=new Rect(box.x, box.y+2f, box.width, box.height);
            style.normal.textColor=new Color(0f,0f,0f,textAlpha*.75f);
            GUI.Label(shadow,Content,style);
            style.normal.textColor=new Color(1f,1f,1f,textAlpha);
            GUI.Label(box,Content,style);
        }
    }
}
