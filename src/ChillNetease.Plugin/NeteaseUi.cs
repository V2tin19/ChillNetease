using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using QRCoder;
using UnityEngine;

namespace ChillNetease.Plugin
{
    /// <summary>
    /// 游戏内网易云控制面板（IMGUI + Win32 键鼠）。
    /// 不依赖作者的 Flutter/OneJS 组件——与游戏同帧渲染，无卡顿、样式自绘。
    /// Tick() 由 Harmony 挂钩 RoomGameManager.Update 每帧驱动；Render() 由组件的 OnGUI 调用。
    /// </summary>
    public static partial class NeteaseUi
    {
        private enum View { Login, Playlists, Songs, Search }

        /// <summary>歌单视图的分组标签页。</summary>
        private enum PlaylistGroup { Mine = 0, Collected = 1, Imported = 2 }

        // ---- Win32 ----
        private const int VK_F6 = 0x75;   // F6（F7/F9 被 Chill Env Sync、F8 被 ChillAI 占用）
        private const int VK_UP = 0x26;
        private const int VK_DOWN = 0x28;
        private const int VK_RETURN = 0x0D;
        private const int VK_LEFT = 0x25;
        private const int VK_RIGHT = 0x27;
        private const int VK_DELETE = 0x2E;
        private const int VK_LBUTTON = 0x01;
        private const int VK_RBUTTON = 0x02;

        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT rc);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll")] private static extern bool CloseClipboard();
        [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr hMem);
        private const uint CF_UNICODETEXT = 13;

        /// <summary>读剪贴板文本（UTF-16，搜索框粘贴用）。</summary>
        private static string GetClipboardText()
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return null;
                try
                {
                    var h = GetClipboardData(CF_UNICODETEXT);
                    if (h == IntPtr.Zero) return null;
                    var p = GlobalLock(h);
                    if (p == IntPtr.Zero) return null;
                    try { return Marshal.PtrToStringUni(p); }
                    finally { GlobalUnlock(h); }
                }
                finally { CloseClipboard(); }
            }
            catch { return null; }
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

        /// <summary>仅当游戏窗口处于前台时才响应键盘（避免焦点在游戏外时误操作）。</summary>
        private static bool IsGameFocused()
        {
            try
            {
                var fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                GetWindowThreadProcessId(fg, out var pid);
                return pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            catch { return false; }
        }

        // ---- 状态 ----
        private static View _view = View.Playlists;
        private static bool _windowOpen;
        private static bool _keyF7Down, _keyUpDown, _keyDownDown, _keyEnterDown, _keyLeftDown, _keyRightDown, _keyDeleteDown, _lmbDown, _rmbDown;
        private static int _selected;
        private static int _scrollOffset;
        private static PlaylistGroup _group = PlaylistGroup.Mine;
        private static IntPtr _gameHwnd;
        private static int _hwndFindFrame = -1;

        // ---- 登录二维码 ----
        private static string _qrUrl;          // 二维码 URL
        private static Texture2D _qrTexture;   // 生成的二维码图片
        private static string _qrHint = "";    // 状态提示（待扫码/已扫待确认/失败）
        private static float _qrNextPollTime;  // 下次轮询时间
        private static bool _qrPolling;        // 正在轮询登录结果
        private static bool _loginStateInited; // 是否已初始化登录态追踪
        private static bool _wasLoggedIn;      // 上一次检测到的登录态（用于捕捉运行中途掉登录）
        private static float _lastLoginCheckTime;
        private static float _lastLoginPromptTime = -100f;

        // ---- 搜索 ----
        private static string _searchQuery = "";
        private static List<SongInfo> _searchResults = new List<SongInfo>();
        private static bool _searchLoading;
        private static string _searchError;
        private static bool[] _searchKeyDown = new bool[256]; // ASCII 键按下状态（下降沿检测）
        private static bool _keyCtrlVDown, _keyBackDown;
        private static bool _searchDirty;          // 搜索词已改动但未重新搜索（Enter 优先触发搜索而不是播放）
        private static string _pendingSearchQuery; // 本次搜索发起时的关键词（回填结果时判断是否过期）
        private static bool _importingLink;         // 导入歌单模式（复用搜索视图：输入/粘贴歌单链接）
        private static float _viewSwitchTime = -1f; // 最近一次视图切换时间（防双击第二击误触新视图的行）

        // ---- 数据 ----
        private static List<PlaylistInfo> _mine = new List<PlaylistInfo>();
        private static List<PlaylistInfo> _collected = new List<PlaylistInfo>();
        /// <summary>本地保存的"链接导入歌单"（PlaylistStore 快照，重启保留）。</summary>
        private static List<StoredPlaylist> _imported = new List<StoredPlaylist>();
        private static List<SongInfo> _songs = new List<SongInfo>();
        private static bool _songsLoading;
        private static long _currentPlaylistId;
        /// <summary>启动时是否已尝试恢复上次导入的歌单。</summary>
        private static bool _restoreTried;
        /// <summary>漫游FM 会话标记（非真实歌单 id，用于区分"当前播放列表来自 FM"）。</summary>
        private const long FmPlaylistId = -1000;

        /// <summary>漫游FM 每批歌曲数（接口单次只回 3 首，靠连调累积到这个数）。</summary>
        private const int FmBatchSize = 10;
        private static bool _fmLoading;
        private static string _songsLoadError;
        private static readonly HashSet<long> _likedIds = new HashSet<long>();
        private static string _toast = "";
        private static float _toastUntil;

        private const float LineH = 30f;
        private const float FooterH = 30f;
        private static Rect WindowRect = new Rect(16, 36, 420, 480); // x/y 由 Tick 覆盖（顶部居中）

        // ---- 配色：一个中性深色 + 一个暖琥珀强调色（只用在选中/当前/可操作处）----
        private static readonly Color ColText = new Color(0.95f, 0.95f, 0.96f);
        private static readonly Color ColSub = new Color(0.78f, 0.78f, 0.80f);
        private static readonly Color ColMuted = new Color(0.58f, 0.58f, 0.62f);
        private static readonly Color ColFaint = new Color(0.45f, 0.45f, 0.49f);
        private static readonly Color ColAccent = new Color(0.96f, 0.76f, 0.45f);
        private static readonly Color ColDanger = new Color(0.93f, 0.48f, 0.45f);

        // GUI 样式：惰性初始化（不能在静态构造函数里访问 GUI.skin——不在 OnGUI 上下文会抛异常）
        private static GUIStyle _rowStyle;     // 列表行文字
        private static GUIStyle _metaStyle;    // 行尾灰色小字（右对齐）
        private static GUIStyle _smallStyle;   // 提示/状态小字
        private static GUIStyle _titleStyle;   // 标题
        private static GUIStyle _tabStyle;     // 分组标签文字
        private static GUIStyle _iconStyle;    // 文字按钮（居中）
        private static GUIStyle _centerStyle;  // 居中小字
        private static GUIStyle _inputStyle;   // 输入框文字
        private static GUIStyle _panelBg, _menuBg, _hoverBg, _selectedBg, _inputBg, _qrBg;
        private static GUIStyle _switchOnBg, _switchOffBg, _switchKnob;
        private static Texture2D _accentTex, _lineTex;
        private static bool _stylesReady;

        // ---- 渲染期状态 ----
        private static Vector2 _pointer;
        private static bool _pointerValid;
        private static bool _menuOpen;               // 右上角 ··· 菜单
        private static string _currentPlaylistName;  // 歌曲视图标题
        private static string _nickCache = "";
        private static float _nickRefreshAt;

        // ---- 首帧渲染摊平（避免按 F6 时一次烘焙大量中文字形导致顿卡）----
        /// <summary>预热中：面板刚打开时只画少量行，逐帧增加。</summary>
        private static bool _warmupActive;
        /// <summary>本帧允许绘制的行数（预热期间生效）。</summary>
        private static int _warmupRows;
        /// <summary>面板关闭时的字形预热进度（0..3，3 = 已完成）。</summary>
        private static int _glyphWarmupStage;
        /// <summary>首次进入 Render 的时刻（用于延迟启动预热，避开游戏加载期）。</summary>
        private static float _glyphWarmupStartAt = -1f;

        private static void EnsureStyles()
        {
            if (_stylesReady) return;

            // 中文用系统雅黑（Unity 默认字体回退出来的中文发虚、字重不一）；取不到就沿用默认字体
            Font font = null;
            try
            {
                font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "SimHei", "Segoe UI Symbol" }, 14);
            }
            catch { }

            GUIStyle Text(int size, TextAnchor anchor, FontStyle fs = FontStyle.Normal) => new GUIStyle
            {
                font = font,
                fontSize = size,
                fontStyle = fs,
                alignment = anchor,
                clipping = TextClipping.Clip,
                wordWrap = false,
                richText = false,
                normal = { textColor = ColText },
            };

            _rowStyle = Text(14, TextAnchor.MiddleLeft);
            _metaStyle = Text(12, TextAnchor.MiddleRight);
            _smallStyle = Text(12, TextAnchor.MiddleLeft);
            _titleStyle = Text(15, TextAnchor.MiddleLeft, FontStyle.Bold);
            _tabStyle = Text(13, TextAnchor.MiddleCenter);
            _iconStyle = Text(13, TextAnchor.MiddleCenter);
            _centerStyle = Text(12, TextAnchor.MiddleCenter);
            _inputStyle = Text(14, TextAnchor.MiddleLeft);

            _panelBg = Rounded(new Color(0.07f, 0.07f, 0.08f, 0.93f), new Color(1f, 1f, 1f, 0.09f), 10);
            _menuBg = Rounded(new Color(0.12f, 0.12f, 0.13f, 0.98f), new Color(1f, 1f, 1f, 0.12f), 8);
            _hoverBg = Rounded(new Color(1f, 1f, 1f, 0.045f), Color.clear, 6);
            _selectedBg = Rounded(new Color(1f, 1f, 1f, 0.085f), Color.clear, 6);
            _inputBg = Rounded(new Color(1f, 1f, 1f, 0.06f), new Color(1f, 1f, 1f, 0.08f), 8);
            _qrBg = Rounded(Color.white, Color.clear, 8);
            _switchOnBg = Rounded(new Color(ColAccent.r, ColAccent.g, ColAccent.b, 0.9f), Color.clear, 8);
            _switchOffBg = Rounded(new Color(1f, 1f, 1f, 0.16f), Color.clear, 8);
            _switchKnob = Rounded(new Color(0.97f, 0.97f, 0.98f), Color.clear, 6);
            _accentTex = MakeTex(ColAccent);
            _lineTex = MakeTex(new Color(1f, 1f, 1f, 0.07f));
            _stylesReady = true;
        }

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        /// <summary>
        /// 圆角矩形背景（九宫格拉伸）：运行时生成一张小贴图，角做 1px 抗锯齿，可带 1px 描边。
        /// </summary>
        private static GUIStyle Rounded(Color fill, Color border, int radius)
        {
            int size = radius * 2 + 2;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave,
            };
            var px = new Color[size * size];
            float r = radius;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    // 到最近圆角圆心的距离（中间区域按直边处理）
                    float cx = Mathf.Clamp(x + 0.5f, r, size - r);
                    float cy = Mathf.Clamp(y + 0.5f, r, size - r);
                    float d = Mathf.Sqrt((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy));
                    float outer = Mathf.Clamp01(r - d + 0.5f);       // 形状覆盖率
                    float inner = Mathf.Clamp01(r - 1f - d + 0.5f);  // 描边内侧
                    Color c = border.a > 0f ? Color.Lerp(border, fill, inner) : fill;
                    c.a *= outer;
                    px[y * size + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            var st = new GUIStyle { border = new RectOffset(radius + 1, radius + 1, radius + 1, radius + 1) };
            st.normal.background = tex;
            return st;
        }

        public static bool IsOpen => _windowOpen;

        /// <summary>
        /// 弹窗打开时释放插件的输入遮挡层。
        /// </summary>
        internal static void HideForExit()
        {
            _menuOpen = false;
            CloseCollectMenu();
            PanelBlocker.Sync(false, default);
        }

        /// <summary>
        /// 鼠标是否落在面板矩形内（面板未打开 / 退出确认弹窗显示中时恒为 false）。
        /// 供输入拦截（InputBlockPatches）判定"这一击是否该被面板吃掉"。
        /// </summary>
        public static bool IsPointerOverPanel()
        {
            if (!_windowOpen || ExitOverlayGuard.Hidden) return false;
            if (!TryGetClientPoint(out var p)) return false;
            return WindowRect.Contains(p);
        }

        public static void Toggle()
        {
            _windowOpen = !_windowOpen;
            _menuOpen = false;
            CloseCollectMenu();
            if (_windowOpen)
            {
                // 首帧只画 3 行，之后每帧 +4 行（见 AdvanceWarmup）：
                // 中文 IMGUI 是"按需烘焙字形"，一次画满整屏会把上百个新字形挤在一帧里，表现为顿几秒。
                _warmupActive = true;
                _warmupRows = 3;
                // 打开时刷新本地导入歌单快照（含其他处增删后的最新状态）
                if (PlaylistStore.Loaded) _imported = PlaylistStore.Snapshot();
                // 不再在打开面板时强行切到网易云分类（避免用户切回游戏自带音乐后被抢回），
                // 仅在真正点播网易云歌曲或漫游FM时由 InjectPlaylist 切换。
                // 打开时按登录态决定视图：未登录 → 显示二维码登录
                if (Plugin.Bridge != null && Plugin.Bridge.IsLoggedIn)
                {
                    if (_view == View.Login) _view = View.Playlists;
                }
                else
                {
                    _view = View.Login;
                    StartQrFlow();
                }
                _selected = 0;
                _scrollOffset = 0;
                _viewSwitchTime = Time.unscaledTime;
            }
            LogToggle();
        }

        private static void LogToggle()
        {
            Plugin.LogInfo("[Netease] 面板 " + (_windowOpen ? "打开" : "关闭"));
        }

        // ---------------- 主线程动作队列 ----------------

        /// <summary>
        /// 必须在主线程执行的动作（后台线程取完歌后回主线程注入用）。
        /// Unity API（Time / GUI / 游戏对象）只能在主线程碰，后台 ContinueWith 里直接调用是竞态。
        /// </summary>
        private static readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();

        /// <summary>把动作排进主线程队列（Tick 里消费）。后台线程调用。</summary>
        internal static void RunOnMain(Action action)
        {
            if (action != null) _mainQueue.Enqueue(action);
        }

        private static void DrainMainQueue()
        {
            while (_mainQueue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Plugin.LogWarn("[Netease] 主线程任务异常: " + ex.Message); }
            }
        }

        /// <summary>每帧驱动（Harmony postfix 调用，主线程）。</summary>
        public static void Tick()
        {
            // 先消费后台线程排进来的动作（Unity API 只能在主线程调用）
            DrainMainQueue();
            DailyTick();

            // 面板位置：屏幕最上方、水平居中
            WindowRect.x = (Screen.width - WindowRect.width) / 2f;
            WindowRect.y = 10f;

            // 输入遮挡层：Ensure 幂等（首次 Tick 创建），Sync 每帧跟随面板矩形。
            // 必须在 WindowRect 更新之后同步，保证「画在哪就挡在哪」。
            PanelBlocker.Ensure();
            TickLikes();
            PanelBlocker.Sync(_windowOpen && !ExitOverlayGuard.Hidden, WindowRect);
            if (_windowOpen && !ExitOverlayGuard.Hidden) PanelBlocker.Diagnose();

            AdvanceWarmup();
            MusicImporter.Pump();
            // 启动恢复：MusicService 捕获后，把上次导入的歌单重新注入游戏播放列表（不自动播放）
            TryRestoreImported();
            // 检测运行中途掉登录（每 2 秒检查一次内存态，零网络开销）
            CheckLoginSession();
            // 登录二维码轮询（未登录视图）
            PollQrLogin();
            // 导入失败 → 面板提示（消费一次）
            if (!string.IsNullOrEmpty(MusicImporter.LastFailure))
            {
                ShowToast("无法播放: " + Truncate(MusicImporter.LastFailure, 42));
                MusicImporter.LastFailure = null;
            }
            if (ExitOverlayGuard.Hidden)
            {
                _lmbDown = Key(VK_LBUTTON);
                _rmbDown = Key(VK_RBUTTON);
            }
            else HandleInput();
        }

        /// <summary>OnGUI 渲染（组件调用）。</summary>
        public static void Render()
        {
            var ev = Event.current;
            // 只在 Repaint 画（Layout/鼠标等事件里画只是白算一遍；本面板不用 GUILayout，也不靠 IMGUI 收点击）
            if (!_windowOpen)
            {
                if (ev != null && ev.type == EventType.Repaint) WarmupGlyphs(); // 面板关着时提前烘焙中文字形
                return;
            }
            EnsureStyles();
            HandleScrollWheel(); // IMGUI 滚轮：鼠标悬停在面板列表区时滚动列表
            if (ev == null || ev.type != EventType.Repaint) return;

            _pointerValid = TryGetClientPoint(out _pointer);
            GUI.Box(WindowRect, GUIContent.none, _panelBg);
            DrawHeader();
            switch (_view)
            {
                case View.Login: DrawLogin(); break;
                case View.Playlists: DrawPlaylists(); break;
                case View.Songs: DrawSongs(); break;
                case View.Search: DrawSearch(); break;
            }
            DrawFooter();
            DrawMenu(); // 最后画，盖在列表上面
            DrawCollectMenu();
        }

        /// <summary>面板打开后逐帧放宽绘制行数（每帧 +4 行，约 6 帧画满）。</summary>
        private static void AdvanceWarmup()
        {
            if (!_warmupActive) return;
            _warmupRows += 4;
            if (_warmupRows >= 40)
            {
                _warmupActive = false;
                _warmupRows = 0;
            }
        }

        /// <summary>
        /// 面板关闭时把面板的静态文案按**真实字号**画到屏幕外的坐标上，让 IMGUI 提前烘焙这些中文字形。
        /// 按 F6 的顿卡主要来自"字形按需烘焙"（Unity 要按字号生成字形并并进字体图集），
        /// 提前做掉之后，打开面板那一帧就没有额外烘焙开销。
        /// 分 3 帧完成，且游戏启动 8 秒后才开始，避开加载期抢资源；画在屏幕外，玩家看不到。
        /// </summary>
        private static void WarmupGlyphs()
        {
            if (_glyphWarmupStage >= 3) return;
            if (_glyphWarmupStartAt < 0f)
            {
                _glyphWarmupStartAt = Time.realtimeSinceStartup;
                return;
            }
            if (Time.realtimeSinceStartup - _glyphWarmupStartAt < 8f) return;

            EnsureStyles();
            string text = _glyphWarmupStage switch
            {
                0 => "网易云音乐 搜索 我的 收藏 导入 漫游FM 私人推荐 歌单 导入歌单链接 切回游戏自带音乐 退出登录",
                1 => "选择 打开 播放 返回 切换分组 删除 粘贴 输入歌名或歌手 粘贴网易云歌单链接 正在加载歌曲",
                _ => "正在获取播放地址 正在缓冲 正在搜索 获取二维码 用网易云音乐扫码登录 关闭 还没有导入的歌单可在右上角中链接 歌词 上下句 显示 翻译 关 当前句 字号 小 中 大 每日推荐 点红心喜欢 已喜欢 已取消喜欢 点击刷新 更新中 收藏到歌单 右键收藏 已收藏",
            };
            GUI.Label(new Rect(-6000f, -6000f, 2000f, 300f), text, _rowStyle);
            GUI.Label(new Rect(-6000f, -5700f, 2000f, 300f), text, _smallStyle);
            GUI.Label(new Rect(-6000f, -5400f, 2000f, 300f), text, _titleStyle);
            GUI.Label(new Rect(-6000f, -5100f, 2000f, 300f), text, _tabStyle);
            _glyphWarmupStage++;
        }

        /// <summary>
        /// 本帧实际绘制的行数：面板刚打开时从 3 行逐帧增加到满。
        /// 注意逻辑行数（滚轮/点击判定）仍走 ListVisibleLines，两者刻意分开——
        /// 否则预热期间的点击会因为"少画了几行"而错位。
        /// </summary>
        private static int RenderLines()
        {
            int logical = ListVisibleLines();
            return _warmupActive ? Mathf.Min(logical, _warmupRows) : logical;
        }

        // ---------------- 输入 ----------------

        private static void HandleInput()
        {
            // 仅游戏窗口前台时响应键盘/鼠标（焦点在游戏外时按 F6/Enter 等不再误触发）
            if (!IsGameFocused()) return;

            // F6 开关（F7/F9 被 Chill Env Sync 占用）
            bool f6 = Key(VK_F6);
            if (f6 && !_keyF7Down) Toggle();
            _keyF7Down = f6;
            if (!_windowOpen) return;

            bool up = Key(VK_UP), down = Key(VK_DOWN), enter = Key(VK_RETURN), left = Key(VK_LEFT), right = Key(VK_RIGHT);
            bool modalOpen = _menuOpen || _collectOpen;
            if (left && !_keyLeftDown) GoBack();
            if (!modalOpen)
            {
                if (up && !_keyUpDown) MoveSelection(-1);
                if (down && !_keyDownDown) MoveSelection(1);
                if (enter && !_keyEnterDown) Activate();
                if (right && !_keyRightDown)
                {
                    if (_view == View.Playlists) CycleGroup(1); // 歌单视图：→ 切换分组标签页
                    else Activate();
                }
            }
            _keyUpDown = up; _keyDownDown = down; _keyEnterDown = enter; _keyLeftDown = left; _keyRightDown = right;

            // Delete 键：歌单视图导入分组下删除选中的导入歌单
            bool del = Key(VK_DELETE);
            if (!modalOpen && del && !_keyDeleteDown && _view == View.Playlists && _group == PlaylistGroup.Imported &&
                _selected > 0 && _selected - 1 < _imported.Count)
            {
                DeleteImported(_imported[_selected - 1].Id);
            }
            _keyDeleteDown = del;

            // 搜索视图：文本输入（ASCII 键 + Ctrl+V 粘贴 + Backspace）
            if (!modalOpen && _view == View.Search)
            {
                HandleSearchTextInput();
            }

            // 鼠标
            bool lmb = Key(VK_LBUTTON);
            if (lmb && !_lmbDown)
            {
                if (TryGetClientPoint(out var p))
                {
                    if (_collectOpen) HandleCollectClick(p); // 收藏菜单打开时：这一击只给菜单
                    else HandleClick(p);
                }
            }
            _lmbDown = lmb;

            // 右键：歌曲行上 → 收藏到歌单
            bool rmb = Key(VK_RBUTTON);
            if (rmb && !_rmbDown && TryGetClientPoint(out var rp))
            {
                HandleRightClick(rp);
            }
            _rmbDown = rmb;
        }

        private static bool Key(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        /// <summary>
        /// IMGUI 滚轮：鼠标悬停在面板列表区域时滚动列表（须在 OnGUI 上下文中调用，
        /// 因为 ScrollWheel 事件只能从 Event.current 拿到）。滚轮一格滚一行。
        /// </summary>
        private static void HandleScrollWheel()
        {
            var ev = Event.current;
            if (ev == null || ev.type != EventType.ScrollWheel) return;
            if (!TryGetClientPoint(out var mp)) return;
            if (!WindowRect.Contains(mp)) return;

            float dy = ev.delta.y;
            if (dy == 0f) return;
            // 收藏菜单打开时：滚轮只滚菜单（落在菜单外则不滚，避免底下列表跟着动）
            if (_collectOpen)
            {
                ScrollCollectMenu(mp, dy < 0f ? -1 : 1);
                ev.Use();
                return;
            }
            if (mp.y < ListTop()) return; // 标题/按钮区不滚动
            int count = ListCount();
            if (count <= 0) return;

            // 一格滚一行（Unity 归一化 delta 通常 ±1；部分平台/DPI 下为 ±120 原生像素，归一化处理）
            int steps = Mathf.Abs(dy) >= 100f ? 1 : Mathf.Max(1, Mathf.RoundToInt(Mathf.Abs(dy)));
            // IMGUI 中滚轮 delta 与直觉相反：向上滚 delta.y<0 → offset 减小（看更早条目）
            int dir = dy < 0f ? -1 : 1;
            int maxOffset = Mathf.Max(0, count - ListVisibleLines());
            _scrollOffset = Mathf.Clamp(_scrollOffset + dir * steps, 0, maxOffset);
            // 选中项跟随滚动，始终可见
            _selected = Mathf.Clamp(_selected, _scrollOffset, Mathf.Max(_scrollOffset, count - 1));
            ev.Use();
        }

        /// <summary>搜索视图文本输入：ASCII 键、Ctrl+V 粘贴、Backspace 删除。</summary>
        private static void HandleSearchTextInput()
        {
            const int VK_BACK = 0x08, VK_CONTROL = 0x11, VK_V = 0x56;

            // Ctrl+V 粘贴（中文歌名：从剪贴板）
            if (Key(VK_CONTROL) && Key(VK_V) && !_keyCtrlVDown)
            {
                _keyCtrlVDown = true;
                var clip = GetClipboardText();
                if (!string.IsNullOrEmpty(clip))
                {
                    _searchQuery += clip.Trim();
                    if (_searchQuery.Length > 60) _searchQuery = _searchQuery.Substring(0, 60);
                    _searchDirty = true; // 词已变 → 下次 Enter 应搜索而不是播放旧结果
                }
                return;
            }
            if (!Key(VK_CONTROL) && !Key(VK_V)) _keyCtrlVDown = false;

            // Backspace
            bool bs = Key(VK_BACK);
            if (bs && !_keyBackDown && _searchQuery.Length > 0)
            {
                _searchQuery = _searchQuery.Substring(0, _searchQuery.Length - 1);
                _searchDirty = true;
            }
            _keyBackDown = bs;

            // ASCII 字符键（字母/数字/空格/常用符号），下降沿
            for (int vk = 0x30; vk <= 0x5A; vk++) // 0-9, A-Z
            {
                bool down = Key(vk);
                if (down && !_searchKeyDown[vk])
                {
                    char c = vk <= 0x39 ? (char)vk : (char)(vk + 32); // 数字原样，字母转小写
                    _searchQuery += c;
                    if (_searchQuery.Length > 60) _searchQuery = _searchQuery.Substring(0, 60);
                    _searchDirty = true;
                }
                _searchKeyDown[vk] = down;
            }
            bool space = Key(0x20);
            if (space && !_searchKeyDown[0x20])
            {
                _searchQuery += ' ';
                if (_searchQuery.Length > 60) _searchQuery = _searchQuery.Substring(0, 60);
                _searchDirty = true;
            }
            _searchKeyDown[0x20] = space;
        }

        private static void MoveSelection(int delta)
        {
            int count = ListCount();
            if (count <= 0) return;
            _selected = Mathf.Clamp(_selected + delta, 0, count - 1);
            int visible = ListVisibleLines();
            if (_selected < _scrollOffset) _scrollOffset = _selected;
            if (_selected >= _scrollOffset + visible) _scrollOffset = _selected - visible + 1;
        }

        private static int ListCount()
        {
            if (_view == View.Playlists)
            {
                return GroupListCount() + (_group == PlaylistGroup.Mine ? 2 : 1);
            }
            if (_view == View.Songs) return _songs.Count;
            if (_view == View.Search) return _searchResults.Count;
            return 0; // Login 视图无列表
        }

        /// <summary>当前分组的条目数。</summary>
        private static int GroupListCount()
        {
            if (_group == PlaylistGroup.Imported) return _imported.Count;
            var list = _group == PlaylistGroup.Mine ? _mine : _collected;
            lock (_mine) return list.Count;
        }

        /// <summary>列表区可容纳的行数（逻辑行数：滚动/点击判定用）。</summary>
        private static int ListVisibleLines()
        {
            return Mathf.Max(1, (int)((ListBottom() - ListTop()) / LineH));
        }

        private static void Activate()
        {
            if (_view == View.Playlists)
            {
                OpenSelectedPlaylist();
            }
            else if (_view == View.Songs)
            {
                PlaySelectedSong();
            }
            else if (_view == View.Search)
            {
                if (_importingLink)
                {
                    DoImportLink(); // 导入模式：Enter 始终导入
                }
                // 词刚改过或没有结果 → Enter 是搜索；否则 Enter 是播放选中
                else if (_searchDirty || _searchResults.Count == 0)
                {
                    DoSearch();
                }
                else
                {
                    PlaySearchResult();
                }
            }
            // Login 视图 Enter 无操作
        }

        private static void GoBack()
        {
            if (_menuOpen || _collectOpen)
            {
                _menuOpen = false; // ← 先收起菜单
                CloseCollectMenu();
                return;
            }
            if (_view == View.Songs)
            {
                _view = View.Playlists;
                _selected = 0;
                _scrollOffset = 0;
                _viewSwitchTime = Time.unscaledTime;
            }
            else if (_view == View.Search)
            {
                _view = View.Playlists;
                _selected = 0;
                _scrollOffset = 0;
                _importingLink = false;
                _viewSwitchTime = Time.unscaledTime;
            }
        }

        /// <summary>切换分组标签页（越界循环）。</summary>
        private static void CycleGroup(int delta)
        {
            int g = (int)_group + delta;
            if (g < 0) g = 2;
            if (g > 2) g = 0;
            SetGroup((PlaylistGroup)g);
        }

        private static void SetGroup(PlaylistGroup g)
        {
            if (_group == g) return;
            _group = g;
            _selected = 0;
            _scrollOffset = 0;
            _viewSwitchTime = Time.unscaledTime;
        }

        private static void OpenSelectedPlaylist()
        {
            if (_selected == 0)
            {
                StartFM(); // 置顶固定项：漫游FM
                return;
            }
            if (_group == PlaylistGroup.Mine && _selected == 1)
            {
                DailyTick(true);
                if (dailyUser <= 0) { ShowToast("请先登录网易云"); return; }
                DisplayDaily();
                ShowToast("正在刷新每日推荐…");
                return;
            }
            int real = _selected - (_group == PlaylistGroup.Mine ? 2 : 1);
            if (_group == PlaylistGroup.Imported)
            {
                if (real < 0 || real >= _imported.Count) return;
                OpenStoredPlaylist(_imported[real]);
                return;
            }
            var list = _group == PlaylistGroup.Mine ? _mine : _collected;
            lock (_mine)
            {
                if (real < 0 || real >= list.Count) return;
                var pl = list[real];
                _currentPlaylistName = pl.Name;
                LoadSongs(pl.Id);
            }
        }

        /// <summary>打开本地保存的导入歌单：直接读本地缓存的曲目元数据（无需联网重拉）。</summary>
        private static void OpenStoredPlaylist(StoredPlaylist stored)
        {
            if (stored?.Songs == null || stored.Songs.Count == 0)
            {
                ShowToast("该歌单本地缓存为空，请重新导入");
                return;
            }
            _currentPlaylistId = stored.Id;
            _currentPlaylistName = stored.Name;
            _songsLoading = false;
            _songsLoadError = null;
            lock (_songs)
            {
                _songs.Clear();
                _songs.AddRange(stored.Songs);
            }
            _selected = 0;
            _scrollOffset = 0;
            _view = View.Songs;
            _viewSwitchTime = Time.unscaledTime;
            PlaylistStore.Touch(stored.Id);
        }

        /// <summary>删除一个本地导入歌单（文件存档同步移除）。</summary>
        private static void DeleteImported(long id)
        {
            var removed = _imported.Find(p => p.Id == id);
            if (removed == null) return; // 已删除（重复触发防护）
            PlaylistStore.Remove(id);
            _imported = PlaylistStore.Snapshot();
            // 若删的是当前注入的歌单：解除注入关联（正在播的歌继续播，之后重新打开会重新注入）
            if (PlaylistLink.InjectedPlaylistId == id) PlaylistLink.InjectedPlaylistId = -1;
            if (_selected >= _imported.Count + 1) _selected = Math.Max(0, _imported.Count);
            ShowToast("已删除: " + Truncate(removed.Name ?? "导入歌单", 24));
        }

        /// <summary>
        /// 启动恢复：MusicService 捕获后，把最近使用的导入歌单重新注入游戏播放列表（不自动播放）。
        /// 由 Tick 每帧调用，成功/确定无恢复项后不再尝试。
        /// </summary>
        private static void TryRestoreImported()
        {
            if (_restoreTried) return;
            if (!PlaylistStore.Loaded) return;
            if (MusicServicePatches.CurrentInstance == null) return; // 等游戏音乐服务就绪

            var latest = PlaylistStore.GetLatest();
            _restoreTried = true;
            if (latest?.Songs == null || latest.Songs.Count == 0) return;
            _imported = PlaylistStore.Snapshot();

            PlaylistLink.InjectPlaylist(latest.Songs, -1);
            PlaylistLink.InjectedPlaylistId = latest.Id;
            ShowToast($"已恢复歌单「{Truncate(latest.Name ?? "导入歌单", 14)}」（{latest.Songs.Count} 首，未播放）");
            Plugin.LogInfo($"[Netease] 启动恢复导入歌单: {latest.Name}({latest.Id}) {latest.Songs.Count} 首");
        }

        /// <summary>
        /// 漫游FM：拉取网易云私人 FM 推荐注入游戏原生播放列表并播放（走游戏原生播放器）。
        ///
        /// 一次性只出 3 首的原因：私人 FM 接口（weapi/v1/radio/get）**单次固定回 3 首，而且不接受数量参数**。
        /// 所以改成连调累积到 FmBatchSize（go-musicfox 自己的"漫游FM"也是这么干的：
        /// 进菜单调一次，滚到底部再调一次然后 append）。
        ///
        /// 播到列表末尾的续播交给 PlaylistLink（注入时把取歌回调传进去）：
        /// 剩 FmPrefetchAhead 首时后台预取，播到真末尾还没就绪就同步兜底取一次，
        /// 这样"下一首"和一首放完的自动切歌都能无缝往后接，而不是循环回开头。
        /// </summary>
        private static void StartFM()
        {
            if (Plugin.Bridge == null || !Plugin.Bridge.IsLoggedIn)
            {
                ShowToast("请先登录网易云账号");
                return;
            }
            if (_fmLoading) return;
            _fmLoading = true;
            ShowToast("漫游FM 加载中…");

            Task.Run(() => FetchFmSongs(FmBatchSize, null)).ContinueWith(t =>
            {
                var songs = t.Result;
                var err = Plugin.Bridge?.LastError(); // 在后台线程先把错误信息取出来
                // 注入要碰 Unity / 游戏对象（含 ShowToast 里的 Time.unscaledTime）→ 回主线程做
                RunOnMain(() =>
                {
                    _fmLoading = false;
                    if (songs == null || songs.Count == 0)
                    {
                        ShowToast("漫游FM 获取失败（" + (err ?? "未知错误") + "）");
                        return;
                    }
                    _currentPlaylistId = FmPlaylistId;
                    PlaylistLink.InjectedPlaylistId = FmPlaylistId;
                    // 第三个参数 = 续取回调 → PlaylistLink 据此认定这是 FM 会话，播到末尾会往后接
                    PlaylistLink.InjectPlaylist(songs, 0, known => FetchFmSongs(FmBatchSize, known));
                    ShowToast($"漫游FM 已启动（{songs.Count} 首推荐，播完自动续）");
                });
            });
        }

        /// <summary>
        /// 取一批私人 FM 推荐。
        /// 接口单次只回约 3 首且没有数量参数，因此靠连调累积到 target；
        /// exclude 是"已持有的歌曲 id"（续取时传入），用来跳过服务端的重复推荐；
        /// 某一轮没带回任何新歌就提前收工，不再空转。
        /// </summary>
        internal static List<SongInfo> FetchFmSongs(int target, HashSet<long> exclude)
        {
            var result = new List<SongInfo>();
            var seen = exclude != null ? new HashSet<long>(exclude) : new HashSet<long>();
            int maxCalls = Math.Max(1, (target + 2) / 3 + 2); // 按"单次 3 首"估个调用上限，留点余量

            for (int i = 0; i < maxCalls && result.Count < target; i++)
            {
                List<SongInfo> batch;
                try { batch = Plugin.Bridge.GetPersonalFM(); }
                catch (Exception ex)
                {
                    Plugin.LogWarn("[Netease] 漫游FM 取歌异常: " + ex.Message);
                    break;
                }
                if (batch == null || batch.Count == 0) break;

                int fresh = 0;
                foreach (var s in batch)
                {
                    if (s != null && seen.Add(s.Id)) { result.Add(s); fresh++; }
                }
                if (fresh == 0) break; // 服务端不再给新歌 → 没必要继续调
            }
            return result;
        }

        private static void PlaySelectedSong()
        {
            if (_selected < 0 || _selected >= _songs.Count) return;

            // 需要重新注入的两种情况：
            // 1) 换了歌单（id 不同）
            // 2) 用户在游戏里切到"原创/全部"等分类——游戏会按分类重建播放列表，
            //    网易云歌就不在 CurrentPlayList 里了，此时直接按索引播放会播到游戏自带音乐上
            if (PlaylistLink.InjectedPlaylistId != _currentPlaylistId || !PlaylistLink.IsPlaylistActive())
            {
                // 把整个歌单注入游戏原生播放列表
                // （游戏选歌列表 UI 自动显示网易云歌，切歌键指向它；播放走按需加载）
                PlaylistLink.InjectPlaylist(new List<SongInfo>(_songs), _selected);
                PlaylistLink.InjectedPlaylistId = _currentPlaylistId;
            }
            else
            {
                // 已注入：点播位置超出注入窗口时先扩窗，再按索引播放
                if (_selected >= PlaylistLink.InjectedCount)
                {
                    PlaylistLink.TryExtendWindow(_selected + 1);
                }
                var service = MusicServicePatches.CurrentInstance;
                if (service != null && service.CurrentPlayList != null && _selected < service.CurrentPlayList.Count)
                {
                    service.PlayMusicInPlaylist(_selected);
                }
            }
        }

        // ---------------- 搜索 ----------------

        /// <summary>进入搜索视图。</summary>
        private static void EnterSearch()
        {
            _view = View.Search;
            _selected = 0;
            _scrollOffset = 0;
            _importingLink = false;
            _searchDirty = false; // 新进入：输入为空，无脏状态
            _viewSwitchTime = Time.unscaledTime;
        }

        /// <summary>进入"导入歌单链接"模式（复用搜索视图的输入/粘贴基础，Enter 走导入）。</summary>
        private static void EnterImportLink()
        {
            _view = View.Search;
            _selected = 0;
            _scrollOffset = 0;
            _importingLink = true;
            _searchDirty = false;
            _searchQuery = "";
            _searchResults.Clear();
            _searchError = null;
            _viewSwitchTime = Time.unscaledTime;
        }

        /// <summary>
        /// 导入歌单链接：从粘贴内容中无感提取网易云歌单 URL → playlistId →
        /// 后台拉取整单歌曲 → 注入游戏原生播放列表并播放 → 回到歌单视图。
        /// 支持分享文案混排（"分享歌单: xxx https://music.163.com/m/playlist?id=..."）自动去噪。
        /// </summary>
        private static void DoImportLink()
        {
            var q = _searchQuery.Trim();
            if (q.Length == 0 || Plugin.Bridge == null)
            {
                if (Plugin.Bridge == null) ShowToast("桥接未初始化");
                return;
            }
            if (!TryExtractPlaylistId(q, out var playlistId))
            {
                ShowToast("未识别到歌单链接");
                return;
            }
            if (_searchLoading) return;
            _searchLoading = true;
            _searchError = null;

            Task.Run(() =>
            {
                try
                {
                    var songs = Plugin.Bridge.GetPlaylistSongs(playlistId, true);
                    string name = "歌单 " + playlistId;
                    if (songs != null && songs.Count > 0)
                    {
                        try
                        {
                            var detail = Plugin.Bridge.GetPlaylistDetail(playlistId);
                            if (detail != null && !string.IsNullOrEmpty(detail.Name)) name = detail.Name;
                        }
                        catch { }
                    }
                    var err = Plugin.Bridge?.LastError();
                    return (songs, name, err);
                }
                catch (Exception ex)
                {
                    return ((List<SongInfo>)null, "歌单 " + playlistId, ex.Message);
                }
            }).ContinueWith(t =>
            {
                var (songs, name, err) = t.Result;
                // 注入与 UI 状态更新涉及 Unity API → 必须在主线程执行
                RunOnMain(() =>
                {
                    _searchLoading = false;
                    if (songs == null || songs.Count == 0)
                    {
                        _searchError = "导入失败（" + (err ?? "未知错误") + "）";
                        return;
                    }

                    // 保存到本地存档（重启后面板仍可见、可恢复注入）
                    PlaylistStore.Upsert(playlistId, name, songs);
                    _imported = PlaylistStore.Snapshot();

                    _currentPlaylistId = playlistId;
                    PlaylistLink.InjectedPlaylistId = playlistId;
                    PlaylistLink.InjectPlaylist(songs, 0);

                    // 回到歌单视图（切到导入分组，让用户看到刚导入的歌单）
                    _view = View.Playlists;
                    _group = PlaylistGroup.Imported;
                    _imported = PlaylistStore.Snapshot();
                    _selected = 0;
                    _scrollOffset = 0;
                    _importingLink = false;
                    _viewSwitchTime = Time.unscaledTime;
                    ShowToast($"已导入「{Truncate(name, 14)}」（{songs.Count} 首）并保存到本地");
                });
            });
        }

        /// <summary>
        /// 从任意粘贴文本中提取网易云歌单 id（去噪）：
        /// 优先 playlist?id=xxx，再兜底 music.163.com 链接里的 id，最后纯长数字。
        /// </summary>
        private static bool TryExtractPlaylistId(string text, out long playlistId)
        {
            playlistId = 0;
            if (string.IsNullOrEmpty(text)) return false;

            var m = Regex.Match(text, @"playlist\?id=(\d+)", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                m = Regex.Match(text, @"music\.163\.com[^，。;\s]*?[?&]id=(\d+)", RegexOptions.IgnoreCase);
            }
            if (!m.Success)
            {
                m = Regex.Match(text, @"(?<!\d)\d{6,}(?!\d)"); // 兜底：纯长数字（歌单 id 一般 8 位以上）
            }
            return m.Success && long.TryParse(m.Groups[1].Value, out playlistId);
        }

        /// <summary>执行搜索（后台线程调 DLL，结果回填主线程）。</summary>
        private static void DoSearch()
        {
            var q = _searchQuery.Trim();
            if (q.Length == 0 || Plugin.Bridge == null) return;
            if (_searchLoading) return;
            _searchLoading = true;
            _searchError = null;
            _pendingSearchQuery = q;

            Task.Run(() =>
            {
                try { return Plugin.Bridge.SearchSongs(q, 30); }
                catch { return null; }
            }).ContinueWith(t =>
            {
                _searchLoading = false;
                if (t.Result == null)
                {
                    _searchError = "搜索失败（" + (Plugin.Bridge?.LastError() ?? "未知错误") + "）";
                    return;
                }
                _searchResults = t.Result;
                _selected = 0;
                _scrollOffset = 0;
                // 结果与当前输入一致才算"已搜索过"（期间用户又改词则保持脏，Enter 仍触发搜索）
                if (_searchQuery.Trim() == _pendingSearchQuery) _searchDirty = false;
                if (_searchResults.Count == 0) _searchError = "没有找到相关歌曲";
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>播放搜索结果中的所选歌：整体注入（可切歌）+ 播放所选。</summary>
        private static void PlaySearchResult()
        {
            if (_selected < 0 || _selected >= _searchResults.Count) return;
            // 搜索结果当作一个"临时歌单"注入（可切歌），播放所选
            PlaylistLink.InjectPlaylist(new List<SongInfo>(_searchResults), _selected);
            PlaylistLink.InjectedPlaylistId = -1; // 搜索结果不是歌单，下次点歌单会重新注入
        }

        // ---------------- 登录二维码 ----------------

        /// <summary>打开登录视图时启动二维码登录流程。</summary>
        private static void StartQrFlow()
        {
            if (Plugin.Bridge == null || !Plugin.Bridge.IsInitialized) return;
            _qrHint = "正在获取登录二维码...";
            _qrUrl = null;
            if (_qrTexture != null) { UnityEngine.Object.Destroy(_qrTexture); _qrTexture = null; }

            Task.Run(() =>
            {
                try
                {
                    var state = Plugin.Bridge.StartQrLogin();
                    return state?.QrCodeUrl;
                }
                catch { return null; }
            }).ContinueWith(t =>
            {
                var url = t.Result;
                if (string.IsNullOrEmpty(url))
                {
                    _qrHint = "获取二维码失败，请重试";
                    return;
                }
                _qrUrl = url;
                _qrTexture = BuildQrTexture(url, 220);
                _qrHint = "请用网易云 App 扫一扫登录";
                _qrNextPollTime = 0f;
                _qrPolling = true;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>把二维码 URL 渲染成 Texture2D（QRCoder 矩阵 → 像素）。</summary>
        private static Texture2D BuildQrTexture(string url, int size)
        {
            try
            {
                var gen = new QRCodeGenerator();
                var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.L);
                var matrix = data.ModuleMatrix; // List<List<bool>>
                int n = matrix.Count;
                var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
                var scale = Mathf.Max(1, size / n);
                var pixels = new Color[size * size];
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        int mx = Mathf.Clamp(x / scale, 0, n - 1);
                        int my = Mathf.Clamp((size - 1 - y) / scale, 0, n - 1); // 上下翻转对齐
                        bool dark = matrix[my][mx];
                        pixels[y * size + x] = dark ? new Color(0f, 0f, 0f, 1f) : new Color(1f, 1f, 1f, 1f);
                    }
                }
                tex.SetPixels(pixels);
                tex.Apply();
                return tex;
            }
            catch (Exception ex)
            {
                Plugin.LogWarn("[Netease] 二维码生成失败: " + ex.Message);
                return null;
            }
        }

        /// <summary>每帧轮询登录状态（在 Tick 里调用）。</summary>
        private static void PollQrLogin()
        {
            if (!_qrPolling || _windowOpen == false) return;
            if (_qrUrl == null) return;
            if (Time.unscaledTime < _qrNextPollTime) return;
            _qrNextPollTime = Time.unscaledTime + 2f; // 每 2 秒查一次

            Task.Run(() =>
            {
                try { return Plugin.Bridge.CheckQrLogin(); }
                catch { return null; }
            }).ContinueWith(t =>
            {
                var state = t.Result;
                if (state == null) { _qrHint = "查询失败，稍后重试"; return; }
                switch (state.StatusCode)
                {
                    case 800: _qrHint = "二维码已失效，正在重新获取..."; StartQrFlow(); break;
                    case 801: _qrHint = "请用网易云 App 扫一扫登录"; break;
                    case 802: _qrHint = "已扫码，请在手机上确认"; break;
                    case 803:
                        _qrHint = "登录成功！";
                        _qrPolling = false;
                        OnQrLoginSuccess();
                        break;
                    default: _qrHint = $"状态 {state.StatusCode}"; break;
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>
        /// 捕捉运行中途掉登录：每 2 秒检查一次 Bridge.IsLoggedIn（纯内存读，无网络阻塞）。
        /// 一旦发现从"已登录"变为"未登录"，自动弹出面板并展示登录二维码提示。
        /// </summary>
        private static void CheckLoginSession()
        {
            if (Plugin.Bridge == null || !Plugin.Bridge.IsInitialized) return;
            if (Time.unscaledTime - _lastLoginCheckTime < 2f) return;
            _lastLoginCheckTime = Time.unscaledTime;

            bool loggedIn = Plugin.Bridge.IsLoggedIn;
            if (!_loginStateInited)
            {
                _loginStateInited = true;
                _wasLoggedIn = loggedIn;
                return;
            }
            if (_wasLoggedIn && !loggedIn)
            {
                _wasLoggedIn = false;
                Plugin.LogWarn("[Netease] 检测到登录态已失效，自动弹出扫码登录提示");
                NotifyLoginRequired("网易云登录已过期，请重新扫码登录");
            }
            else if (loggedIn)
            {
                _wasLoggedIn = true;
            }
        }

        /// <summary>
        /// 登录失效或未登录需要扫码时调用（主线程）：自动展开面板切到二维码登录页并给出明显提示。
        /// 内置 15 秒防打扰冷却（若面板已在登录页则只刷新提示，不重复拉二维码）。
        /// </summary>
        public static void NotifyLoginRequired(string reason)
        {
            RunOnMain(() =>
            {
                var msg = string.IsNullOrEmpty(reason) ? "网易云登录已失效，请重新扫码登录" : reason;
                if (_windowOpen && _view == View.Login)
                {
                    ShowToast(msg, 5f);
                    return;
                }
                if (Time.unscaledTime - _lastLoginPromptTime < 15f)
                {
                    ShowToast(msg, 4f);
                    return;
                }
                _lastLoginPromptTime = Time.unscaledTime;
                _windowOpen = true;
                _view = View.Login;
                _selected = 0;
                _scrollOffset = 0;
                _viewSwitchTime = Time.unscaledTime;
                _warmupActive = true;
                _warmupRows = 3;
                StartQrFlow();
                ShowToast(msg, 6f);
                Plugin.LogInfo("[Netease] 已弹出登录二维码提示: " + msg);
            });
        }

        /// <summary>二维码登录成功：刷新登录态、加载歌单、进入歌单视图。</summary>
        private static void OnQrLoginSuccess()
        {
            try { Plugin.Bridge.RefreshLogin(); } catch { }
            _wasLoggedIn = true;
            _loginStateInited = true;
            Plugin.ResetAfterLogin();
            _view = View.Playlists;
            _selected = 0;
            _scrollOffset = 0;
            _viewSwitchTime = Time.unscaledTime;
            _qrUrl = null;
            _qrTexture = null;
            ShowToast("登录成功");
        }

        /// <summary>退出登录：清状态并回到登录视图。</summary>
        private static void LogoutAccount()
        {
            _wasLoggedIn = false;
            try
            {
                var ok = Plugin.Bridge != null && Plugin.Bridge.Logout();
                ShowToast(ok ? "已退出账号" : "退出失败");
            }
            catch { ShowToast("退出失败"); }

            ClearDaily();
            Plugin.OwnUserId = 0;
            // 清空本地数据
            _mine.Clear();
            _collected.Clear();
            _songs.Clear();
            _qrUrl = null;
            _qrTexture = null;
            _view = View.Login;
            _selected = 0;
            _scrollOffset = 0;
            _viewSwitchTime = Time.unscaledTime;
            StartQrFlow();
        }

        private static void HandleClick(Vector2 p)
        {
            // 菜单展开时：点菜单项执行，点其他任何地方只收起菜单（这一击不再穿透到下面的行）
            if (_menuOpen)
            {
                for (int i = 0; i < MenuItemCount; i++)
                {
                    if (RMenuItem(i).Contains(p))
                    {
                        ClickMenuItem(i, p);
                        return;
                    }
                }
                _menuOpen = false; // 包括再点一次 ··· = 收起
                return;
            }

            // 点击必须落在面板内部
            if (!WindowRect.Contains(p)) return;

            if (RClose().Contains(p))
            {
                Toggle();
                return;
            }

            if (_view == View.Playlists)
            {
                if (RSearch().Contains(p)) { EnterSearch(); return; }
                if (RMore().Contains(p)) { _menuOpen = true; return; }
                for (int i = 0; i <= (int)PlaylistGroup.Imported; i++)
                {
                    if (RTab(i).Contains(p)) { SetGroup((PlaylistGroup)i); return; }
                }
            }

            if ((_view == View.Songs || _view == View.Search) && RBack().Contains(p))
            {
                GoBack();
                return;
            }

            if (_view == View.Search && RSearchBtn().Contains(p))
            {
                if (_importingLink) DoImportLink();
                else DoSearch();
                return;
            }

            // 列表行
            float rowsTop = ListTop();
            if (p.y < rowsTop || p.y >= ListBottom()) return;
            int row = (int)((p.y - rowsTop) / LineH);
            if (row < 0 || row >= ListVisibleLines()) return;
            // 视图刚切换（如点击歌单进入歌曲列表）后的短暂窗口内忽略行点击，
            // 防止"双击歌单"的第二击落在新视图同一位置 → 误播放那一行
            if (Time.unscaledTime - _viewSwitchTime < 0.4f) return;
            int idx = _scrollOffset + row;
            if (idx >= ListCount()) return;

            // 导入歌单行尾 ✕
            if (_view == View.Playlists && _group == PlaylistGroup.Imported && idx > 0 &&
                RDelete(RRow(row)).Contains(p) && idx - 1 < _imported.Count)
            {
                DeleteImported(_imported[idx - 1].Id);
                return;
            }

            // 歌曲行尾 ♥：只切换喜欢，不播放
            var heartSong = SongAtRow(idx);
            if (heartSong != null && _likesLoaded && RHeart(RRow(row)).Contains(p))
            {
                _selected = idx;
                ToggleLike(heartSong);
                return;
            }

            _selected = idx;
            if (_view == View.Search && !_importingLink)
            {
                PlaySearchResult(); // 点哪行播哪行（不因脏状态改判为搜索）
            }
            else
            {
                Activate();
            }
        }

        // ---------------- 数据加载 ----------------

        private static void LoadSongs(long playlistId)
        {
            _currentPlaylistId = playlistId;
            _songsLoading = true;
            _songsLoadError = null;
            _songs.Clear();
            _selected = 0;
            _scrollOffset = 0;
            _view = View.Songs;
            _viewSwitchTime = Time.unscaledTime;

            Task.Run(() =>
            {
                try
                {
                    var songs = Plugin.Bridge?.GetPlaylistSongs(playlistId, true);
                    RunOnMain(() =>
                    {
                        if (_view != View.Songs || _currentPlaylistId != playlistId) return;
                        _songs.Clear();
                        if (songs != null) _songs.AddRange(songs);
                        _songsLoading = false;
                    });
                    // 「我喜欢」状态由 TickLikes 按账号统一加载（驱动游戏星星）
                    Plugin.LogInfo($"[Netease] 歌单歌曲加载完成: {songs?.Count ?? 0} 首");
                }
                catch (Exception ex)
                {
                    RunOnMain(() =>
                    {
                        if (_view != View.Songs || _currentPlaylistId != playlistId) return;
                        _songsLoading = false;
                        _songsLoadError = ex.Message;
                    });
                    Plugin.LogWarn("[Netease] 歌单歌曲加载失败: " + ex.Message);
                }
            });
        }

        /// <summary>由 Plugin 在歌单同步完成后调用（后台线程）。</summary>
        public static void OnPlaylistsLoaded(List<PlaylistInfo> all)
        {
            lock (_mine)
            {
                _mine.Clear();
                _collected.Clear();
                foreach (var p in all)
                {
                    if (p.IsMine) _mine.Add(p); else _collected.Add(p);
                }
            }
        }

        private static void ShowToast(string msg, float duration = 2.5f)
        {
            _toast = msg;
            _toastUntil = Time.unscaledTime + duration;
        }

        // ---------------- 布局（绘制与点击判定共用同一套矩形，改一处两边同步） ----------------

        private static float Wx => WindowRect.x;
        private static float Wy => WindowRect.y;
        private static float Ww => WindowRect.width;
        private static float Wh => WindowRect.height;

        /// <summary>右上角：关闭。</summary>
        private static Rect RClose() => new Rect(Wx + Ww - 40, Wy + 10, 28, 26);
        /// <summary>右上角：更多菜单（仅歌单视图）。</summary>
        private static Rect RMore() => new Rect(Wx + Ww - 76, Wy + 10, 32, 26);
        /// <summary>右上角：搜索（仅歌单视图）。</summary>
        private static Rect RSearch() => new Rect(Wx + Ww - 124, Wy + 10, 44, 26);
        /// <summary>左上角返回（歌曲/搜索视图：整段"‹ 标题"都可点）。</summary>
        private static Rect RBack() => new Rect(Wx + 10, Wy + 10, Ww - 70, 26);
        /// <summary>分组标签页。</summary>
        private static Rect RTab(int i) => new Rect(Wx + 12 + i * 52, Wy + 44, 48, 28);
        /// <summary>搜索/导入输入框。</summary>
        private static Rect RSearchBox() => new Rect(Wx + 12, Wy + 48, Ww - 24, 32);
        /// <summary>输入框内右侧的"搜索/导入"按钮。</summary>
        private static Rect RSearchBtn() { var b = RSearchBox(); return new Rect(b.xMax - 56, b.y, 56, b.height); }

        /// <summary>··· 菜单条目。歌词开关打开时，下面展开上下句 / 翻译 / 字号三行设置。</summary>
        private enum MenuEntry { Import, Lyrics, LyricContext, LyricTrans, LyricSize, Restore, Logout }
        private static readonly MenuEntry[] MenuExpanded =
            { MenuEntry.Import, MenuEntry.Lyrics, MenuEntry.LyricContext, MenuEntry.LyricTrans, MenuEntry.LyricSize, MenuEntry.Restore, MenuEntry.Logout };
        private static readonly MenuEntry[] MenuCollapsed =
            { MenuEntry.Import, MenuEntry.Lyrics, MenuEntry.Restore, MenuEntry.Logout };
        private static MenuEntry[] MenuEntries => LyricOverlay.Enabled ? MenuExpanded : MenuCollapsed;
        private static int MenuItemCount => MenuEntries.Length;

        private static readonly string[] SegContext = { "关", "显示" };
        private static readonly string[] SegTrans = { "关", "当前句" };
        private static readonly string[] SegSize = { "小", "中", "大" };

        private static string MenuItemLabel(MenuEntry e)
        {
            switch (e)
            {
                case MenuEntry.Import: return "导入歌单链接";
                case MenuEntry.Lyrics: return "歌词";
                case MenuEntry.LyricContext: return "上下句";
                case MenuEntry.LyricTrans: return "翻译";
                case MenuEntry.LyricSize: return "字号";
                case MenuEntry.Restore: return "切回游戏自带音乐";
                default: return "退出登录";
            }
        }

        /// <summary>设置行的分段选项与当前选中项；非设置行返回 null。</summary>
        private static string[] MenuSegments(MenuEntry e, out int current)
        {
            switch (e)
            {
                case MenuEntry.LyricContext: current = LyricOverlay.ShowContext ? 1 : 0; return SegContext;
                case MenuEntry.LyricTrans: current = LyricOverlay.Translate ? 1 : 0; return SegTrans;
                case MenuEntry.LyricSize: current = LyricOverlay.Size; return SegSize;
                default: current = -1; return null;
            }
        }

        private const float MenuItemH = 30f;
        private static Rect RMenu()
        {
            var m = RMore();
            float w = 220f;
            return new Rect(m.xMax - w, m.yMax + 4, w, MenuItemCount * MenuItemH + 8);
        }
        private static Rect RMenuItem(int i)
        {
            var r = RMenu();
            return new Rect(r.x + 4, r.y + 4 + i * MenuItemH, r.width - 8, MenuItemH);
        }
        /// <summary>设置行右侧分段控件的第 k 段（共 n 段）。</summary>
        private static Rect RMenuSegment(Rect row, int k, int n)
        {
            float x0 = row.x + 62f, w = row.xMax - 6f - x0;
            float seg = w / n;
            return new Rect(x0 + k * seg, row.y + 4, seg, row.height - 8);
        }
        /// <summary>歌词开关的滑块轨道。</summary>
        private static Rect RMenuSwitch(Rect row) => new Rect(row.xMax - 42f, row.y + 6f, 32f, 18f);

        /// <summary>列表区顶部（各视图不同）。</summary>
        private static float ListTop()
        {
            switch (_view)
            {
                case View.Playlists: return Wy + 82f;
                case View.Search: return Wy + 92f;
                default: return Wy + 50f;
            }
        }

        /// <summary>列表区底部（底栏上方）。</summary>
        private static float ListBottom() => Wy + Wh - FooterH - 4f;

        private static Rect RRow(int i) => new Rect(Wx + 8, ListTop() + i * LineH, Ww - 16, LineH - 2);

        // ---------------- 渲染 ----------------

        private static bool Hover(Rect r) => _pointerValid && r.Contains(_pointer);

        /// <summary>纯文字按钮：常态灰，悬停提亮。</summary>
        private static void TextButton(Rect r, string text, bool active = false)
        {
            bool hot = Hover(r);
            if (hot) GUI.Box(r, GUIContent.none, _hoverBg);
            _iconStyle.normal.textColor = active || hot ? ColText : ColMuted;
            GUI.Label(r, text, _iconStyle);
        }

        private static void Divider(float y)
        {
            GUI.DrawTexture(new Rect(Wx + 12, y, Ww - 24, 1), _lineTex);
        }

        private static void DrawHeader()
        {
            if (_view == View.Songs || _view == View.Search)
            {
                string title = _view == View.Songs
                    ? (string.IsNullOrEmpty(_currentPlaylistName) ? "歌单" : _currentPlaylistName)
                    : (_importingLink ? "导入歌单" : "搜索");
                var back = RBack();
                _titleStyle.normal.textColor = Hover(back) ? ColAccent : ColText;
                GUI.Label(back, "‹  " + Truncate(title, 22), _titleStyle);
            }
            else
            {
                _titleStyle.normal.textColor = ColText;
                GUI.Label(new Rect(Wx + 16, Wy + 10, 120, 26), "网易云音乐", _titleStyle);
                string nick = CachedNickname();
                if (nick.Length > 0)
                {
                    _smallStyle.normal.textColor = ColFaint;
                    GUI.Label(new Rect(Wx + 108, Wy + 14, Ww - 250, 20), Truncate(nick, 14), _smallStyle);
                }
            }

            if (_view == View.Playlists)
            {
                TextButton(RSearch(), "搜索");
                TextButton(RMore(), "···", _menuOpen);

                for (int i = 0; i <= (int)PlaylistGroup.Imported; i++)
                {
                    var r = RTab(i);
                    bool sel = _group == (PlaylistGroup)i;
                    _tabStyle.normal.textColor = sel ? ColText : Hover(r) ? ColSub : ColMuted;
                    GUI.Label(r, TabNames[i], _tabStyle);
                    if (sel) GUI.DrawTexture(new Rect(r.x + 14, r.yMax - 3, r.width - 28, 2), _accentTex);
                }
                Divider(Wy + 76f);
            }
            else
            {
                Divider(Wy + 44f);
            }
            TextButton(RClose(), "✕");
        }

        private static readonly string[] TabNames = { "我的", "收藏", "导入" };

        private static void DrawLogin()
        {
            float cx = Wx + Ww / 2f;
            float top = Wy + 72f;
            const float size = 196f;

            if (_qrTexture != null)
            {
                // 白底留边，二维码在深色面板上更好扫
                var bg = new Rect(cx - size / 2f - 10, top - 10, size + 20, size + 20);
                GUI.Box(bg, GUIContent.none, _qrBg);
                GUI.DrawTexture(new Rect(cx - size / 2f, top, size, size), _qrTexture);
                _centerStyle.normal.textColor = ColSub;
                GUI.Label(new Rect(Wx + 20, top + size + 24, Ww - 40, 22), _qrHint, _centerStyle);
            }
            else
            {
                _centerStyle.normal.textColor = ColSub;
                GUI.Label(new Rect(Wx + 20, top + 60, Ww - 40, 22),
                    string.IsNullOrEmpty(_qrHint) ? "正在获取二维码…" : _qrHint, _centerStyle);
            }
        }

        private static void DrawPlaylists()
        {
            int visible = RenderLines();
            if (_group == PlaylistGroup.Imported)
            {
                // 导入分组：本地保存的链接导入歌单（快照引用，遍历无需加锁）
                for (int i = 0; i < visible; i++)
                {
                    int logical = _scrollOffset + i;
                    var rect = RRow(i);
                    if (logical == 0)
                    {
                        DrawRow(rect, logical, "漫游FM", "私人推荐", true);
                        continue;
                    }
                    int idx = logical - 1;
                    if (idx >= _imported.Count) break;
                    var stored = _imported[idx];
                    // 删除键只在选中/悬停的行上出现，平时不打扰
                    bool showDel = _selected == logical || Hover(rect);
                    DrawRow(rect, logical, stored.Name, showDel ? null : stored.SongCount.ToString(), true);
                    if (showDel)
                    {
                        var del = RDelete(rect);
                        _metaStyle.normal.textColor = Hover(del) ? ColDanger : ColMuted;
                        GUI.Label(del, "✕", _metaStyle);
                    }
                }
                if (_imported.Count == 0 && visible > 1)
                {
                    _smallStyle.normal.textColor = ColFaint;
                    GUI.Label(new Rect(Wx + 20, RRow(1).y + 6, Ww - 40, 20), "还没有导入的歌单，可在右上角 ··· 中导入链接", _smallStyle);
                }
                return;
            }

            lock (_mine)
            {
                var list = _group == PlaylistGroup.Mine ? _mine : _collected;
                for (int i = 0; i < visible; i++)
                {
                    int logical = _scrollOffset + i;
                    var rect = RRow(i);
                    if (logical == 0)
                    {
                        // 置顶固定项：漫游FM（个人 FM 推荐）
                        DrawRow(rect, logical, "漫游FM", "私人推荐", true);
                        continue;
                    }
                    if (_group == PlaylistGroup.Mine && logical == 1)
                    {
                        DrawRow(rect, logical, "每日推荐", dailyTask != null ? "更新中" : "点击刷新", true);
                        continue;
                    }
                    int idx = logical - (_group == PlaylistGroup.Mine ? 2 : 1);
                    if (idx >= list.Count) break;
                    var pl = list[idx];
                    DrawRow(rect, logical, pl.Name, pl.SongCount.ToString(), pl.CoverUrl != null);
                }
            }
        }

        /// <summary>导入歌单行尾的删除热区。</summary>
        private static Rect RDelete(Rect row) => new Rect(row.xMax - 34, row.y, 30, row.height);

        private static void DrawSearch()
        {
            var box = RSearchBox();
            GUI.Box(box, GUIContent.none, _inputBg);
            bool empty = _searchQuery.Length == 0;
            string caret = Time.frameCount % 60 < 30 ? "▏" : " ";
            var textRect = new Rect(box.x + 10, box.y, box.width - 72, box.height);
            if (empty)
            {
                _inputStyle.normal.textColor = ColFaint;
                GUI.Label(textRect, caret + (_importingLink ? "粘贴网易云歌单链接" : "输入歌名或歌手"), _inputStyle);
            }
            else
            {
                _inputStyle.normal.textColor = ColText;
                GUI.Label(textRect, TruncateLeft(_searchQuery, 20) + caret, _inputStyle);
            }
            var btn = RSearchBtn();
            _iconStyle.normal.textColor = Hover(btn) ? ColText : ColAccent;
            GUI.Label(btn, _importingLink ? "导入" : "搜索", _iconStyle);

            float top = ListTop();
            if (_searchLoading)
            {
                _smallStyle.normal.textColor = ColSub;
                GUI.Label(new Rect(Wx + 20, top + 6, Ww - 40, 20), "正在搜索…", _smallStyle);
                return;
            }
            if (_searchError != null)
            {
                _smallStyle.normal.textColor = ColDanger;
                GUI.Label(new Rect(Wx + 20, top + 6, Ww - 40, 20), _searchError, _smallStyle);
                return;
            }
            int visible = RenderLines();
            for (int i = 0; i < visible; i++)
            {
                int idx = _scrollOffset + i;
                if (idx >= _searchResults.Count) break;
                var s = _searchResults[idx];
                var row = RRow(i);
                DrawRow(row, idx, $"{s.Name}  ·  {s.ArtistName}", null, true, HeartSlotW);
                DrawHeart(row, s);
            }
        }

        private static void DrawSongs()
        {
            float top = ListTop();
            if (_songsLoading)
            {
                _smallStyle.normal.textColor = ColSub;
                GUI.Label(new Rect(Wx + 20, top + 6, Ww - 40, 20), "正在加载歌曲…", _smallStyle);
                return;
            }
            if (_songsLoadError != null)
            {
                _smallStyle.normal.textColor = ColDanger;
                GUI.Label(new Rect(Wx + 20, top + 6, Ww - 40, 20), "加载失败：" + _songsLoadError, _smallStyle);
                return;
            }
            lock (_songs)
            {
                int visible = RenderLines();
                for (int i = 0; i < visible; i++)
                {
                    int idx = _scrollOffset + i;
                    if (idx >= _songs.Count) break;
                    var s = _songs[idx];
                    var row = RRow(i);
                    DrawRow(row, idx, $"{s.Name}  ·  {s.ArtistName}", null, true, HeartSlotW);
                    DrawHeart(row, s);
                }
            }
        }

        /// <summary>
        /// 列表行：扁平无边框。悬停轻微提亮；选中 = 浅底 + 左侧琥珀色细条。meta 为右侧灰色小字（可空）。
        /// </summary>
        private static void DrawRow(Rect rect, int idx, string label, string meta, bool enabled, float tailW = 0f)
        {
            bool sel = idx == _selected;
            if (sel)
            {
                GUI.Box(rect, GUIContent.none, _selectedBg);
                GUI.DrawTexture(new Rect(rect.x + 2, rect.y + 7, 2, rect.height - 14), _accentTex);
            }
            else if (Hover(rect))
            {
                GUI.Box(rect, GUIContent.none, _hoverBg);
            }

            float metaW = string.IsNullOrEmpty(meta) ? 0f : 64f;
            _rowStyle.normal.textColor = sel ? ColText : enabled ? ColSub : ColFaint;
            GUI.Label(new Rect(rect.x + 12, rect.y, rect.width - 20 - metaW - tailW, rect.height), label ?? "", _rowStyle);
            if (metaW > 0f)
            {
                _metaStyle.normal.textColor = sel ? ColSub : ColFaint;
                GUI.Label(new Rect(rect.xMax - metaW - 10, rect.y, metaW, rect.height), meta, _metaStyle);
            }
        }

        /// <summary>
        /// 底栏：提示 / 加载状态 / toast 共用一行，优先级 toast &gt; 加载状态 &gt; 操作提示。
        /// </summary>
        private static void DrawFooter()
        {
            var r = new Rect(Wx + 16, Wy + Wh - FooterH, Ww - 32, FooterH - 4);
            string text;
            Color color;
            if (_toast.Length > 0 && Time.unscaledTime <= _toastUntil)
            {
                text = _toast;
                color = ColText;
            }
            else if (MusicImporter.Current != null &&
                     (MusicImporter.Current.State == MusicImporter.ImportState.FetchingUrl ||
                      MusicImporter.Current.State == MusicImporter.ImportState.Downloading))
            {
                var imp = MusicImporter.Current;
                string what = imp.State == MusicImporter.ImportState.FetchingUrl ? "正在获取播放地址" : "正在缓冲";
                text = $"{what}：{Truncate(imp.Song?.Name ?? "", 20)}";
                color = ColAccent;
            }
            else
            {
                text = FooterHint();
                color = ColFaint;
            }
            Divider(r.y - 4);
            _smallStyle.normal.textColor = color;
            GUI.Label(r, text, _smallStyle);
        }

        private static string FooterHint()
        {
            switch (_view)
            {
                case View.Login: return "用网易云音乐 App 扫码登录 · F6 关闭";
                case View.Songs: return "Enter 播放 · 点红心喜欢 · 右键收藏到歌单";
                case View.Search:
                    return _importingLink
                        ? "Ctrl+V 粘贴链接 · Enter 导入 · ← 返回"
                        : "Enter 搜索/播放 · 点红心喜欢 · 右键收藏";
                default:
                    return _group == PlaylistGroup.Imported
                        ? "Enter 打开 · Delete 删除 · → 切换分组"
                        : "↑↓ 选择 · Enter 打开 · → 切换分组";
            }
        }

        private static void DrawMenu()
        {
            if (!_menuOpen || _view != View.Playlists) return;
            GUI.Box(RMenu(), GUIContent.none, _menuBg);
            var entries = MenuEntries;
            for (int i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                var r = RMenuItem(i);
                var segs = MenuSegments(e, out int cur);
                if (segs != null)
                {
                    // 设置行：左侧缩进小标题 + 右侧分段选择
                    _smallStyle.normal.textColor = ColMuted;
                    GUI.Label(new Rect(r.x + 22, r.y, 40, r.height), MenuItemLabel(e), _smallStyle);
                    for (int k = 0; k < segs.Length; k++)
                    {
                        var sr = RMenuSegment(r, k, segs.Length);
                        bool on = k == cur, segHot = Hover(sr);
                        if (on) GUI.Box(sr, GUIContent.none, _selectedBg);
                        else if (segHot) GUI.Box(sr, GUIContent.none, _hoverBg);
                        _centerStyle.normal.textColor = on ? ColAccent : segHot ? ColText : ColMuted;
                        GUI.Label(sr, segs[k], _centerStyle);
                    }
                    continue;
                }

                bool hot = Hover(r);
                if (hot) GUI.Box(r, GUIContent.none, _hoverBg);
                bool danger = e == MenuEntry.Logout;
                _rowStyle.normal.textColor = danger ? (hot ? ColDanger : ColMuted) : (hot ? ColText : ColSub);
                GUI.Label(new Rect(r.x + 10, r.y, r.width - 14, r.height), MenuItemLabel(e), _rowStyle);
                if (e == MenuEntry.Lyrics)
                {
                    bool on = LyricOverlay.Enabled;
                    var track = RMenuSwitch(r);
                    GUI.Box(track, GUIContent.none, on ? _switchOnBg : _switchOffBg);
                    GUI.Box(new Rect(on ? track.xMax - 16f : track.x + 2f, track.y + 2f, 14f, 14f), GUIContent.none, _switchKnob);
                }
            }
        }

        /// <summary>点菜单第 i 项。歌词相关设置点完不收起菜单，方便连续调整。</summary>
        private static void ClickMenuItem(int i, Vector2 p)
        {
            var e = MenuEntries[i];
            var segs = MenuSegments(e, out _);
            if (segs != null)
            {
                var row = RMenuItem(i);
                for (int k = 0; k < segs.Length; k++)
                {
                    if (!RMenuSegment(row, k, segs.Length).Contains(p)) continue;
                    switch (e)
                    {
                        case MenuEntry.LyricContext: LyricOverlay.ShowContext = k == 1; break;
                        case MenuEntry.LyricTrans: LyricOverlay.Translate = k == 1; break;
                        case MenuEntry.LyricSize: LyricOverlay.Size = k; break;
                    }
                    Plugin.LogInfo($"[Lyrics] {e} -> {segs[k]}");
                }
                return;
            }

            switch (e)
            {
                case MenuEntry.Lyrics:
                    LyricOverlay.Enabled = !LyricOverlay.Enabled;
                    Plugin.LogInfo("[Lyrics] Enabled " + LyricOverlay.Enabled);
                    return; // 不收起：打开后直接在下面展开设置
                case MenuEntry.Import:
                    _menuOpen = false;
                    EnterImportLink();
                    return;
                case MenuEntry.Restore:
                    _menuOpen = false;
                    ShowToast(PlaylistLink.RestoreGameMusicTag()
                        ? "已切回游戏自带音乐"
                        : "切回失败，请在游戏标签下拉框选择「全部」");
                    return;
                case MenuEntry.Logout:
                    _menuOpen = false;
                    LogoutAccount();
                    return;
            }
        }

        /// <summary>昵称缓存：GetUserInfo 是 P/Invoke + JSON 反序列化，不能每次 OnGUI 都调。</summary>
        private static string CachedNickname()
        {
            if (Time.unscaledTime < _nickRefreshAt) return _nickCache;
            _nickRefreshAt = Time.unscaledTime + 3f;
            _nickCache = "";
            try
            {
                if (Plugin.Bridge != null && Plugin.Bridge.IsLoggedIn)
                {
                    var info = Plugin.Bridge.GetUserInfo();
                    if (info != null && info.TryGetValue("nickname", out var n)) _nickCache = n?.ToString() ?? "";
                }
            }
            catch { }
            return _nickCache;
        }

        /// <summary>保留末尾（输入框里光标在末尾，超长时显示最后几个字）。</summary>
        private static string TruncateLeft(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return "…" + s.Substring(s.Length - max);
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return s.Substring(0, max) + "…";
        }

        // ---------------- Win32 坐标 ----------------

        private static bool TryGetClientPoint(out Vector2 point)
        {
            point = default;
            var hwnd = FindGameWindow();
            if (hwnd == IntPtr.Zero) return false;
            GetCursorPos(out var pt);
            if (!ScreenToClient(hwnd, ref pt)) return false;
            GetClientRect(hwnd, out var rc);
            if (rc.R <= 0 || rc.B <= 0) return false;
            point = new Vector2(pt.X * (Screen.width / (float)rc.R), pt.Y * (Screen.height / (float)rc.B));
            return true;
        }

        private static IntPtr FindGameWindow()
        {
            if (_gameHwnd != IntPtr.Zero && Time.frameCount - _hwndFindFrame < 600)
            {
                return _gameHwnd;
            }
            _gameHwnd = IntPtr.Zero;
            _hwndFindFrame = Time.frameCount;
            var pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            EnumWindows((h, l) =>
            {
                GetWindowThreadProcessId(h, out var wpid);
                if (wpid == pid) { _gameHwnd = h; return false; }
                return true;
            }, IntPtr.Zero);
            return _gameHwnd;
        }
    }

    /// <summary>
    /// IMGUI 渲染承载组件。本游戏不驱动插件对象生命周期，但 AddComponent 到活动场景
    /// GameObject 上的组件，其 OnGUI 消息会被 Unity 正常调用（ChillAI 浮层已验证）。
    /// </summary>
    public sealed class NeteaseUiRenderer : MonoBehaviour
    {
        public static NeteaseUiRenderer Instance { get; private set; }

        private void Awake()
        {
            if (Instance == null) Instance = this;
        }

        private void OnGUI()
        {
            if (ExitOverlayGuard.Hidden) return;
            LyricOverlay.Draw();
            NeteaseUi.Render();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }
    }
}
