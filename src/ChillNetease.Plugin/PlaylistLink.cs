using System;
using System.Collections.Generic;
using Bulbul;
using HarmonyLib;
using R3;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 网易云歌单 ↔ 游戏原生播放列表的联动核心。
    ///
    /// 原理（IL 反编译确认）：
    /// - 游戏音乐设施打开时 FacilityMusic.Setup 把 MusicService.CurrentPlayList
    ///   （ObservableCollections.ObservableList&lt;GameAudioInfo&gt;）直接绑定给选歌列表 UI
    ///   （IMusicListUI.Setup(CurrentPlayList, facilityMusic)）——往里增删歌，游戏 UI 自动刷新。
    /// - 切歌（GetNextGameAudio）从 CurrentPlayList 循环取歌 —— 列表里有什么，切歌就能切到什么。
    ///
    /// 因此联动方案 = 元数据注入 + 播放时按需加载：
    /// 1. 打开网易云歌单 → 把整单歌曲（AudioClip=null 的元数据对象）填入 CurrentPlayList，
    ///    游戏原生选歌列表立即显示网易云歌单，切歌键指向它。
    /// 2. 游戏内点歌/切歌走到播放入口时，若目标网易云歌 AudioClip 为空，
    ///    拦截 → 流式加载 AudioClip → 填回该曲目对象 → 继续播放（AudioClip 就绪后放行）。
    ///
    /// 大歌单保护（用户反馈数千首歌掉帧）：
    /// - 注入用 ObservableList.AddRange 一次性填充（游戏自己的标签筛选重建就是这么做的），
    ///   避免 Clear+逐首 Add 产生数千次集合变更事件。
    /// - 游戏播放列表只注入前 MaxInjectedSongs 首（注入窗口），其余曲目保留在 _fullSongs；
    ///   播放/切歌接近窗口末尾时自动扩窗（TryExtendWindow），随机模式直接在全量歌单中随机。
    ///   这样游戏侧任何随列表规模增长的开销都有上限，而面板里仍能浏览/点播全部歌曲。
    /// </summary>
    public static class PlaylistLink
    {
        /// <summary>netease_歌曲ID → SongInfo（按需加载时查回歌曲元数据）。</summary>
        public static readonly Dictionary<string, SongInfo> UuidSongCache = new Dictionary<string, SongInfo>();

        /// <summary>当前注入的曲目对象（netease_歌曲ID → GameAudioInfo，填回 AudioClip 用）。</summary>
        public static readonly Dictionary<string, GameAudioInfo> UuidAudioMap = new Dictionary<string, GameAudioInfo>();

        /// <summary>当前注入的游戏播放列表对应的网易云歌单 id（-1 = 未注入，由调用方维护）。</summary>
        public static long InjectedPlaylistId = -1;

        /// <summary>
        /// 网易云歌曲专用的游戏音乐分类（AudioTag 是位标志枚举）。
        ///
        /// 游戏原生只用了低 5 位：Original=1 / Special=2 / Other=4 / Favorite=8 / Local=16，
        /// All=31 是这 5 位的并集；第 6 位（32）是空闲的，拿来做"网易云"分类。
        ///
        /// 为什么必须这么做（IL 反编译 MusicService 结论）：
        /// MusicService.Setup 订阅了 SaveDataManager.MusicSetting.CurrentAudioTag，
        /// 分类一变就执行 Clear CurrentPlayList + 从 _allMusicList 里按
        /// `x.Tag.HasFlagFast(当前分类)` 重建播放列表。
        /// 之前注入是直接 Clear+AddRange 强塞播放列表，一旦游戏侧触发重建
        /// （用户切分类 / 随机开关），网易云歌就会全部消失，而游戏自带音乐也一直被我们清掉。
        /// 现在把分类切到 32 之后：网易云歌走游戏自己的筛选流程，
        /// 游戏自带音乐始终留在曲目库里，切回"原创/全部"等分类就能看到。
        ///
        /// 安全性核对（MusicTagListUI.SetTitle / ButtonsSetCheck 的 IL）：
        /// 它们遍历的是 FastEnum.GetValues&lt;AudioTag&gt;()，即**枚举里声明过的成员**
        /// （All/Original/Special/Other/Local/Favorite，不含 32），
        /// 因此不会拿 32 去查 AudioTagLocalizationMap，不会 KeyNotFoundException。
        /// 表现：切到网易云分类后游戏标签栏无按钮高亮、下拉标题显示"选择标签"，属预期行为。
        /// </summary>
        public static readonly AudioTag NeteaseTag = (AudioTag)32;

        /// <summary>
        /// 最近一次播放的列表索引（插件自己追踪，不依赖游戏 PlayingMusic 匹配——
        /// 游戏内部对象/UUID 可能与我们注入的对象对不上，导致切歌位置计算错误）。
        /// </summary>
        public static int LastPlayedIndex = -1;

        /// <summary>当前注入歌单的完整曲目（游戏播放列表只注入前窗口数量，其余按需扩窗）。</summary>
        private static List<SongInfo> _fullSongs = new List<SongInfo>();

        /// <summary>已注入进游戏播放列表的窗口数量（BuildItems/扩窗的记账值）。</summary>
        private static int _injectedCount;

        /// <summary>每次扩窗追加的曲目数。</summary>
        private const int ExtendChunk = 500;

        /// <summary>已注入窗口内的曲目数（对外只读）。</summary>
        public static int InjectedCount => _injectedCount;

        // ---------------- 漫游 FM 会话（列表末尾自动续取） ----------------

        /// <summary>
        /// FM 会话的回调：播放到列表末尾时用它"续取下一批"（null = 当前不是 FM 会话）。
        /// 入参是当前已持有歌曲 id 的快照——私人 FM 会重复推荐，取歌方据此跳过重复项。
        /// 回调在**后台线程**执行（内部要发 HTTP），返回结果由 PumpFm 在主线程合并。
        /// </summary>
        public static Func<HashSet<long>, List<SongInfo>> FmMoreProvider;

        /// <summary>是否处于 FM 会话（决定列表末尾行为：续取下一批 vs 循环回开头）。</summary>
        public static bool IsFmSession => FmMoreProvider != null;

        /// <summary>剩这么多首时就开始后台预取下一批，避免播到末尾才现取（那会干等 1~2 秒）。</summary>
        private const int FmPrefetchAhead = 3;

        /// <summary>随机模式下的 FM 累积上限（随机播放没有"末尾"信号，只能按容量封顶）。</summary>
        private const int FmShuffleCap = 30;

        /// <summary>后台已取回、待主线程合并的 FM 歌曲。</summary>
        private static List<SongInfo> _fmIncoming;

        /// <summary>是否已有一次 FM 预取在飞（防止重复请求）。</summary>
        private static volatile bool _fmFetching;

        /// <summary>记录最近播放索引（在 PlayMusicInPlaylist 补丁里调用）。</summary>
        public static void NotePlayed(int index) => LastPlayedIndex = index;

        /// <summary>注入窗口上限（BepInEx 配置；0 = 不限制）。初始注入受它约束，用户显式点播时扩窗可越过。</summary>
        private static int WindowLimit => Math.Max(0, Plugin.MaxInjectedSongs?.Value ?? 1000);

        /// <summary>Fisher-Yates 原地打乱（随机播放列表用）。</summary>
        public static void ShuffleList<T>(List<T> list)
        {
            var rng = new Random();
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        /// <summary>统计游戏播放列表中的网易云曲目数（窗口记账用，切歌时调用一次，开销可忽略）。</summary>
        private static int CountNetease(System.Collections.Generic.IList<GameAudioInfo> list)
        {
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (IsNetease(list[i])) n++;
            }
            return n;
        }

        /// <summary>把 _fullSongs[from, to) 构造成元数据曲目对象（AudioClip 为空，播放时按需加载）。</summary>
        private static List<GameAudioInfo> BuildItems(int from, int to)
        {
            var items = new List<GameAudioInfo>(Math.Max(0, to - from));
            for (int i = from; i < to && i < _fullSongs.Count; i++)
            {
                var s = _fullSongs[i];
                // 网易云「我喜欢」过的歌直接带上 Favorite 位 → 游戏播放列表里的星星会亮（星星只看 Tag）
                var tag = NeteaseUi.IsLiked(s.Id) ? (AudioTag)((int)NeteaseTag | (int)AudioTag.Favorite) : NeteaseTag;
                var audio = GameAudioInfo.CreateNormal(
                    null, tag,
                    s.Name, s.ArtistName,
                    "netease_" + s.Id, true, null, null);
                UuidSongCache["netease_" + s.Id] = s;
                UuidAudioMap["netease_" + s.Id] = audio;
                items.Add(audio);
            }
            return items;
        }

        /// <summary>
        /// 网易云「我喜欢」列表刷新后，同步已注入曲目的 Favorite 位（游戏星星 ← 网易云红心）。
        /// 只改内存里的 Tag，不调 Register/UnregisterFavoriteMusic——那两个会写游戏存档，还会反向触发网易云同步。
        /// 正在显示的星星要等游戏列表下次刷新该行时才会更新图标。
        /// </summary>
        public static void ApplyLikedFlags(HashSet<long> liked)
        {
            if (liked == null) return;
            int fav = (int)AudioTag.Favorite;
            foreach (var kv in UuidAudioMap)
            {
                var audio = kv.Value;
                if (audio == null || !long.TryParse(kv.Key.Substring(8), out var id)) continue;
                int tag = (int)audio.Tag;
                audio.Tag = (AudioTag)(liked.Contains(id) ? tag | fav : tag & ~fav);
            }
        }

        // ---------------- 漫游 FM：末尾自动续取 ----------------

        /// <summary>当前已持有歌曲 id 的快照（**主线程**调用；供 FM 续取时跳过重复推荐）。</summary>
        public static HashSet<long> CurrentSongIds()
        {
            var set = new HashSet<long>(_fullSongs.Count);
            for (int i = 0; i < _fullSongs.Count; i++) set.Add(_fullSongs[i].Id);
            return set;
        }

        /// <summary>
        /// 每帧（主线程）消费后台取回的 FM 歌曲。
        /// 写 _fullSongs / CurrentPlayList 只能在主线程做——游戏每帧都在遍历播放列表刷 UI，
        /// 后台线程直接改会有可见的竞态。
        /// </summary>
        public static void PumpFm()
        {
            var incoming = System.Threading.Interlocked.Exchange(ref _fmIncoming, null);
            if (incoming == null) return;
            MergeFmSongs(incoming);
        }

        /// <summary>后台预取下一批 FM 歌曲（已有一次在飞则跳过）。必须在主线程调用。</summary>
        private static void KickFmPrefetch()
        {
            var provider = FmMoreProvider;
            if (provider == null || _fmFetching) return;
            _fmFetching = true;

            var known = CurrentSongIds(); // 主线程取快照：后台线程绝不去碰 _fullSongs
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var more = provider(known);
                    if (more != null && more.Count > 0)
                    {
                        System.Threading.Interlocked.Exchange(ref _fmIncoming, more);
                    }
                }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Netease] 漫游FM 预取失败: " + ex.Message);
                }
                finally
                {
                    _fmFetching = false;
                }
            });
        }

        /// <summary>
        /// 预取没赶上时同步兜底再取一批（会短暂停顿，但保证 FM 不断档）。
        /// desired = 想要的曲目索引。
        /// </summary>
        private static void EnsureFmMoreBlocking(int desired)
        {
            PumpFm(); // 预取结果可能刚好落地
            if (desired < _fullSongs.Count) return;

            var provider = FmMoreProvider;
            if (provider == null) return;
            try
            {
                Plugin.LogInfo("[Netease] 漫游FM 预取未就绪，同步续取下一批…");
                var more = provider(CurrentSongIds());
                if (more != null && more.Count > 0) MergeFmSongs(more);
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 漫游FM 同步续取失败: " + ex.Message);
            }
        }

        /// <summary>把新取到的 FM 歌曲并入当前列表（去重 → 追加 → 推进游戏播放列表）。</summary>
        private static void MergeFmSongs(List<SongInfo> more)
        {
            try
            {
                var known = CurrentSongIds();
                int added = 0;
                for (int i = 0; i < more.Count; i++)
                {
                    var s = more[i];
                    if (s == null || !known.Add(s.Id)) continue; // 服务端重复推荐 → 跳过
                    _fullSongs.Add(s);
                    added++;
                }

                if (added == 0)
                {
                    // 服务端这轮给的全是已有的歌（FM 推荐重复）→ 不追加，
                    // 后续切歌会循环回列表开头，属于预期行为
                    Plugin.LogInfo("[Netease] 漫游FM 续取：本轮无新歌，不追加");
                    return;
                }

                // 把新增的这一段推进游戏播放列表（TryExtendWindow 按"列表里已有的网易云歌数"接着往后扩）
                TryExtendWindow(_fullSongs.Count);
                Plugin.LogInfo($"[Netease] 漫游FM 续播：追加 {added} 首（累计 {_fullSongs.Count} 首）");
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 漫游FM 续播合并失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 切歌（上一首/下一首）统一接管入口：网易云歌**一律由插件接管**，完全按列表顺序切换——
        /// 原生 GetNextGameAudio 对网易云歌的索引计算不可靠（PlayingMusic 匹配失败会重播当前/跳过）。
        /// 已加载的歌直接播放；未加载的歌先按需加载再播放。
        /// 返回 false = 已拦截（原生切歌逻辑不执行）；返回 true = 放行（非网易云歌）。
        /// </summary>
        public static bool TryAdjacent(MusicService service, int direction)
        {
            try
            {
                if (service == null) return true;
                var list = service.CurrentPlayList;
                if (list == null || list.Count == 0) return true;

                // 随机模式：从当前列表随机选（排除正在播放的）——手动/自动切歌都随机跳
                bool shuffle = false;
                try { shuffle = Traverse.Create(service).Property("IsShuffle").GetValue<bool>(); } catch { }

                int windowCount = CountNetease(list);

                int target;
                if (shuffle && _fullSongs.Count > 0)
                {
                    // FM 会话 + 随机模式：随机播放永远"到不了末尾"，所以改成按容量温和增长，
                    // 封顶 FmShuffleCap —— 否则长时间挂着会无限累积歌曲。
                    if (FmMoreProvider != null && _fullSongs.Count < FmShuffleCap) KickFmPrefetch();

                    // 随机模式直接在全量歌单中随机（不只是已注入的窗口），选中未注入的歌先扩窗
                    var rng = new Random();
                    var playing = service.PlayingMusic;
                    int playingFull = -1;
                    if (playing != null && IsNetease(playing) &&
                        long.TryParse(playing.UUID.Substring(8), out var playingId))
                    {
                        for (int i = 0; i < _fullSongs.Count; i++)
                        {
                            if (_fullSongs[i].Id == playingId) { playingFull = i; break; }
                        }
                    }
                    int pick;
                    int planned = _plannedShuffle;
                    _plannedShuffle = -1;
                    if (direction > 0 && planned >= 0 && planned < _fullSongs.Count && planned != playingFull)
                    {
                        // 开播时已经抽好并预取了这一首 → 直接用，切歌零等待
                        pick = planned;
                    }
                    else
                    {
                        int guard = 0;
                        do
                        {
                            pick = rng.Next(_fullSongs.Count);
                            guard++;
                        } while (pick == playingFull && _fullSongs.Count > 1 && guard < 30);
                    }

                    if (pick >= windowCount && !TryExtendWindow(pick + 1))
                    {
                        pick = Math.Min(pick, Math.Max(0, windowCount - 1)); // 扩窗失败 → 从现有窗口随机
                    }
                    target = pick;
                }
                else
                {
                    // 顺序模式：当前播放位置 ± 1 循环
                    int cur = LastPlayedIndex;
                    if (cur < 0 || cur >= list.Count)
                    {
                        var playing = service.PlayingMusic;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (ReferenceEquals(list[i], playing) ||
                                (playing != null && list[i].UUID != null && list[i].UUID == playing.UUID))
                            {
                                cur = i;
                                break;
                            }
                        }
                    }

                    if (cur < 0)
                    {
                        target = direction > 0 ? 0 : windowCount - 1;
                    }
                    else
                    {
                        int desired = cur + direction;

                        // FM 会话：走到列表末尾就向服务端续下一批，而不是循环回开头。
                        // 手动"下一首"和一首放完的自动切歌都汇到这里
                        //（PlayNextMusic / SkipCurrentMusic 两个补丁都调 TryAdjacent），所以挂一处即可全覆盖。
                        //
                        // 两种情况互斥，避免同一批歌既预取又同步取（网易云会限流）：
                        //   接近末尾 → 后台预取（等播到时通常已就绪，无停顿）
                        //   已在末尾 → 预取来不及了，直接同步续取
                        if (direction > 0 && FmMoreProvider != null)
                        {
                            if (desired >= _fullSongs.Count)
                            {
                                EnsureFmMoreBlocking(desired);
                                list = service.CurrentPlayList; // 续播扩充了列表，重新取引用与计数
                                windowCount = CountNetease(list);
                            }
                            else if (desired + FmPrefetchAhead >= _fullSongs.Count)
                            {
                                KickFmPrefetch();
                            }
                        }

                        if (desired >= windowCount && windowCount < _fullSongs.Count)
                        {
                            // 顺序播放接近窗口末尾 → 自动扩窗（一首首续上完整歌单）
                            TryExtendWindow(desired + 1);
                            list = service.CurrentPlayList;
                        }
                        if (desired >= list.Count) desired = 0;   // 完整歌单尽头 → 回到开头
                        if (desired < 0) desired = list.Count - 1;
                        target = desired;
                    }
                }

                if (target < 0 || target >= list.Count) return true;

                var audio = list[target];
                if (IsNetease(audio))
                {
                    if (audio.AudioClip != null)
                    {
                        // 已加载 → 直接按列表顺序播放（绕开游戏原生切歌）
                        Plugin.LogInfo($"[Netease] 切歌（{(direction > 0 ? "下一首" : "上一首")}）: 列表 #{target} 已加载，直接播放");
                        service.PlayMusicInPlaylist(target);
                    }
                    else
                    {
                        // 未加载 → 按需加载后播放
                        TryLoadAndPlay(audio, target, service);
                        Plugin.LogInfo($"[Netease] 切歌（{(direction > 0 ? "下一首" : "上一首")}）: 列表 #{target} 未加载，加载后播放");
                    }
                    return false; // 已拦截
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 切歌接管异常（放行游戏原生）: " + ex.Message);
            }
            return true;
        }

        /// <summary>是否网易云曲目（以 netease_ 前缀识别）。</summary>
        public static bool IsNetease(GameAudioInfo a)
            => a != null && a.UUID != null && a.UUID.StartsWith("netease_", StringComparison.Ordinal);

        /// <summary>
        /// 把歌单注入游戏原生播放列表并播放指定歌（由 F6 面板调用）。
        /// playIndex &lt; 0 = 只注入不播放（启动时恢复上次歌单用）。
        /// fmMoreProvider 非空 = 本次是"漫游FM"会话：播放到列表末尾时用它续取下一批（见 FmMoreProvider）。
        /// 普通歌单不传 → 会话标记被清掉，末尾恢复成循环回开头。
        /// </summary>
        public static void InjectPlaylist(List<SongInfo> songs, int playIndex,
            Func<HashSet<long>, List<SongInfo>> fmMoreProvider = null)
        {
            var service = MusicServicePatches.CurrentInstance;
            if (service == null)
            {
                Plugin.LogWarn("[Netease] MusicService 实例未就绪，无法注入歌单");
                return;
            }

            try
            {
                // 会话类型在注入时定下来：传了回调 = FM 会话，没传 = 普通歌单
                FmMoreProvider = fmMoreProvider;

                _fullSongs = songs != null ? new List<SongInfo>(songs) : new List<SongInfo>();
                _plannedShuffle = -1; // 换了歌单，之前抽好的下一首作废
                UuidSongCache.Clear();
                UuidAudioMap.Clear();

                // 注入窗口：默认受 MaxInjectedSongs 约束；指定了播放位置时必须覆盖到它
                int window = _fullSongs.Count;
                int limit = WindowLimit;
                if (limit > 0) window = Math.Min(window, limit);
                if (playIndex >= 0 && playIndex >= window)
                {
                    window = Math.Min(_fullSongs.Count, playIndex + 1 + ExtendChunk);
                }

                var items = BuildItems(0, window);
                _injectedCount = window;

                // 1. 登记进游戏的曲目库（_allMusicList）与随机列表：
                //    这样游戏切换分类重建播放列表时找得到网易云歌；
                //    同时游戏自带音乐不再被我们清掉——它们本来就在曲目库里。
                PublishToLibrary(service, items);

                // 2. 切到「网易云」分类：游戏自己的标签订阅会按 Tag 重建播放列表
                EnsureNeteaseTag();

                // 3. 手动重建一次播放列表兜底（分类原本就在 32 时订阅不触发，这步保证幂等生效）。
                //    单次 AddRange —— 游戏原生分类筛选重建走的也是这个路径，
                //    避免 Clear+逐首 Add 对大歌单产生数千次集合变更事件
                service.CurrentPlayList.Clear();
                if (items.Count > 0)
                {
                    service.CurrentPlayList.AddRange(items);
                }

                // 触发游戏 UI 刷新事件（导入完成通知）
                try
                {
                    var tr = Traverse.Create(service);
                    var subject = tr.Field("onCompleteImportMusic").GetValue<Subject<Unit>>()
                        ?? tr.Field("_onCompleteImportMusic").GetValue<Subject<Unit>>();
                    subject?.OnNext(Unit.Default);
                }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Netease] 触发 UI 刷新事件失败（可忽略）: " + ex.Message);
                }

                Plugin.LogInfo($"[Netease] 歌单已注入游戏播放列表: 窗口 {items.Count}/{_fullSongs.Count} 首，播放 #{playIndex}");

                if (playIndex >= 0 && playIndex < items.Count)
                {
                    // 走到按需加载补丁：AudioClip 为空 → 先加载再播
                    service.PlayMusicInPlaylist(playIndex);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 歌单注入失败: " + ex);
            }
        }

        /// <summary>
        /// 当前游戏的播放列表里是否还有网易云曲目。
        /// 用户在游戏里切到"原创/全部"等分类后，游戏会按分类重建播放列表，网易云歌就不在里面了——
        /// 这时按索引直接播放会播到游戏自带音乐上，必须先重新注入。
        /// </summary>
        public static bool IsPlaylistActive()
        {
            var service = MusicServicePatches.CurrentInstance;
            var list = service?.CurrentPlayList;
            if (list == null || list.Count == 0) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (IsNetease(list[i])) return true;
            }
            return false;
        }

        /// <summary>
        /// 把网易云曲目登记进游戏的曲目库（_allMusicList）与随机列表 shuffleList。
        /// 先摘掉上一批网易云曲目（反复切歌单不会越积越多），再加入本批。
        /// 游戏自带音乐不受影响——它们本来就在曲目库里。这正是"歌单注入后游戏自带音乐不见了"的修复：
        /// 我们不再清空游戏的东西，只把自己的歌放进库里 + 切到专属分类。
        /// </summary>
        private static void PublishToLibrary(MusicService service, List<GameAudioInfo> items)
        {
            try
            {
                var allList = Traverse.Create(service)
                    .Field("_allMusicList").GetValue<List<GameAudioInfo>>();
                if (allList != null)
                {
                    allList.RemoveAll(IsNetease);
                    allList.AddRange(items);
                }

                var shuffleList = Traverse.Create(service)
                    .Field("shuffleList").GetValue<List<GameAudioInfo>>();
                if (shuffleList != null)
                {
                    shuffleList.RemoveAll(IsNetease);
                    shuffleList.AddRange(items);
                    if (service.IsShuffle) ShuffleList(shuffleList);
                }
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 登记曲目库失败（可忽略）: " + ex.Message);
            }
        }

        /// <summary>切入网易云分类前记录的最后一个游戏原生分类（用于切回自带音乐与存档保护）。</summary>
        private static AudioTag _lastNativeTag = AudioTag.All;

        /// <summary>存档用的安全分类：绝不把虚拟分类 NeteaseTag (32) 写入游戏云存档。</summary>
        /// AudioTag 是位标志（Original=1 … Local=16，All=31），网易云借用的是 32 这一位。
        /// 玩家在网易云分类下点游戏标签栏时，游戏会按位叠加，得到 33（原创|网易云）这类组合值——
        /// 必须把 32 这一位剥掉，否则"切回自带音乐"切到的仍含网易云，看起来像没反应。
        public static AudioTag SafeTagForSave => StripNetease(_lastNativeTag);

        private static AudioTag StripNetease(AudioTag tag)
        {
            var native = (AudioTag)((int)tag & ~(int)NeteaseTag);
            return native != 0 ? native : AudioTag.All;
        }

        /// <summary>
        /// 把游戏当前的音乐分类切到「网易云」（Tag=32）；本来就在该分类时不做任何事。
        /// 分类是 SaveDataManager.MusicSetting.CurrentAudioTag（R3 ReactiveProperty），
        /// 赋值会触发 MusicService 的标签订阅 → 自动按 Tag 重建播放列表。
        /// </summary>
        public static bool EnsureNeteaseTag()
        {
            try
            {
                var save = Traverse.Create(typeof(SaveDataManager))
                    .Property("Instance").GetValue<SaveDataManager>();
                var setting = save?.MusicSetting;
                if (setting == null) return false;

                var prop = Traverse.Create(setting)
                    .Field("CurrentAudioTag").GetValue<ReactiveProperty<AudioTag>>();
                if (prop == null) return false;
                if (prop.CurrentValue == NeteaseTag) return true;

                if (prop.CurrentValue != 0 && prop.CurrentValue != NeteaseTag)
                {
                    _lastNativeTag = StripNetease(prop.CurrentValue);
                }
                prop.Value = NeteaseTag;
                Plugin.LogInfo("[Netease] 已切到「网易云」分类（游戏自带音乐仍在 原创/全部 等分类中）");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 切换音乐分类失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 一键切回游戏自带音乐（把 CurrentAudioTag 恢复为 SafeTagForSave，默认 AudioTag.All），
        /// 游戏自身的标签订阅会自动重建为游戏原生曲库列表。
        /// </summary>
        public static bool RestoreGameMusicTag()
        {
            try
            {
                var save = Traverse.Create(typeof(SaveDataManager))
                    .Property("Instance").GetValue<SaveDataManager>();
                var setting = save?.MusicSetting;
                if (setting == null) return false;

                var prop = Traverse.Create(setting)
                    .Field("CurrentAudioTag").GetValue<ReactiveProperty<AudioTag>>();
                if (prop == null) return false;

                var target = SafeTagForSave;
                var before = prop.CurrentValue;
                FmMoreProvider = null;
                InjectedPlaylistId = -1; // 之后再点网易云歌会重新注入、切回网易云分类
                prop.Value = target;
                try { Traverse.Create(save).Method("SaveMusicSetting").GetValue(); } catch { }
                Plugin.LogInfo($"[Netease] 已切回游戏自带音乐分类: {before} → {target}");

                // 正在播的是网易云歌 → 换成新列表的第一首，切换立刻可感知
                var service = MusicServicePatches.CurrentInstance;
                var playing = service?.PlayingMusic;
                var list = service?.CurrentPlayList;
                if (playing != null && IsNetease(playing) && list != null && list.Count > 0 && !IsNetease(list[0]))
                {
                    service.PlayMusicInPlaylist(0);
                }
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 切回游戏自带音乐失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 扩窗：把 _fullSongs 里的后续曲目追加进游戏播放列表（单次 AddRange）。
        /// 播放/切歌接近窗口末尾时调用；追加数 = max(需要量, ExtendChunk)。
        /// </summary>
        public static bool TryExtendWindow(int minCount)
        {
            if (_fullSongs.Count == 0) return false;
            var service = MusicServicePatches.CurrentInstance;
            if (service == null || service.CurrentPlayList == null) return false;

            try
            {
                int from = CountNetease(service.CurrentPlayList);
                if (from == 0) return false; // 列表里没有网易云歌（已被别的分类重建）→ 扩窗无意义
                if (from >= _fullSongs.Count)
                {
                    _injectedCount = from;
                    return false; // 全量已注入
                }
                int to = Math.Max(Math.Max(minCount, from + 1), Math.Min(from + ExtendChunk, _fullSongs.Count));
                to = Math.Min(to, _fullSongs.Count);
                if (to <= from) return false;

                var items = BuildItems(from, to);
                _injectedCount = to;
                service.CurrentPlayList.AddRange(items);
                // 扩充出来的这一段同样登记进曲目库与随机列表：
                // 否则游戏切换分类重建播放列表时，窗口外扩出来的部分会丢
                var allList = Traverse.Create(service)
                    .Field("_allMusicList").GetValue<List<GameAudioInfo>>();
                allList?.AddRange(items);
                var shuffleList = Traverse.Create(service)
                    .Field("shuffleList").GetValue<List<GameAudioInfo>>();
                shuffleList?.AddRange(items);

                Plugin.LogInfo($"[Netease] 播放列表扩窗: {to}/{_fullSongs.Count} 首");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 扩窗失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 播放入口被拦截时调用：网易云歌且 AudioClip 为空 → 启动按需加载，返回 true（已拦截）。
        /// AudioClip 已就绪或非网易云歌 → 返回 false（放行原方法）。
        /// </summary>
        public static bool TryLoadAndPlay(GameAudioInfo audio, int index, MusicService service)
        {
            if (!IsNetease(audio)) return false;
            if (audio.AudioClip != null)
            {
                // 已加载（含预取好的）→ 放行，真正播放；顺手预取再下一首
                MusicImporter.RememberLoaded(audio);
                PrefetchAfter(index, service);
                return false;
            }

            if (!UuidSongCache.TryGetValue(audio.UUID, out var song))
            {
                Plugin.LogWarn("[Netease] 找不到网易云歌曲元数据（可能歌单未注入）: " + audio.UUID);
                return false;
            }

            Plugin.LogInfo($"[Netease] 按需加载并播放: {song.Name}（列表 #{index}）");
            MusicImporter.StartLoadInto(audio, song, () =>
            {
                try
                {
                    // 加载完成 → 再次触发播放（此时 AudioClip 非空，补丁放行）
                    service.PlayMusicInPlaylist(index);
                }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Netease] 加载完成后播放失败: " + ex.Message);
                }
            });
            return true; // 已拦截，等加载完成再播
        }

        /// <summary>
        /// 随机模式下提前抽好的"下一首"（_fullSongs 索引，-1 = 无）。
        /// 开播时抽签并预取，TryAdjacent 往后切时优先用它，保证预取的正是接下来要播的那首。
        /// </summary>
        private static int _plannedShuffle = -1;

        /// <summary>
        /// 预取 <paramref name="index"/> 之后要播的那首：顺序模式 = 下一首；随机模式 = 现在就抽好下一首。
        /// 这样一首放完自动切歌 / 按"下一首"时 Clip 已就绪，不用再等下载。
        /// </summary>
        private static void PrefetchAfter(int index, MusicService service)
        {
            try
            {
                if (service == null) return;
                var list = service.CurrentPlayList;
                if (list == null || list.Count == 0) return;
                int next = index + 1;
                if (service.IsShuffle)
                {
                    // 只在已注入的窗口里抽（不为了预取去扩窗）
                    int window = CountNetease(list);
                    if (window <= 1) return;
                    var rng = new Random();
                    do { next = rng.Next(window); } while (next == index);
                    _plannedShuffle = next;
                }
                if (next < 0 || next >= list.Count) return;
                var audio = list[next];
                if (!IsNetease(audio) || audio.AudioClip != null) return;
                if (!UuidSongCache.TryGetValue(audio.UUID, out var song)) return;
                MusicImporter.Prefetch(audio, song);
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 预取下一首失败（可忽略）: " + ex.Message);
            }
        }
    }
}
