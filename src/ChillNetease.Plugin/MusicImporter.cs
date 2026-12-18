using System;
using System.Threading.Tasks;
using Bulbul;
using UnityEngine;
using UnityEngine.Networking;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 网易云歌曲 → 游戏原生播放器的导入器。
    /// 联网播放路径（不落盘）：
    ///   后台线程 GetSongURL（P/Invoke 会阻塞，放线程池）
    ///   → 主线程 UnityWebRequest 流式加载 AudioClip（streamAudio=true 边下边播）
    ///   → GameAudioInfo.CreateNormal(clip)（AudioClip 非空 → 游戏 GetAudioClip 直接返回，可播）
    ///   → MusicService.AddMusicItem（绕过 100 首限制）→ PlayMusicInPlaylist
    /// 采用手动状态机推进（本游戏不驱动插件协程，Tick 由 Harmony 每帧驱动）。
    /// </summary>
    public static class MusicImporter
    {
        public enum ImportState { FetchingUrl, Downloading, Ready, Failed }

        public sealed class PendingImport
        {
            public SongInfo Song;
            public string Url;
            public string Quality;
            public ImportState State = ImportState.FetchingUrl;
            public string Error;
            public UnityWebRequest Request;
            public AudioClip Clip;
            public GameAudioInfo Audio;
            public bool IsTrial;
            public DateTime StartedAtUtc = DateTime.UtcNow;
            /// <summary>拿到播放地址的时刻（耗时日志用）。</summary>
            public DateTime UrlReadyAtUtc;
            /// <summary>预取（当前歌播放时提前加载下一首）：加载完只填回 Clip，不触发播放。</summary>
            public bool IsPrefetch;

            /// <summary>按需加载模式：非空时加载完成把 AudioClip 填回该曲目对象（歌单注入用）。</summary>
            public GameAudioInfo TargetAudio;
            /// <summary>按需加载完成回调（通常用于触发继续播放）。</summary>
            public Action OnReady;

            private Task<SongUrl> _urlTask;
            private int _urlRetries; // 获取播放地址的重试次数（网易云接口偶发限流，作者有 3 次重试先例）

            /// <summary>启动后台取 URL（线程池，避免阻塞主线程）。</summary>
            public void StartFetchUrl(NeteaseBridge bridge, string quality)
            {
                Quality = quality;
                State = ImportState.FetchingUrl;
                _urlTask = Task.Run(() => bridge.GetSongUrl(Song.Id, quality));
            }

            public void PumpFetchUrl()
            {
                if (_urlTask == null) return;
                if (!_urlTask.IsCompleted)
                {
                    if ((DateTime.UtcNow - StartedAtUtc).TotalSeconds > 30)
                    {
                        State = ImportState.Failed;
                        Error = "获取播放地址超时";
                        Plugin.LogWarn("[Netease] 导入失败: 获取播放地址超时（" + Song.Name + "）");
                    }
                    return;
                }
                SongUrl url;
                try
                {
                    url = _urlTask.Result;
                }
                catch (Exception ex)
                {
                    _urlTask = null;
                    State = ImportState.Failed;
                    Error = "获取播放地址异常: " + ex.Message;
                    Plugin.LogWarn("[Netease] 导入失败: " + Error);
                    return;
                }
                _urlTask = null;
                if (url == null || string.IsNullOrEmpty(url.Url))
                {
                    // 网易云播放地址接口偶发失败/限流 → 重试（最多 3 次，间隔 1 秒）
                    var lastErr = Plugin.Bridge?.LastError() ?? "";
                    if (_urlRetries < 3)
                    {
                        _urlRetries++;
                        Plugin.LogWarn($"[Netease] 获取播放地址失败，重试 {_urlRetries}/3（{Song.Name}）err={lastErr}");
                        _urlTask = Task.Delay(1000).ContinueWith(_ => Plugin.Bridge.GetSongUrl(Song.Id, Quality));
                        return;
                    }
                    State = ImportState.Failed;
                    Error = "获取播放地址失败（重试3次）: " + lastErr;
                    Plugin.LogWarn("[Netease] 导入失败: " + Error);
                    return;
                }
                IsTrial = url.IsTrial;
                UrlReadyAtUtc = DateTime.UtcNow;
                // 网易云返回 http:// 明文 URL，本游戏构建禁止非安全 HTTP → 统一升级为 https（CDN 双协议支持）
                Url = url.Url.Replace("http://", "https://");
                State = ImportState.Downloading;
                Plugin.LogInfo($"[Netease] 已获取播放地址: {Song.Name} [{url.Type ?? "mp3"}] {(url.IsTrial ? "（试听）" : "")}" +
                    $"（取地址耗时 {Ms(StartedAtUtc, UrlReadyAtUtc)}ms）");
            }

            /// <summary>主线程创建流式下载（必须在主线程调用一次）。</summary>
            public void StartDownload()
            {
                try
                {
                    Plugin.LogInfo("[Netease] 开始流式加载: " + Song.Name);
                    var handler = new DownloadHandlerAudioClip(Url, ResolveAudioType(Url))
                    {
                        streamAudio = true // 边下边播，不落盘
                    };
                    Request = new UnityWebRequest(Url, UnityWebRequest.kHttpVerbGET)
                    {
                        downloadHandler = handler
                    };
                    Request.SendWebRequest();
                }
                catch (Exception ex)
                {
                    State = ImportState.Failed;
                    Error = "创建下载请求失败: " + ex.Message;
                    Plugin.LogWarn("[Netease] 导入失败: " + Error);
                }
            }

            public void PumpDownload()
            {
                if (Request == null) return;
                if (!Request.isDone)
                {
                    if ((DateTime.UtcNow - StartedAtUtc).TotalSeconds > 90)
                    {
                        Request.Dispose();
                        Request = null;
                        State = ImportState.Failed;
                        Error = "下载超时";
                    }
                    return;
                }
                if (Request.result != UnityWebRequest.Result.Success)
                {
                    Error = "下载失败: " + Request.error;
                    Request.Dispose();
                    Request = null;
                    State = ImportState.Failed;
                    Plugin.LogWarn("[Netease] 导入失败: " + Error);
                    return;
                }
                // 整首下载完成 → 解码为 AudioClip（游戏播放器需要准确时长，不能用边下边播的流式 Clip）
                Clip = DownloadHandlerAudioClip.GetContent(Request);
                Request.Dispose();
                Request = null;
                State = Clip != null ? ImportState.Ready : ImportState.Failed;
                if (Clip == null)
                {
                    Error = "音频解码失败";
                    Plugin.LogWarn("[Netease] 导入失败: " + Error + "（" + Song.Name + "）");
                }
                else
                {
                    Plugin.LogInfo($"[Netease] 音频加载完成（整首）: {Song.Name}（{Clip.length:0}s，" +
                        $"总耗时 {Ms(StartedAtUtc, DateTime.UtcNow)}ms）");
                }
            }


            public void Dispose()
            {
                try { Request?.Dispose(); } catch { }
                try { if (Clip != null) UnityEngine.Object.Destroy(Clip); } catch { }
            }
        }

        private static long Ms(DateTime from, DateTime to)
            => from == default ? -1 : (long)(to - from).TotalMilliseconds;

        // ---------------- 预取下一首 ----------------

        /// <summary>预取槽（与 Current 独立：当前歌播放时后台把下一首下好）。</summary>
        private static PendingImport _prefetch;

        /// <summary>
        /// 预取一首歌到 <paramref name="target"/>（已加载/正在加载/正在预取同一首时忽略）。
        /// 有正在进行的点播时不预取，避免和它抢带宽。
        /// </summary>
        public static void Prefetch(GameAudioInfo target, SongInfo song)
        {
            if (target == null || song == null || target.AudioClip != null) return;
            if (Plugin.Bridge == null || !Plugin.Bridge.IsLoggedIn) return;
            // 有点播还在取地址/下载 → 不抢带宽（Ready 状态 = 刚加载完正在回调开播，此时正好预取）
            if (Current != null && Current.State != ImportState.Ready) return;
            if (_prefetch != null)
            {
                if (ReferenceEquals(_prefetch.TargetAudio, target)) return;
                _prefetch.Dispose();
                _prefetch = null;
            }
            _prefetch = new PendingImport { Song = song, TargetAudio = target, IsPrefetch = true };
            _prefetch.StartFetchUrl(Plugin.Bridge, NeteaseBridge.QualityToString(AudioQuality.ExHigh));
            Plugin.LogInfo($"[Netease] 开始预取下一首: {song.Name}");
        }

        /// <summary>推进预取槽（与 Current 同一套状态机）。</summary>
        private static void PumpPrefetch()
        {
            var p = _prefetch;
            if (p == null) return;
            switch (p.State)
            {
                case ImportState.FetchingUrl:
                    p.PumpFetchUrl();
                    break;
                case ImportState.Downloading:
                    if (p.Request == null) p.StartDownload();
                    else p.PumpDownload();
                    break;
                case ImportState.Ready:
                    try { FinishImport(p); }
                    finally { if (ReferenceEquals(_prefetch, p)) _prefetch = null; }
                    break;
                case ImportState.Failed:
                    // 预取失败不打扰玩家：真正播到它时会按需重新加载
                    Plugin.LogWarn($"[Netease] 预取失败（忽略，播到时再加载）: {p.Song?.Name}: {p.Error}");
                    p.Dispose();
                    _prefetch = null;
                    break;
            }
        }

        // ---------------- 已加载 Clip 的内存回收 ----------------

        /// <summary>同时留在内存里的网易云 Clip 上限（当前 + 下一首 + 刚播过的几首，便于"上一首"秒切）。</summary>
        private const int MaxLoadedClips = 4;

        /// <summary>已加载 Clip 的曲目，按最近使用排序（尾部最新）。每首 320k 歌约 10MB。</summary>
        private static readonly System.Collections.Generic.List<GameAudioInfo> _loaded =
            new System.Collections.Generic.List<GameAudioInfo>();

        /// <summary>
        /// 标记"最近使用"，超出上限时释放最久没用的 Clip（曲目对象保留，下次播到时按需重新加载）。
        /// 播放入口每次放行已加载的歌也要调一次，保证正在播的那首永远是最新的、不会被回收。
        /// </summary>
        public static void RememberLoaded(GameAudioInfo audio)
        {
            if (audio == null) return;
            _loaded.Remove(audio);
            _loaded.Add(audio);
            while (_loaded.Count > MaxLoadedClips)
            {
                var old = _loaded[0];
                _loaded.RemoveAt(0);
                if (_prefetch != null && ReferenceEquals(_prefetch.TargetAudio, old)) continue;
                try
                {
                    var clip = old.AudioClip;
                    if (clip != null) LyricIds.Remove(clip);
                    old.AudioClip = null;
                    if (clip != null) UnityEngine.Object.Destroy(clip);
                }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Netease] 释放旧音频失败（可忽略）: " + ex.Message);
                }
            }
        }

        /// <summary>AudioClip → 网易云歌曲 ID（歌词/红心识别当前歌用；Clip 释放时同步移除）。</summary>
        internal static readonly System.Collections.Generic.Dictionary<AudioClip,long> LyricIds = new System.Collections.Generic.Dictionary<AudioClip,long>();

        private static void PruneLyricIds()
        {
            if (LyricIds.Count < 8) return;
            var dead = new System.Collections.Generic.List<AudioClip>();
            foreach (var kv in LyricIds)
            {
                if (kv.Key == null) dead.Add(kv.Key);
            }
            for (int i = 0; i < dead.Count; i++) LyricIds.Remove(dead[i]);
        }

        /// <summary>当前正在导入的请求（单飞，简单起见同一时间只导一首）。</summary>
        public static PendingImport Current;

        /// <summary>最近一次失败信息（供 UI 提示）。</summary>
        public static string LastFailure;

        public static bool IsBusy => Current != null;

        /// <summary>开始导入一首歌（联网流式，单曲模式：加载完成 AddMusicItem + 播放）。</summary>
        public static void StartImport(SongInfo song, AudioQuality quality = AudioQuality.ExHigh)
        {
            if (Plugin.Bridge == null || !Plugin.Bridge.IsLoggedIn)
            {
                LastFailure = "登录已失效，请重新扫码";
                NeteaseUi.NotifyLoginRequired("网易云登录已失效，请重新扫码登录");
                return;
            }
            if (Current != null) return; // 已有导入进行中

            Current = new PendingImport { Song = song };
            Current.StartFetchUrl(Plugin.Bridge, NeteaseBridge.QualityToString(quality));
            Plugin.LogInfo($"[Netease] 开始导入: {song.Name} - {song.ArtistName}");
        }

        /// <summary>
        /// 按需加载模式：把歌曲流式加载进 <paramref name="target"/> 的 AudioClip（歌单注入用）。
        /// 若已有加载进行中（快速切歌），作废旧请求。
        /// </summary>
        public static void StartLoadInto(GameAudioInfo target, SongInfo song, Action onReady)
        {
            if (Plugin.Bridge == null || !Plugin.Bridge.IsLoggedIn)
            {
                LastFailure = "登录已失效，请重新扫码";
                NeteaseUi.NotifyLoginRequired("网易云登录已失效，请重新扫码登录");
                return;
            }
            if (Current != null)
            {
                try { Current.Dispose(); } catch { }
                Current = null;
            }

            if (_prefetch != null)
            {
                if (ReferenceEquals(_prefetch.TargetAudio, target))
                {
                    // 要播的正是预取中的那首 → 直接接管预取进度（已下载的部分不浪费）
                    Current = _prefetch;
                    Current.IsPrefetch = false;
                    Current.OnReady = onReady;
                    _prefetch = null;
                    Plugin.LogInfo($"[Netease] 接管预取中的下载: {song.Name}");
                    return;
                }
                // 跳到别的歌了 → 取消预取，把带宽让给这次点播
                _prefetch.Dispose();
                _prefetch = null;
            }

            Current = new PendingImport { Song = song, TargetAudio = target, OnReady = onReady };
            Current.StartFetchUrl(Plugin.Bridge, NeteaseBridge.QualityToString(AudioQuality.ExHigh));
            Plugin.LogInfo($"[Netease] 开始按需加载: {song.Name} - {song.ArtistName}");
        }

        /// <summary>每帧推进（由 Harmony Tick 调用，主线程）。</summary>
        public static void Pump()
        {
            PumpPrefetch();
            var imp = Current;
            if (imp == null) return;

            switch (imp.State)
            {
                case ImportState.FetchingUrl:
                    imp.PumpFetchUrl();
                    break;
                case ImportState.Downloading:
                    if (imp.Request == null)
                    {
                        imp.StartDownload(); // 主线程创建 UWR
                    }
                    else
                    {
                        imp.PumpDownload();
                    }
                    break;
                case ImportState.Ready:
                    FinishImport(imp);
                    break;
                case ImportState.Failed:
                    // 关键修复：失败必须释放槽位，否则后续点歌全部被拒
                    LastFailure = $"{imp.Song?.Name}: {imp.Error}";
                    Plugin.LogWarn($"[Netease] 导入失败（已释放）: {LastFailure}");
                    imp.Dispose();
                    Current = null;
                    break;
            }
        }

        private static void FinishImport(PendingImport imp)
        {
            try
            {
                // 关键：给 AudioClip 设置名称——游戏原生 GetCurrentMusicProgress 依据
                // PlayingMusic.AudioClipName（=clip.name）判断是否有进度，为空则进度条空、切歌失效
                if (imp.Clip != null)
                {
                    PruneLyricIds();
                    LyricIds[imp.Clip] = imp.Song.Id;
                }
                if (imp.Clip != null && string.IsNullOrEmpty(imp.Clip.name))
                {
                    imp.Clip.name = "netease_" + imp.Song.Id;
                }

                // 按需加载模式（歌单注入）：填回目标曲目对象，不重复 AddMusicItem
                if (imp.TargetAudio != null)
                {
                    if (imp.Clip == null)
                    {
                        imp.Error = "音频解码失败";
                        imp.State = ImportState.Failed;
                        Plugin.LogWarn("[Netease] 按需加载失败: " + imp.Error + "（" + imp.Song.Name + "）");
                        return;
                    }
                    imp.TargetAudio.AudioClip = imp.Clip;
                    if (imp.IsPrefetch)
                    {
                        // 预取：只把 Clip 挂上去，等真正播到它时补丁会直接放行，零等待
                        RememberLoaded(imp.TargetAudio);
                        Plugin.LogInfo($"[Netease] 已预取下一首: {imp.Song.Name}（{imp.Clip.length:0}s，" +
                            $"耗时 {Ms(imp.StartedAtUtc, DateTime.UtcNow)}ms）");
                        imp.State = ImportState.Ready;
                        return;
                    }
                    Plugin.LogInfo($"[Netease] ✅ 已加载并继续播放: {imp.Song.Name}（{imp.Clip.length:0}s，" +
                        $"点击到可播共 {Ms(imp.StartedAtUtc, DateTime.UtcNow)}ms）");
                    RememberLoaded(imp.TargetAudio);
                    imp.OnReady?.Invoke();
                    imp.State = ImportState.Ready;
                    return;
                }

                // 构造游戏原生曲目对象（AudioClip 已就绪 → GetAudioClip 直接返回）
                var audio = GameAudioInfo.CreateNormal(
                    imp.Clip, PlaylistLink.NeteaseTag,
                    imp.Song.Name, imp.Song.ArtistName,
                    "netease_" + imp.Song.Id,
                    true, null, null);
                imp.Audio = audio;

                var service = MusicServicePatches.CurrentInstance;
                if (service == null)
                {
                    imp.Error = "MusicService 实例未就绪";
                    imp.State = ImportState.Failed;
                    Plugin.LogWarn("[Netease] MusicService 实例为空，无法导入");
                    return;
                }

                if (!service.AddMusicItem(audio))
                {
                    // 可能已存在（UUID 重复，首次导入后再次点播）→ 在现有播放列表里找到并直接播放
                    var existingList = service.CurrentPlayList;
                    if (existingList != null)
                    {
                        for (int i = 0; i < existingList.Count; i++)
                        {
                            if (existingList[i].UUID == audio.UUID)
                            {
                                service.PlayMusicInPlaylist(i);
                                Plugin.LogInfo($"[Netease] ✅ 已在列表中，直接播放: {imp.Song.Name}（#{i}）");
                                imp.State = ImportState.Ready;
                                return;
                            }
                        }
                    }
                    imp.Error = "AddMusicItem 返回 false（可能已存在且不在当前列表）";
                    imp.State = ImportState.Failed;
                    Plugin.LogWarn($"[Netease] 导入失败: {imp.Error}");
                    return;
                }

                // 播放刚加入的歌曲（CurrentPlayList 末尾）
                var list = service.CurrentPlayList;
                if (list != null && list.Count > 0)
                {
                    service.PlayMusicInPlaylist(list.Count - 1);
                }

                Plugin.LogInfo($"[Netease] ✅ 已导入并播放: {imp.Song.Name}（音质 {imp.Quality}" +
                    (imp.IsTrial ? "，试听片段" : "") + "）");
                imp.State = ImportState.Ready;
            }
            catch (Exception ex)
            {
                imp.Error = ex.Message;
                imp.State = ImportState.Failed;
                Plugin.LogWarn("[Netease] 导入异常: " + ex);
            }
            finally
            {
                if (ReferenceEquals(Current, imp)) Current = null; // 释放单飞槽位（预取完成时不能误清正在进行的点播）
                if (imp.State == ImportState.Failed)
                {
                    Plugin.LogWarn($"[Netease] 导入失败: {imp.Error}");
                }
            }
        }

        private static AudioType ResolveAudioType(string url)
        {
            var lower = url.ToLowerInvariant();
            if (lower.Contains(".m4a") || lower.Contains(".aac")) return AudioType.ACC;
            if (lower.Contains(".wav")) return AudioType.WAV;
            if (lower.Contains(".ogg")) return AudioType.OGGVORBIS;
            return AudioType.MPEG; // 默认 mp3
        }
    }
}
