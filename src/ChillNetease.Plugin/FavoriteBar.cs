using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace ChillNetease.Plugin
{
    public static partial class NeteaseUi
    {
        static long favUser, favSong;
        static bool favKnown, favLoading, favBusy, favDown;
        static int favVersion, favPage;
        static float favNext, favUntil, favCooldown;
        static string favNotice;
        static List<PlaylistInfo> choices;
        static GUIStyle favStyle;
        const int PageSize = 5;


        static void NotifyFav(string text)
        {
            favNotice=text;
            favUntil=Time.unscaledTime+3;
        }

        internal static void RefreshHearts()
        {
            favVersion++;
            favKnown = favLoading = false;
            favNext = 0;
        }

        static void FetchHearts()
        {
            int version=++favVersion;
            favLoading=true;
            Task.Run(() => Plugin.Bridge.GetHeartIds()).ContinueWith(t =>
            {
                var ids=t.IsFaulted ? null : t.Result;
                if(t.IsFaulted) Plugin.LogWarn("[Heart] " + t.Exception.GetBaseException().Message);
                RunOnMain(() =>
                {
                    if(version!=favVersion) return;
                    favLoading=false;
                    favNext=Time.unscaledTime+(ids==null ? 30 : 300);
                    if(ids==null) { favKnown=false; return; }
                    _likedIds.Clear();
                    _likedIds.UnionWith(ids);
                    favKnown=true;
                });
            });
        }

        static void SubmitFavorite(PlaylistInfo target)
        {
            long user=favUser, song=favSong;
            bool like=!_likedIds.Contains(song);
            if(target!=null && (!target.IsMine || target.CreatorId!=user || target.Id<=0)) return;
            favBusy=true;
            favCooldown=Time.unscaledTime+.55f;
            choices=null;
            int version=++favVersion;
            favLoading=false;
            Task.Run(() =>
            {
                if(Plugin.OwnUserId!=user || !Plugin.Bridge.IsLoggedIn) return 301;
                if(target!=null) return Plugin.Bridge.AddToPlaylist(user,target.Id,song);
                return Plugin.Bridge.SetLike(song,like) ? 200 : -1;
            }).ContinueWith(t =>
            {
                int code=t.IsFaulted ? -1 : t.Result;
                if(t.IsFaulted) Plugin.LogWarn("[Heart] "+t.Exception.GetBaseException().Message);
                RunOnMain(() =>
                {
                    if(user!=favUser) return;
                    favBusy=false;
                    if(version!=favVersion) { RefreshHearts(); return; }
                    string msg;
                    if(code!=200)
                    {
                        msg=code==301 ? "请重新登录" : code==502 ? "可能已在歌单中" : "同步失败，请重试";
                        if(target==null) RefreshHearts();
                    }
                    else if(target!=null) msg="已加入 "+Truncate(target.Name,12);
                    else
                    {
                        if(like) _likedIds.Add(song); else _likedIds.Remove(song);
                        msg=like ? "已加入我喜欢的音乐" : "已取消喜欢";
                    }
                    if(song==favSong) NotifyFav(msg);
                });
            });
        }

        static void TickFavorites()
        {
            long uid=Plugin.Bridge?.IsLoggedIn==true ? Plugin.OwnUserId : 0;
            if(uid!=favUser)
            {
                favUser=uid;
                choices=null;
                favBusy=false;
                _likedIds.Clear();
                RefreshHearts();
            }
            var music=MusicServicePatches.CurrentInstance?.PlayingMusic;
            long id=0;
            if(music?.AudioClip!=null)
            {
                if(PlaylistLink.IsNetease(music)) long.TryParse(music.UUID.Substring(8),out id);
                if(id<=0) MusicImporter.LyricIds.TryGetValue(music.AudioClip,out id);
            }
            FavBar=id>0 ? HeartPosition() : default;
            bool right=Key(0x02);
            bool menuClick=right && !rightDown && IsGameFocused();
            rightDown=right;
            bool down=Key(VK_LBUTTON);
            bool click=down && !favDown && IsGameFocused();
            favDown=down;
            if(id!=favSong) { heartLog=null; favSong=id; choices=null; favUntil=0; click=menuClick=false; }
            if(uid>0 && !favBusy && !favLoading && Time.unscaledTime>=favNext) FetchHearts();
            if(!HeartVisible) { choices=null; return; }
            if((!click && !menuClick) || favBusy || Time.unscaledTime<favCooldown || !TryGetClientPoint(out var p)) return;
            if(choices!=null)
            {
                var area=FavArea;
                if(menuClick || !area.Contains(p) || (_windowOpen && WindowRect.Contains(p))) {choices=null;return;}
                int row=(int)((p.y-area.y)/Unit);
                if(row==0 || row>=7) {choices=null;return;}
                if(row==6)
                {
                    int direction=p.x<area.center.x ? -1 : 1;
                    favPage=Mathf.Clamp(favPage+direction,0,(choices.Count-1)/PageSize);
                    return;
                }
                int index=favPage*PageSize+row-1;
                if(index<choices.Count) SubmitFavorite(choices[index]);
                return;
            }
            if(!FavBar.Contains(p)) return;
            if(uid<=0) { NotifyFav("请先登录网易云"); return; }
            if(!menuClick)
            {
                if(!favKnown) {favNext=0; NotifyFav("正在读取喜欢状态");return;}
                SubmitFavorite(null);
            }
            else
            {
                lock(_mine) choices=_mine.FindAll(pl=>pl.CreatorId==uid && pl.IsMine && pl.Id>0 && !string.IsNullOrEmpty(pl.Name) && !pl.Name.EndsWith("喜欢的音乐"));
                favPage=0;
                if(choices.Count==0) {choices=null;NotifyFav("暂无可添加的自建歌单");}
            }
        }

        internal static void DrawFavorites()
        {
            if(!HeartVisible || Event.current.type!=EventType.Repaint) return;
            EnsureStyles();
            if(favStyle==null) favStyle=new GUIStyle(_centerStyle){richText=false,clipping=TextClipping.Clip,wordWrap=false};
            bool valid=TryGetClientPoint(out var mouse);
            float u=Unit;
            var bar=FavBar;
            void Cell(Rect r,string label,bool red=false,bool big=false)
            {
                var old=GUI.color;
                GUI.color=valid && r.Contains(mouse) ? new Color(.24f,.24f,.41f,.98f) : new Color(.054f,.056f,.12f,.94f);
                GUI.DrawTexture(r,Texture2D.whiteTexture);
                GUI.color=old;
                favStyle.fontSize=Mathf.RoundToInt(u*(big?.69f:.48f));
                favStyle.normal.textColor=red ? new Color(1,.27f,.45f) : Color.white;
                GUI.Label(r,label,favStyle);
            }
            bool liked=_likedIds.Contains(favSong);
            bool hover=valid && bar.Contains(mouse);
            if(hover && !hovering) hoverStart=Time.unscaledTime;
            hovering=hover;
            DrawHeart(bar,liked,hover);
            string mode=(fallbackHeart ? "fallback" : "native")+(_windowOpen ? " panel" : " room");
            if(heartLog!=mode)
            {
                heartLog=mode;
                Plugin.LogInfo($"[Heart] Draw {mode} {bar} screen={Screen.width}x{Screen.height}");
            }
            if(choices==null)
            {
                var hint=new Rect(Mathf.Clamp(bar.center.x-u*5,0,Mathf.Max(0,Screen.width-u*10)),bar.y-u-4,u*10,u);
                if(Time.unscaledTime<favUntil) Cell(hint,favNotice);
                else if(hover && Time.unscaledTime-hoverStart>.35f)
                    Cell(hint, !favKnown ? "正在读取喜欢状态" : (liked ? "左键取消喜欢" : "左键喜欢")+"  ·  右键收藏到歌单");
                return;
            }
            var a=FavArea;
            Cell(new Rect(a.x,a.y,a.width,u),"收藏到我的歌单   "+(favPage+1)+"/"+((choices.Count+4)/5)+"   ×");
            for(int i=0;i<PageSize;i++)
            {
                int k=favPage*PageSize+i;
                Cell(new Rect(a.x,a.y+(i+1)*u,a.width,u),k<choices.Count ? Truncate(choices[k].Name,17) : "");
            }
            Cell(new Rect(a.x,a.y+6*u,5*u,u),"‹ 上一页");
            Cell(new Rect(a.center.x,a.y+6*u,5*u,u),"下一页 ›");
        }
    }
}
