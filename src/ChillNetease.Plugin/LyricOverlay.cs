using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace ChillNetease.Plugin
{
    internal static class LyricOverlay
    {
        static readonly Regex Stamp = new Regex(@"\[(\d{1,4}):([0-5]?\d)(?:[.:](\d{1,3}))?\]");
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
                    int ms = (int.Parse(g[1].Value)*60 + int.Parse(g[2].Value))*1000
                        + int.Parse(g[3].Value.PadRight(3,'0')) - offset;
                    if (text.Length > 0 || !result.ContainsKey(ms)) result[ms] = text;
                }
            }
            return result;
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
        static Task<SortedList<int,string>> request;
        static GUIStyle style;
        static bool reported;
        static float retry;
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
            if (id != songId || request == null)
            {
                songId = id;
                previous = -2;
                reported = false;
                Report("Request " + id);
                request = Task.Run(() =>
                {
                    var raw = Plugin.Bridge.GetSongLyric(id);
                    return Parse(raw);
                });
            }
            if (!request.IsCompleted) { Label("正在加载歌词…",0,false); return; }
            if (request.IsFaulted || request.Result.Count == 0)
            {
                Report(request.IsFaulted ? request.Exception.GetBaseException().Message : "No timed lyrics for " + id);
                Label("暂无同步歌词",0,false);
                return;
            }
            var lines = request.Result;
            int ms = (int)(service.GetCurrentMusicProgress() * song.AudioClip.length * 1000);
            int current = Index(lines,ms);
            if (!reported)
            {
                Report("Loaded " + lines.Count + " timestamps, position " + ms + " ms");
                reported = true;
            }
            if (current != previous)
            {
                changed = previous >= 0 && current == previous+1 ? Time.unscaledTime : -1;
                previous = current;
            }
            float slide = 1 - Mathf.SmoothStep(0,1,(Time.unscaledTime-changed)/.28f);
            for (int i=-1; i<=1; ++i)
            {
                int k = current+i;
                if (k>=0 && k<lines.Count) Label(lines.Values[k],i+slide,i==0);
            }
        }

        static void Label(string text,float row,bool active)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            float h=Screen.height, w=Screen.width;
            float step=Mathf.Max(21,h*.033f);
            var box=new Rect(w*.12f,h*.807f+(row-.5f)*step,w*.76f,step);
            style.fontSize=Mathf.Clamp(Mathf.RoundToInt(h*(active?.023f:.017f)),13,52);
            float width=style.CalcSize(new GUIContent(text)).x;
            if(width>box.width) style.fontSize=Mathf.Max(10,(int)(style.fontSize*box.width/width));
            var shadow=box;
            shadow.y+=2;
            style.normal.textColor=Color.black;
            GUI.Label(shadow,text,style);
            style.normal.textColor=new Color(1,1,1,active?1:.72f);
            GUI.Label(box,text,style);
        }
    }
}
