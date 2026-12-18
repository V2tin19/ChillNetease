using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace ChillNetease.Plugin
{
    public static partial class NeteaseUi
    {
        private sealed class DailySnapshot
        {
            public string Day;
            public List<SongInfo> Songs;
        }

        private static long dailyUser, dailyRevision = -2000;
        private static DailySnapshot daily;
        private static Task<List<SongInfo>> dailyTask;
        private static float dailyCheck;
        private static DateTime dailyRetry;
        private static bool dailyOpen => _view == View.Songs && _currentPlaylistId == dailyRevision;
        private static string DailyPath => Path.Combine(BepInEx.Paths.ConfigPath, "ChillNetease.daily." + dailyUser + ".json");
        // 北京时间 06:00 切换推荐日，避免凌晨仍取到昨天的列表。
        internal static string DailyKey(DateTime utc) => utc.AddHours(2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        private static string requestDay;

        private static void ClearDaily()
        {
            if (dailyOpen) { _songs.Clear(); _view = View.Playlists; }
            dailyUser = 0;
            dailyTask = null;
            daily = null;
            dailyRetry = DateTime.MinValue;
            dailyRevision--;
        }

        private static void DailyTick(bool manual = false)
        {
            if (!manual && Time.unscaledTime < dailyCheck) return;
            dailyCheck = Time.unscaledTime + 1;
            long uid = Plugin.Bridge?.IsLoggedIn == true ? Plugin.OwnUserId : 0;
            if (dailyUser != uid)
            {
                ClearDaily();
                dailyUser = uid;
                if (uid > 0)
                {
                    try
                    {
                        if (File.Exists(DailyPath))
                        {
                            var saved = JsonConvert.DeserializeObject<DailySnapshot>(File.ReadAllText(DailyPath));
                            if (saved?.Songs?.Count > 0 && saved.Songs.TrueForAll(s => s != null && s.Id > 0)) daily = saved;
                        }
                    }
                    catch (Exception e) { Plugin.LogWarn("[Daily] " + e.Message); }
                }
            }
            if (uid <= 0) return;
            string today = DailyKey(DateTime.UtcNow);
            if (dailyTask != null && dailyTask.IsCompleted)
            {
                var done = dailyTask;
                dailyTask = null;
                bool visible = dailyOpen;
                if (done.IsFaulted || done.Result == null || done.Result.Count == 0)
                {
                    var baseEx = done.Exception?.GetBaseException();
                    bool dllMismatch = baseEx is EntryPointNotFoundException;
                    dailyRetry = DateTime.UtcNow.AddMinutes(10);
                    Plugin.LogWarn("[Daily] " + (baseEx?.Message ?? "No data"));
                    if (visible)
                    {
                        _songsLoading = false;
                        if (dllMismatch)
                        {
                            if (daily == null) _songsLoadError = "请同时更新 ChillNetease.dll";
                            else ShowToast("请同时更新 ChillNetease.dll");
                        }
                        else if (daily == null) _songsLoadError = "日推获取失败，请检查登录后返回重试";
                        else ShowToast("刷新失败，保留上次推荐");
                    }
                }
                else
                {
                    daily = new DailySnapshot { Day = requestDay, Songs = done.Result };
                    dailyRevision--;
                    dailyRetry = DateTime.MinValue;
                    if (visible) DisplayDaily();
                    try
                    {
                        File.WriteAllText(DailyPath + ".tmp", JsonConvert.SerializeObject(daily));
                        if (File.Exists(DailyPath)) File.Replace(DailyPath + ".tmp", DailyPath, null);
                        else File.Move(DailyPath + ".tmp", DailyPath);
                    }
                    catch (Exception e) { Plugin.LogWarn("[Daily] " + e.Message); }
                    Plugin.LogInfo("[Daily] Updated " + daily.Songs.Count);
                }
            }
            if (dailyTask == null && (manual || (daily?.Day != today && DateTime.UtcNow >= dailyRetry)))
            {
                requestDay = today;
                dailyTask = Task.Run(() => Plugin.Bridge.GetDailySongs());
            }
        }

        private static void DisplayDaily()
        {
            _currentPlaylistId = dailyRevision;
            _currentPlaylistName = "每日推荐 " + daily?.Day;
            _songsLoadError = null;
            _songsLoading = daily == null;
            lock (_songs)
            {
                _songs.Clear();
                if (daily != null) _songs.AddRange(daily.Songs);
            }
            _selected = _scrollOffset = 0;
            _view = View.Songs;
            _viewSwitchTime = Time.unscaledTime;
        }
    }
}
