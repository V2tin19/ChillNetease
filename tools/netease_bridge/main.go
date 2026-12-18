package main

/*
#include <stdlib.h>
*/
import "C"
import (
	"bytes"
	"crypto/aes"
	"crypto/md5"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
	"unsafe"

	"github.com/buger/jsonparser"
	unmCommon "github.com/cnsilvan/UnblockNeteaseMusic/common"
	unmProvider "github.com/cnsilvan/UnblockNeteaseMusic/provider"
	"github.com/go-musicfox/go-musicfox/internal/storage"
	"github.com/go-musicfox/go-musicfox/internal/structs"
	"github.com/go-musicfox/netease-music/service"
	"github.com/go-musicfox/netease-music/util"
	"github.com/telanflow/cookiejar"
)

var (
	initialized        bool
	initMutex          sync.Mutex
	sessionMutex       sync.Mutex
	currentUser        *structs.User
	lastError          string
	dataDir            string
	currentVipType     int
	lastOnlineCheckAt  time.Time
	keepAliveOnce      sync.Once
	unmOnce            sync.Once
	eapiKey            = []byte("e82ckenh8dichen8")
)

// loggedInUid 在锁内读取当前登录用户 ID（未登录返回 0）。
// 后台线程（红心状态刷新、日推、歌词等）会并发调用导出函数，而 invalidateSession 随时可能把
// currentUser 置空——不加锁地 `currentUser != nil` 后再取 `.UserId` 会空指针 panic，带崩整个游戏。
func loggedInUid() int64 {
	sessionMutex.Lock()
	defer sessionMutex.Unlock()
	if currentUser == nil {
		return 0
	}
	return currentUser.UserId
}

func invalidateSession(reason string) {
	sessionMutex.Lock()
	defer sessionMutex.Unlock()
	if currentUser != nil || currentVipType != 0 {
		log.Printf("[Session] Invalidated (%s)", reason)
		currentUser = nil
		currentVipType = 0
	}
}

// verifySessionThrottled 在后台节流校验在线登录态（避免频繁请求，同时及时发现掉登录）。
func verifySessionThrottled(minInterval time.Duration, reason string) {
	sessionMutex.Lock()
	if currentUser == nil || time.Since(lastOnlineCheckAt) < minInterval {
		sessionMutex.Unlock()
		return
	}
	lastOnlineCheckAt = time.Now()
	sessionMutex.Unlock()

	go func() {
		if !checkOnlineLogin(util.GetGlobalCookieJar()) {
			invalidateSession(reason)
		}
	}()
}

// startSessionKeepAlive 启动后台定时保活（每 25 分钟续期 Cookie 并校验在线会话）。
func startSessionKeepAlive() {
	keepAliveOnce.Do(func() {
		go func() {
			ticker := time.NewTicker(25 * time.Minute)
			defer ticker.Stop()
			for range ticker.C {
				sessionMutex.Lock()
				loggedIn := currentUser != nil && currentUser.UserId > 0
				sessionMutex.Unlock()
				if !loggedIn {
					continue
				}
				// 先尝试续期登录 Cookie，防止长时间挂机掉登录
				(&service.LoginRefreshService{}).LoginRefresh()
				// 再校验在线会话有效性（网络波动会放行，仅服务端明确返回 301/400/-462 时判失效）
				if !checkOnlineLogin(util.GetGlobalCookieJar()) {
					invalidateSession("periodic keep-alive check failed")
				} else {
					log.Printf("[Session] Periodic keep-alive succeeded")
				}
			}
		}()
	})
}

func initUNM() {
	unmOnce.Do(func() {
		unmCommon.Source = []string{"kuwo", "kugou", "migu"}
		unmProvider.Init()
		log.Printf("[UNM] Initialized UnblockNeteaseMusic sources: %v", unmCommon.Source)
	})
}

func pkcs7Pad(data []byte, blockSize int) []byte {
	padding := blockSize - (len(data) % blockSize)
	padText := bytes.Repeat([]byte{byte(padding)}, padding)
	return append(data, padText...)
}

func aesEcbEncrypt(src, key []byte) ([]byte, error) {
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	padded := pkcs7Pad(src, block.BlockSize())
	dst := make([]byte, len(padded))
	for bs, be := 0, block.BlockSize(); bs < len(padded); bs, be = bs+block.BlockSize(), be+block.BlockSize() {
		block.Encrypt(dst[bs:be], padded[bs:be])
	}
	return dst, nil
}

func eapiEncrypt(urlPath string, data []byte) (string, error) {
	message := fmt.Sprintf("nobody%suse%smd5forencrypt", urlPath, string(data))
	h := md5.New()
	h.Write([]byte(message))
	digest := hex.EncodeToString(h.Sum(nil))
	dd := fmt.Sprintf("%s-36cd479b6b5-%s-36cd479b6b5-%s", urlPath, string(data), digest)
	enc, err := aesEcbEncrypt([]byte(dd), eapiKey)
	if err != nil {
		return "", err
	}
	return strings.ToUpper(hex.EncodeToString(enc)), nil
}

type eapiSongUrlData struct {
	ID            int64       `json:"id"`
	URL           string      `json:"url"`
	Br            int         `json:"br"`
	Size          int64       `json:"size"`
	Md5           string      `json:"md5"`
	Code          int         `json:"code"`
	Type          string      `json:"type"`
	FreeTrialInfo interface{} `json:"freeTrialInfo"`
}

type eapiSongUrlResponse struct {
	Code int               `json:"code"`
	Data []eapiSongUrlData `json:"data"`
}

func fetchSongUrlEapi(songId int64, qualityStr string) (string, int64, string, bool, error) {
	var musicU string
	jar := util.GetGlobalCookieJar()
	if jar != nil {
		u, _ := url.Parse("https://music.163.com")
		for _, c := range jar.Cookies(u) {
			if c.Name == "MUSIC_U" {
				musicU = c.Value
				break
			}
		}
	}

	header := map[string]interface{}{
		"osver":       "17.4.1",
		"deviceId":    "01AAE22D254FE99BA129CA90ADABB143CC879EC8E3310CAACABC",
		"appver":      "9.0.65",
		"versioncode": "140",
		"mobilename":  "",
		"buildver":    "1710000000",
		"resolution":  "1920x1080",
		"__csrf":      "",
		"os":          "ios",
		"channel":     "",
		"requestId":   "1710000000000123",
	}
	if musicU != "" {
		header["MUSIC_U"] = musicU
	}

	reqData := map[string]interface{}{
		"ids":        fmt.Sprintf("[%d]", songId),
		"level":      qualityStr,
		"encodeType": "mp3",
		"header":     header,
	}

	jsonData, err := json.Marshal(reqData)
	if err != nil {
		return "", 0, "", false, err
	}

	params, err := eapiEncrypt("/api/song/enhance/player/url/v1", jsonData)
	if err != nil {
		return "", 0, "", false, err
	}

	form := url.Values{}
	form.Set("params", params)

	req, err := http.NewRequest("POST", "https://interface.music.163.com/eapi/song/enhance/player/url/v1", strings.NewReader(form.Encode()))
	if err != nil {
		return "", 0, "", false, err
	}
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	req.Header.Set("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 17_4_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.4.1 Mobile/15E148 Safari/604.1")
	req.Header.Set("Referer", "https://music.163.com")

	if musicU != "" {
		req.AddCookie(&http.Cookie{Name: "MUSIC_U", Value: musicU})
	}
	req.AddCookie(&http.Cookie{Name: "os", Value: "ios"})
	req.AddCookie(&http.Cookie{Name: "appver", Value: "9.0.65"})
	req.AddCookie(&http.Cookie{Name: "osver", Value: "17.4.1"})

	client := &http.Client{Timeout: 8 * time.Second}
	resp, err := client.Do(req)
	if err != nil {
		return "", 0, "", false, err
	}
	defer resp.Body.Close()

	body, err := io.ReadAll(resp.Body)
	if err != nil {
		return "", 0, "", false, err
	}

	var parsed eapiSongUrlResponse
	if err := json.Unmarshal(body, &parsed); err != nil {
		return "", 0, "", false, err
	}

	if parsed.Code == 301 || parsed.Code == -462 {
		invalidateSession(fmt.Sprintf("EAPI song url returned code %d", parsed.Code))
		return "", 0, "", false, fmt.Errorf("session expired (code %d)", parsed.Code)
	}

	if len(parsed.Data) == 0 {
		return "", 0, "", false, fmt.Errorf("empty EAPI response data")
	}

	item := parsed.Data[0]
	isTrial := item.FreeTrialInfo != nil
	t := item.Type
	if t == "" {
		t = "mp3"
	}

	return item.URL, item.Size, t, isTrial, nil
}

func fetchSongUrlUNM(songId int64, qualityStr string) (string, int64, string, error) {
	initUNM()
	var quality unmCommon.MusicQuality
	switch qualityStr {
	case "lossless", "hires":
		quality = unmCommon.Lossless
	case "higher", "exhigh":
		quality = unmCommon.ExHigh
	case "standard":
		quality = unmCommon.Standard
	default:
		quality = unmCommon.ExHigh
	}

	song := unmProvider.Find(unmCommon.SearchMusic{
		Id:      strconv.FormatInt(songId, 10),
		Quality: quality,
	})

	if song.Url == "" {
		return "", 0, "", fmt.Errorf("UNM found no match for song %d", songId)
	}

	t := "mp3"
	if strings.Contains(strings.ToLower(song.Url), ".flac") {
		t = "flac"
	}

	return song.Url, song.Size, t, nil
}

func checkOnlineLogin(jar http.CookieJar) bool {
	u, _ := url.Parse("https://music.163.com/api/subcount")
	req, err := http.NewRequest("GET", "https://music.163.com/api/subcount", nil)
	if err != nil {
		return true
	}
	req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36")
	req.Header.Set("Referer", "https://music.163.com")

	if jar != nil {
		for _, c := range jar.Cookies(u) {
			req.AddCookie(c)
		}
	}

	client := &http.Client{Timeout: 5 * time.Second}
	resp, err := client.Do(req)
	if err != nil {
		log.Printf("[checkOnlineLogin] Network check warning: %v", err)
		return true
	}
	defer resp.Body.Close()

	body, err := io.ReadAll(resp.Body)
	if err != nil {
		return true
	}

	var res struct {
		Code int `json:"code"`
	}
	if err := json.Unmarshal(body, &res); err == nil {
		if res.Code == 301 || res.Code == 400 || res.Code == -462 {
			log.Printf("[checkOnlineLogin] Session expired or invalid on server (code: %d)", res.Code)
			return false
		}
	}
	return true
}

func refreshUserVipType(userId int64) {
	detailService := service.UserDetailService{Uid: strconv.FormatInt(userId, 10)}
	if code, resp := detailService.UserDetail(); code == 200 {
		if vt, err := jsonparser.GetInt(resp, "profile", "vipType"); err == nil {
			currentVipType = int(vt)
			log.Printf("[refreshUserVipType] User %d VipType: %d", userId, currentVipType)
		}
	}
}

// SongInfo 导出给 C# 的歌曲信息结构
type SongInfo struct {
	ID       int64    `json:"id"`
	Name     string   `json:"name"`
	Duration float64  `json:"duration"` // 秒
	Artists  []string `json:"artists"`
	Album    string   `json:"album"`
	AlbumID  int64    `json:"albumId"`
	CoverUrl string   `json:"coverUrl"` // 封面 URL
}

// UserInfo 用户信息
type UserInfo struct {
	UserID    int64  `json:"userId"`
	Nickname  string `json:"nickname"`
	AvatarURL string `json:"avatarUrl"`
	VipType   int    `json:"vipType"`
}

// SongURL 歌曲播放地址
type SongURL struct {
	ID      int64  `json:"id"`
	URL     string `json:"url"`
	Size    int64  `json:"size"`
	Type    string `json:"type"`    // mp3, flac, etc.
	IsTrial bool   `json:"isTrial"` // 是否试听（FreeTrialInfo 非空）
}

//export NeteaseInit
func NeteaseInit(dataDirC *C.char) C.int {
	initMutex.Lock()
	defer initMutex.Unlock()

	if initialized {
		return 1 // 已初始化
	}

	dataDir = C.GoString(dataDirC)
	if dataDir == "" {
		// 使用默认路径
		homeDir, err := os.UserHomeDir()
		if err != nil {
			lastError = "Failed to get home directory: " + err.Error()
			return 0
		}
		dataDir = filepath.Join(homeDir, "AppData", "Local", "go-musicfox")
	}

	// 确保目录存在
	if err := os.MkdirAll(dataDir, 0755); err != nil {
		lastError = "Failed to create data directory: " + err.Error()
		return 0
	}

	// 初始化数据库管理器
	storage.DBManager = &storage.LocalDBManager{}

	// 加载 Cookie
	cookiePath := filepath.Join(dataDir, "cookie")
	jar, err := cookiejar.NewFileJar(cookiePath, nil)
	if err != nil {
		lastError = "Failed to load cookie jar: " + err.Error()
		return 0
	}
	util.SetGlobalCookieJar(jar)

	// 修复上游库的假 NMTID cookie，替换为真实随机值
	fixStrategyCookies(jar)

	// 异步预热 UNM
	go initUNM()

	// 尝试加载用户信息
	table := storage.NewTable()
	if jsonStr, err := table.GetByKVModel(storage.User{}); err == nil {
		if user, err := structs.NewUserFromLocalJson(jsonStr); err == nil && user.UserId > 0 {
			currentUser = &user
			// 校验在线会话有效性
			if !checkOnlineLogin(jar) {
				log.Printf("[NeteaseInit] Local user session expired online; cleared currentUser")
				currentUser = nil
				currentVipType = 0
			} else {
				refreshUserVipType(user.UserId)
			}
		}
	}

	initialized = true
	startSessionKeepAlive()
	return 1
}

//export NeteaseIsLoggedIn
func NeteaseIsLoggedIn() C.int {
	if currentUser != nil && currentUser.UserId > 0 {
		return 1
	}
	return 0
}

//export NeteaseGetUserInfo
func NeteaseGetUserInfo() *C.char {
	if currentUser == nil {
		lastError = "Not logged in"
		return nil
	}

	info := UserInfo{
		UserID:    currentUser.UserId,
		Nickname:  currentUser.Nickname,
		AvatarURL: currentUser.AvatarUrl,
		VipType:   currentVipType,
	}

	jsonBytes, err := json.Marshal(info)
	if err != nil {
		lastError = "Failed to marshal user info: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseRefreshLogin
func NeteaseRefreshLogin() C.int {
	if !initialized {
		lastError = "Not initialized"
		return 0
	}

	// 刷新登录状态
	refreshService := service.LoginRefreshService{}
	refreshService.LoginRefresh()

	// 获取账户信息
	code, resp := (&service.UserAccountService{}).AccountInfo()
	if code != 200 {
		// 区分网络错误和认证错误
		if resp == nil {
			log.Printf("[NeteaseRefreshLogin] Network error: no response")
			lastError = "Network error: no response from server"
			return -1
		}
		log.Printf("[NeteaseRefreshLogin] Auth failed, code: %v", code)
		lastError = "Failed to get account info, code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return 0
	}

	user, err := structs.NewUserFromJsonForLogin(resp)
	if err != nil {
		log.Printf("[NeteaseRefreshLogin] Failed to parse user info: %s", err.Error())
		lastError = "Failed to parse user info: " + err.Error()
		return 0
	}
	sessionMutex.Lock()
	currentUser = &user
	sessionMutex.Unlock()

	// 提取 VIP 类型
	if vipType, err := jsonparser.GetInt(resp, "profile", "vipType"); err == nil {
		currentVipType = int(vipType)
		log.Printf("[NeteaseRefreshLogin] VipType: %d", currentVipType)
	} else {
		currentVipType = 0
		log.Printf("[NeteaseRefreshLogin] Could not extract vipType: %s", err.Error())
	}
	refreshUserVipType(user.UserId)

	// 保存用户信息
	table := storage.NewTable()
	_ = table.SetByKVModel(storage.User{}, user)

	log.Printf("[NeteaseRefreshLogin] Success, user: %s (ID: %d, VIP: %d)", user.Nickname, user.UserId, currentVipType)
	return 1
}

// fetchPlaylistDetailAPI 直接调用网易云 /api/v6/playlist/detail（兜底 /api/v3/playlist/detail），
// 绕开已下线返回 502 的 linuxapi (/api/linux/forward)。
func fetchPlaylistDetailAPI(playlistId int64) ([]byte, error) {
	jar := util.GetGlobalCookieJar()
	endpoints := []string{
		"https://music.163.com/api/v6/playlist/detail",
		"https://music.163.com/api/v3/playlist/detail",
	}
	form := url.Values{}
	form.Set("id", strconv.FormatInt(playlistId, 10))
	form.Set("n", "100000")
	form.Set("s", "8")
	bodyStr := form.Encode()

	client := &http.Client{Timeout: 12 * time.Second}
	var lastErr error
	for _, ep := range endpoints {
		req, err := http.NewRequest("POST", ep, strings.NewReader(bodyStr))
		if err != nil {
			lastErr = err
			continue
		}
		req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
		req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36")
		req.Header.Set("Referer", "https://music.163.com")
		if jar != nil {
			u, _ := url.Parse(ep)
			for _, c := range jar.Cookies(u) {
				req.AddCookie(c)
			}
		}

		resp, err := client.Do(req)
		if err != nil {
			lastErr = err
			continue
		}
		respBytes, readErr := io.ReadAll(resp.Body)
		resp.Body.Close()
		if readErr != nil {
			lastErr = readErr
			continue
		}
		if resp.StatusCode != 200 || len(respBytes) == 0 {
			lastErr = fmt.Errorf("HTTP %d from %s", resp.StatusCode, ep)
			continue
		}
		if code, err := jsonparser.GetInt(respBytes, "code"); err == nil && code != 200 {
			lastErr = fmt.Errorf("API code %d from %s", code, ep)
			continue
		}
		return respBytes, nil
	}
	if lastErr == nil {
		lastErr = fmt.Errorf("playlist detail request failed")
	}
	return nil, lastErr
}

func parseTrackToSongInfo(value []byte) SongInfo {
	var song SongInfo
	if id, err := jsonparser.GetInt(value, "id"); err == nil {
		song.ID = id
	}
	if name, err := jsonparser.GetString(value, "name"); err == nil {
		song.Name = name
	}
	if dt, err := jsonparser.GetInt(value, "dt"); err == nil {
		song.Duration = float64(dt) / 1000.0
	}
	_, _ = jsonparser.ArrayEach(value, func(ar []byte, dataType jsonparser.ValueType, offset int, err error) {
		if name, err := jsonparser.GetString(ar, "name"); err == nil {
			song.Artists = append(song.Artists, name)
		}
	}, "ar")
	if albumName, err := jsonparser.GetString(value, "al", "name"); err == nil {
		song.Album = albumName
	}
	if albumId, err := jsonparser.GetInt(value, "al", "id"); err == nil {
		song.AlbumID = albumId
	}
	if coverUrl, err := jsonparser.GetString(value, "al", "picUrl"); err == nil {
		song.CoverUrl = coverUrl
	}
	return song
}

// fetchPlaylistSongsDirect 拉取歌单歌曲（走 /api/v6/playlist/detail + weapi SongDetail 分批补齐），
// 完全不依赖已下线的 linuxapi。
func fetchPlaylistSongsDirect(playlistId int64, getAll bool) ([]SongInfo, error) {
	resp, err := fetchPlaylistDetailAPI(playlistId)
	if err != nil {
		return nil, err
	}

	trackMap := make(map[int64]SongInfo)
	var directTracks []SongInfo
	_, _ = jsonparser.ArrayEach(resp, func(value []byte, dataType jsonparser.ValueType, offset int, err error) {
		s := parseTrackToSongInfo(value)
		if s.ID > 0 {
			trackMap[s.ID] = s
			directTracks = append(directTracks, s)
		}
	}, "playlist", "tracks")

	if !getAll {
		return directTracks, nil
	}

	var trackIds []int64
	_, _ = jsonparser.ArrayEach(resp, func(value []byte, dataType jsonparser.ValueType, offset int, err error) {
		if id, err := jsonparser.GetInt(value, "id"); err == nil && id > 0 {
			trackIds = append(trackIds, id)
		}
	}, "playlist", "trackIds")

	if len(trackIds) == 0 {
		return directTracks, nil
	}

	// 收集尚未拿到详情的歌曲 ID
	var missingIds []int64
	for _, id := range trackIds {
		if _, ok := trackMap[id]; !ok {
			missingIds = append(missingIds, id)
		}
	}

	// 每批 500 首通过 weapi SongDetailService 拉取
	const batchSize = 500
	if len(missingIds) > 0 {
		var mu sync.Mutex
		var wg sync.WaitGroup
		sem := make(chan struct{}, 4) // 最多 4 并发，避免触发网易云限流
		for start := 0; start < len(missingIds); start += batchSize {
			end := start + batchSize
			if end > len(missingIds) {
				end = len(missingIds)
			}
			chunk := missingIds[start:end]
			wg.Add(1)
			go func(ids []int64) {
				defer wg.Done()
				sem <- struct{}{}
				defer func() { <-sem }()

				var b strings.Builder
				for i, id := range ids {
					if i > 0 {
						b.WriteByte(',')
					}
					b.WriteString(strconv.FormatInt(id, 10))
				}
				s := service.SongDetailService{Ids: b.String()}
				code, body := s.SongDetail()
				if code != 200 || len(body) == 0 {
					return
				}
				var parsed []SongInfo
				_, _ = jsonparser.ArrayEach(body, func(value []byte, dataType jsonparser.ValueType, offset int, err error) {
					song := parseTrackToSongInfo(value)
					if song.ID > 0 {
						parsed = append(parsed, song)
					}
				}, "songs")
				if len(parsed) > 0 {
					mu.Lock()
					for _, song := range parsed {
						trackMap[song.ID] = song
					}
					mu.Unlock()
				}
			}(chunk)
		}
		wg.Wait()
	}

	result := make([]SongInfo, 0, len(trackIds))
	for _, id := range trackIds {
		if s, ok := trackMap[id]; ok {
			result = append(result, s)
		}
	}
	if len(result) == 0 {
		return directTracks, nil
	}
	return result, nil
}

//export NeteaseGetLikeSongs
func NeteaseGetLikeSongs(getAll C.int) *C.char {
	uid := loggedInUid() // 锁内取快照：currentUser 可能被其他线程的 invalidateSession 随时置空
	if uid == 0 {
		lastError = "Not logged in"
		return nil
	}

	// 获取用户的第一个歌单（即"我喜欢的音乐"）
	userPlaylists := service.UserPlaylistService{
		Uid:    strconv.FormatInt(uid, 10),
		Limit:  "1",
		Offset: "0",
	}
	code, resp := userPlaylists.UserPlaylist()
	if code != 200 {
		lastError = "UserPlaylist API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return nil
	}
	likePlaylistId, err := jsonparser.GetInt(resp, "playlist", "[0]", "id")
	if err != nil || likePlaylistId <= 0 {
		lastError = "Failed to find like playlist id"
		return nil
	}

	songs, err := fetchPlaylistSongsDirect(likePlaylistId, getAll != 0)
	if err != nil {
		lastError = "Failed to fetch like songs: " + err.Error()
		return nil
	}

	for i := range songs {
		if songs[i].CoverUrl != "" && !strings.Contains(songs[i].CoverUrl, "?param=") {
			songs[i].CoverUrl = songs[i].CoverUrl + "?param=300y300"
		}
	}

	jsonBytes, err := json.Marshal(songs)
	if err != nil {
		lastError = "Failed to marshal songs: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseGetSongURL
func NeteaseGetSongURL(songId C.longlong, quality *C.char) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	qualityStr := C.GoString(quality)
	if qualityStr == "" {
		qualityStr = "exhigh" // 默认极高音质
	}

	sid := int64(songId)
	log.Printf("[NeteaseGetSongURL] Requesting song %d with quality %s", sid, qualityStr)

	// 1. 优先尝试官方客户端 EAPI
	eapiURL, eapiSize, eapiType, isTrial, err := fetchSongUrlEapi(sid, qualityStr)
	if err != nil {
		log.Printf("[NeteaseGetSongURL] EAPI request error for %d: %v", sid, err)
	}

	// 若官方获取到完整音频流（非试听且非空），直接返回官方音源
	if err == nil && eapiURL != "" && !isTrial {
		log.Printf("[NeteaseGetSongURL] Official EAPI success for %d: %s (%s, %d bytes)", sid, eapiURL[:min(50, len(eapiURL))], eapiType, eapiSize)
		result := SongURL{
			ID:      sid,
			URL:     eapiURL,
			Size:    eapiSize,
			Type:    eapiType,
			IsTrial: false,
		}
		jsonBytes, err := json.Marshal(result)
		if err != nil {
			lastError = "Failed to marshal URL: " + err.Error()
			return nil
		}
		return C.CString(string(jsonBytes))
	}

	// 2. 官方返回空或仅试听片段（VIP限制或无版权）-> 若当前为 VIP 账号，节流复检一次是否掉登录
	if currentUser != nil && currentVipType > 0 {
		verifySessionThrottled(60*time.Second, "VIP track returned trial/empty")
	}
	log.Printf("[NeteaseGetSongURL] Official track unavailable or trial (isTrial=%v, urlLen=%d), trying UNM for %d", isTrial, len(eapiURL), sid)
	unmURL, unmSize, unmType, unmErr := fetchSongUrlUNM(sid, qualityStr)
	if unmErr == nil && unmURL != "" {
		log.Printf("[NeteaseGetSongURL] UNM fallback succeeded for %d: %s (%s, %d bytes)", sid, unmURL[:min(50, len(unmURL))], unmType, unmSize)
		result := SongURL{
			ID:      sid,
			URL:     unmURL,
			Size:    unmSize,
			Type:    unmType,
			IsTrial: false,
		}
		jsonBytes, err := json.Marshal(result)
		if err != nil {
			lastError = "Failed to marshal URL: " + err.Error()
			return nil
		}
		return C.CString(string(jsonBytes))
	}
	if unmErr != nil {
		log.Printf("[NeteaseGetSongURL] UNM fallback failed for %d: %v", sid, unmErr)
	}

	// 3. UNM 未匹配到，但官方有试听流 -> 降级返回试听音频
	if eapiURL != "" {
		log.Printf("[NeteaseGetSongURL] Downgrading to trial stream for %d: %s", sid, eapiURL[:min(50, len(eapiURL))])
		result := SongURL{
			ID:      sid,
			URL:     eapiURL,
			Size:    eapiSize,
			Type:    eapiType,
			IsTrial: true,
		}
		jsonBytes, err := json.Marshal(result)
		if err != nil {
			lastError = "Failed to marshal URL: " + err.Error()
			return nil
		}
		return C.CString(string(jsonBytes))
	}

	// 4. 全部失败
	lastError = fmt.Sprintf("No URL available for song %d (official returned empty and UNM found no match)", sid)
	return nil
}

//export NeteaseGetLastError
func NeteaseGetLastError() *C.char {
	if lastError == "" {
		return nil
	}
	return C.CString(lastError)
}

//export NeteaseFreeString
func NeteaseFreeString(ptr *C.char) {
	if ptr != nil {
		C.free(unsafe.Pointer(ptr))
	}
}

//export NeteaseSetCookie
func NeteaseSetCookie(cookieStr *C.char) C.int {
	if !initialized {
		lastError = "Not initialized"
		return 0
	}

	cookies, err := http.ParseCookie(C.GoString(cookieStr))
	if err != nil {
		lastError = "Failed to parse cookies: " + err.Error()
		return 0
	}

	jar := util.GetGlobalCookieJar()
	if fileJar, ok := jar.(*cookiejar.Jar); ok {
		u, _ := url.Parse("https://music.163.com")
		fileJar.SetCookies(u, cookies)
	}

	return 1
}

//export NeteaseLikeSong
// NeteaseLikeSong 添加或取消收藏歌曲
// songId: 歌曲 ID
// like: 1 = 收藏, 0 = 取消收藏
// 返回: 1 = 成功, 0 = 失败
func NeteaseLikeSong(songId C.longlong, like C.int) C.int {
	if !initialized {
		lastError = "Not initialized"
		return 0
	}

	likeStr := "true"
	if like == 0 {
		likeStr = "false"
	}

	likeService := service.LikeService{
		ID: strconv.FormatInt(int64(songId), 10),
		L:  likeStr,
	}

	code, resp := likeService.Like()
	if code != 200 {
		lastError = "Like API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return 0
	}

	// 检查响应中的 code 字段
	var response struct {
		Code int64 `json:"code"`
	}
	if err := json.Unmarshal(resp, &response); err != nil {
		lastError = "Failed to parse like response: " + err.Error()
		return 0
	}

	if response.Code != 200 {
		lastError = "Like operation failed with code: " + strconv.FormatInt(response.Code, 10)
		return 0
	}

	return 1
}

//export NeteaseGetLikeList
// NeteaseGetLikeList 获取用户收藏的歌曲 ID 列表
// 返回: JSON 数组字符串，包含收藏歌曲的 ID 列表
func NeteaseGetLikeList() *C.char {
	uid := loggedInUid() // 锁内取快照：currentUser 可能被其他线程的 invalidateSession 随时置空
	if uid == 0 {
		lastError = "Not logged in"
		return nil
	}

	likeListService := service.LikeListService{
		UID: strconv.FormatInt(uid, 10),
	}

	code, resp := likeListService.LikeList()
	if code != 200 {
		lastError = "LikeList API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return nil
	}

	// 解析响应获取 ids 数组
	var response struct {
		Code int64   `json:"code"`
		Ids  []int64 `json:"ids"`
	}
	if err := json.Unmarshal(resp, &response); err != nil {
		lastError = "Failed to parse like list response: " + err.Error()
		return nil
	}

	if response.Code != 200 {
		if response.Code == 301 || response.Code == -462 {
			invalidateSession(fmt.Sprintf("LikeList response code %d", response.Code))
		}
		lastError = "LikeList operation failed with code: " + strconv.FormatInt(response.Code, 10)
		return nil
	}

	// 一首都没喜欢过时 ids 为 nil，json.Marshal 会输出 "null"——C# 侧会把它当成"读取失败"，
	// 导致红心永远停在"正在读取喜欢状态"。空列表必须输出 "[]"。
	ids := response.Ids
	if ids == nil {
		ids = []int64{}
	}
	jsonBytes, err := json.Marshal(ids)
	if err != nil {
		lastError = "Failed to marshal like list: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseGetPersonalFM
// NeteaseGetPersonalFM 获取个人 FM 推荐歌曲
// 返回: JSON 数组字符串，包含推荐歌曲信息
func NeteaseGetPersonalFM() *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	fmService := service.PersonalFmService{}
	code, resp := fmService.PersonalFm()

	if code != 200 {
		if int(code) == 301 || int(code) == -462 {
			invalidateSession(fmt.Sprintf("PersonalFM HTTP/API code %.0f", code))
		}
		lastError = "PersonalFM API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return nil
	}

	// 解析响应
	var response struct {
		Code int64 `json:"code"`
		Data []struct {
			Id       int64  `json:"id"`
			Name     string `json:"name"`
			Duration int64  `json:"duration"` // 毫秒
			Artists  []struct {
				Id   int64  `json:"id"`
				Name string `json:"name"`
			} `json:"artists"`
			Album struct {
				Id     int64  `json:"id"`
				Name   string `json:"name"`
				PicUrl string `json:"picUrl"`
			} `json:"album"`
		} `json:"data"`
	}

	if err := json.Unmarshal(resp, &response); err != nil {
		lastError = "Failed to parse FM response: " + err.Error()
		return nil
	}

	if response.Code != 200 {
		if response.Code == 301 || response.Code == -462 {
			invalidateSession(fmt.Sprintf("PersonalFM response code %d", response.Code))
		}
		lastError = "PersonalFM operation failed with code: " + strconv.FormatInt(response.Code, 10)
		return nil
	}
	// 漫游 FM 偶发在掉登录时仍返回 200（通用推荐），拉取时节流校验一次在线态
	verifySessionThrottled(5*time.Minute, "PersonalFM session verify failed")

	// 转换为导出格式
	result := make([]SongInfo, len(response.Data))
	for i, song := range response.Data {
		artists := make([]string, len(song.Artists))
		for j, artist := range song.Artists {
			artists[j] = artist.Name
		}

		coverUrl := song.Album.PicUrl
		if coverUrl != "" {
			coverUrl = coverUrl + "?param=300y300"
		}

		result[i] = SongInfo{
			ID:       song.Id,
			Name:     song.Name,
			Duration: float64(song.Duration) / 1000.0, // 毫秒转秒
			Artists:  artists,
			Album:    song.Album.Name,
			AlbumID:  song.Album.Id,
			CoverUrl: coverUrl,
		}
	}

	jsonBytes, err := json.Marshal(result)
	if err != nil {
		lastError = "Failed to marshal FM songs: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseFMTrash
// NeteaseFMTrash 将歌曲标记为不喜欢（FM 垃圾桶）
// songId: 歌曲 ID
// 返回: 1 = 成功, 0 = 失败
func NeteaseFMTrash(songId C.longlong) C.int {
	if !initialized {
		lastError = "Not initialized"
		return 0
	}

	trashService := service.FmTrashService{
		SongID: strconv.FormatInt(int64(songId), 10),
	}

	code, resp := trashService.FmTrash()
	if code != 200 {
		lastError = "FMTrash API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return 0
	}

	// 检查响应中的 code 字段
	var response struct {
		Code int64 `json:"code"`
	}
	if err := json.Unmarshal(resp, &response); err != nil {
		lastError = "Failed to parse FM trash response: " + err.Error()
		return 0
	}

	if response.Code != 200 {
		lastError = "FMTrash operation failed with code: " + strconv.FormatInt(response.Code, 10)
		return 0
	}

	return 1
}

// fetchLyricResponse 请求网易云歌词接口（lv=原文，tv=翻译），返回原始 JSON。
// ok=false 表示请求失败（网络 / HTTP / 接口报错，含掉登录），调用方应返回 nil 让 C# 侧稍后重试。
func fetchLyricResponse(songId int64) ([]byte, bool) {
	ep := fmt.Sprintf("https://music.163.com/api/song/lyric?id=%d&lv=1&kv=1&tv=-1", songId)
	req, err := http.NewRequest("GET", ep, nil)
	if err != nil {
		lastError = "SongLyric request error: " + err.Error()
		return nil, false
	}
	req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36")
	req.Header.Set("Referer", "https://music.163.com")
	if jar := util.GetGlobalCookieJar(); jar != nil {
		u, _ := url.Parse(ep)
		for _, c := range jar.Cookies(u) {
			req.AddCookie(c)
		}
	}

	client := &http.Client{Timeout: 8 * time.Second}
	httpResp, err := client.Do(req)
	if err != nil {
		lastError = "SongLyric HTTP error: " + err.Error()
		return nil, false
	}
	defer httpResp.Body.Close()
	resp, err := io.ReadAll(httpResp.Body)
	if err != nil || httpResp.StatusCode != 200 {
		lastError = fmt.Sprintf("SongLyric API returned HTTP %d", httpResp.StatusCode)
		return nil, false
	}

	if apiCode, err := jsonparser.GetInt(resp, "code"); err == nil && apiCode != 200 {
		if apiCode == 301 || apiCode == -462 {
			invalidateSession(fmt.Sprintf("SongLyric response code %d", apiCode))
		}
		lastError = fmt.Sprintf("SongLyric API returned code %d", apiCode)
		return nil, false
	}
	return resp, true
}

//export NeteaseGetSongLyric
// NeteaseGetSongLyric 获取歌曲歌词（仅原文）
// songId: 歌曲 ID
// 返回: LRC 格式歌词文本。约定：nil = 请求失败（可重试）；"" = 这首歌确实没有歌词（纯音乐/未收录）
func NeteaseGetSongLyric(songId C.longlong) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}
	resp, ok := fetchLyricResponse(int64(songId))
	if !ok {
		return nil
	}
	lyric, err := jsonparser.GetString(resp, "lrc", "lyric")
	if err != nil || lyric == "" {
		lastError = "No lyric found in response"
		return C.CString("")
	}
	return C.CString(lyric)
}

// LyricBundle 原文 + 翻译歌词（LRC 文本，没有的字段为空字符串）
type LyricBundle struct {
	Lrc    string `json:"lrc"`
	Tlyric string `json:"tlyric"`
}

//export NeteaseGetSongLyricBundle
// NeteaseGetSongLyricBundle 获取歌曲歌词（原文 + 中文翻译）
// songId: 歌曲 ID
// 返回: JSON {"lrc": "...", "tlyric": "..."}；nil = 请求失败（可重试）
func NeteaseGetSongLyricBundle(songId C.longlong) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}
	resp, ok := fetchLyricResponse(int64(songId))
	if !ok {
		return nil
	}
	var bundle LyricBundle
	bundle.Lrc, _ = jsonparser.GetString(resp, "lrc", "lyric")
	bundle.Tlyric, _ = jsonparser.GetString(resp, "tlyric", "lyric")
	data, err := json.Marshal(bundle)
	if err != nil {
		lastError = "Failed to marshal lyric bundle: " + err.Error()
		return nil
	}
	return C.CString(string(data))
}

// fixStrategyCookies 修复上游库注入的假 cookie
// go-musicfox/netease-music 的 ApplyRequestStrategy 会注入 NMTID=some_random_id_from_strategy
// 这个字面量值会被网易云服务器检测为异常，返回 -462
func fixStrategyCookies(jar http.CookieJar) {
	if jar == nil {
		return
	}
	realNMTID := fmt.Sprintf("%x", time.Now().UnixNano())
	targets := []string{
		"https://music.163.com",
		"https://music.163.com/",
		"https://music.163.com/weapi/nuser/account",
		"https://music.163.com/weapi",
		"https://interface.music.163.com",
	}
	for _, target := range targets {
		if u, err := url.Parse(target); err == nil {
			jar.SetCookies(u, []*http.Cookie{
				{Name: "NMTID", Value: realNMTID},
			})
		}
	}
}

//export NeteaseLogout
func NeteaseLogout() C.int {
	if !initialized {
		lastError = "Not initialized"
		return 0
	}

	log.Printf("[NeteaseLogout] Logging out, clearing cookies and user data")

	// 清除内存中的用户状态
	sessionMutex.Lock()
	currentUser = nil
	currentVipType = 0
	sessionMutex.Unlock()

	// 删除 cookie 文件
	cookiePath := filepath.Join(dataDir, "cookie")
	if err := os.Remove(cookiePath); err != nil {
		log.Printf("[NeteaseLogout] Cookie file removal: %s", err.Error())
	} else {
		log.Printf("[NeteaseLogout] Cookie file removed: %s", cookiePath)
	}

	// 创建空的 cookie jar 替换当前的
	emptyJar, _ := cookiejar.NewEntriesJar(nil)
	util.SetGlobalCookieJar(emptyJar)

	// 清除本地 DB 中的用户信息（用零值覆盖）
	table := storage.NewTable()
	_ = table.SetByKVModel(storage.User{}, structs.User{})
	log.Printf("[NeteaseLogout] User data cleared from local DB")

	return 1
}

func main() {
	// 这个 main 函数是必需的，但在编译为 DLL 时不会被调用
	log.Println("This is a shared library, not meant to be run directly")
}

// =============== QR Code Login API ===============

// QRLoginState 二维码登录状态
type QRLoginState struct {
	UniKey     string `json:"uniKey"`     // 用于轮询的 key
	QRCodeURL  string `json:"qrcodeUrl"`  // 二维码内容 URL
	StatusCode int    `json:"statusCode"` // 状态码: 800=失效, 801=等待扫码, 802=等待确认, 803=成功
	StatusMsg  string `json:"statusMsg"`  // 状态消息
}

var (
	currentQRState *QRLoginState
	qrMutex        sync.Mutex
)

//export NeteaseQRGetKey
// NeteaseQRGetKey 获取二维码登录的 key 和 URL
// 返回: JSON 字符串 {"uniKey": "xxx", "qrcodeUrl": "xxx"}
func NeteaseQRGetKey() *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	qrMutex.Lock()
	defer qrMutex.Unlock()

	// 每次获取二维码前使用全新空 cookie jar，避免残留 cookie 导致 -462
	emptyJar, _ := cookiejar.NewEntriesJar(nil)
	util.SetGlobalCookieJar(emptyJar)

	qrService := service.LoginQRService{}
	code, _, qrcodeUrl, err := qrService.GetKey()
	if err != nil {
		lastError = "Failed to get QR key: " + err.Error()
		return nil
	}
	if code != 200 || qrcodeUrl == "" {
		lastError = "Failed to get QR key, code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return nil
	}

	currentQRState = &QRLoginState{
		UniKey:     qrService.UniKey,
		QRCodeURL:  qrcodeUrl,
		StatusCode: 801, // 等待扫码
		StatusMsg:  "等待扫码",
	}

	jsonBytes, err := json.Marshal(currentQRState)
	if err != nil {
		lastError = "Failed to marshal QR state: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseQRCheckStatus
// NeteaseQRCheckStatus 检查二维码扫码状态
// 返回: JSON 字符串 {"statusCode": xxx, "statusMsg": "xxx"}
// statusCode: 800=失效, 801=等待扫码, 802=待确认, 803=成功
func NeteaseQRCheckStatus() *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	qrMutex.Lock()
	defer qrMutex.Unlock()

	if currentQRState == nil || currentQRState.UniKey == "" {
		lastError = "QR key not initialized"
		return nil
	}

	qrService := service.LoginQRService{UniKey: currentQRState.UniKey}
	code, _, err := qrService.CheckQR()
	if err != nil {
		lastError = "Failed to check QR status: " + err.Error()
		return nil
	}

	statusCode := int(code)
	var statusMsg string
	switch statusCode {
	case 800:
		statusMsg = "二维码已失效"
		currentQRState = nil // 清除状态
	case 801:
		statusMsg = "等待扫码"
	case 802:
		statusMsg = "已扫码，等待确认"
	case 803:
		statusMsg = "登录成功"
		// 登录成功后恢复文件 cookie jar 并保存登录 cookie
		cookiePath := filepath.Join(dataDir, "cookie")
		if fileJar, jarErr := cookiejar.NewFileJar(cookiePath, nil); jarErr == nil {
			// 将当前 jar 的 cookie 复制到文件 jar
			u, _ := url.Parse("https://music.163.com")
			currentJar := util.GetGlobalCookieJar()
			if currentJar != nil {
				fileJar.SetCookies(u, currentJar.Cookies(u))
			}
			util.SetGlobalCookieJar(fileJar)
		}
		// 获取用户信息
		if NeteaseRefreshLogin() == 1 {
			statusMsg = "登录成功"
		} else {
			statusMsg = "登录成功，但获取用户信息失败"
		}
		currentQRState = nil // 清除状态
	default:
		statusMsg = "未知状态: " + strconv.Itoa(statusCode)
	}

	result := QRLoginState{
		StatusCode: statusCode,
		StatusMsg:  statusMsg,
	}

	jsonBytes, err := json.Marshal(result)
	if err != nil {
		lastError = "Failed to marshal QR status: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseQRCancelLogin
// NeteaseQRCancelLogin 取消二维码登录
func NeteaseQRCancelLogin() {
	qrMutex.Lock()
	defer qrMutex.Unlock()
	currentQRState = nil
}

// PlaylistInfo 歌单信息
type PlaylistInfo struct {
	ID        int64  `json:"id"`
	Name      string `json:"name"`
	SongCount int    `json:"songCount"`
	CoverUrl  string `json:"coverUrl"`
	CreatorId int64  `json:"creatorId"`
	// SpecialType: 网易云歌单类型，5 =「我喜欢的音乐」（收藏到歌单时要排除它，与红心重复）
	SpecialType int `json:"specialType"`
}

//export NeteaseGetUserPlaylists
// NeteaseGetUserPlaylists 获取用户歌单列表
// limit: 每页数量 (0 使用默认值 30)
// offset: 偏移量
// 返回: JSON 数组字符串，包含歌单信息和是否有更多 {"playlists": [...], "hasMore": bool}
func NeteaseGetUserPlaylists(limit C.int, offset C.int) *C.char {
	uid := loggedInUid() // 锁内取快照：currentUser 可能被其他线程的 invalidateSession 随时置空
	if uid == 0 {
		lastError = "Not logged in"
		return nil
	}

	limitVal := int(limit)
	if limitVal <= 0 {
		limitVal = 30
	}
	offsetVal := int(offset)

	// 直接使用 service API 获取更完整的歌单信息
	userPlaylists := service.UserPlaylistService{
		Uid:    strconv.FormatInt(uid, 10),
		Limit:  strconv.Itoa(limitVal),
		Offset: strconv.Itoa(offsetVal),
	}
	code, response := userPlaylists.UserPlaylist()
	if code != 200 {
		lastError = "UserPlaylist API returned code: " + strconv.FormatFloat(code, 'f', 0, 64)
		return nil
	}

	// 解析歌单数组
	var playlists []PlaylistInfo
	_, _ = jsonparser.ArrayEach(response, func(value []byte, dataType jsonparser.ValueType, offset int, err error) {
		var p PlaylistInfo
		if id, err := jsonparser.GetInt(value, "id"); err == nil {
			p.ID = id
		}
		if name, err := jsonparser.GetString(value, "name"); err == nil {
			p.Name = name
		}
		if trackCount, err := jsonparser.GetInt(value, "trackCount"); err == nil {
			p.SongCount = int(trackCount)
		}
		if coverUrl, err := jsonparser.GetString(value, "coverImgUrl"); err == nil {
			p.CoverUrl = coverUrl
		}
		if creatorId, err := jsonparser.GetInt(value, "userId"); err == nil {
			p.CreatorId = creatorId
		}
		if specialType, err := jsonparser.GetInt(value, "specialType"); err == nil {
			p.SpecialType = int(specialType)
		}
		playlists = append(playlists, p)
	}, "playlist")

	// 获取是否有更多
	hasMore, _ := jsonparser.GetBoolean(response, "more")

	result := struct {
		Playlists []PlaylistInfo `json:"playlists"`
		HasMore   bool           `json:"hasMore"`
	}{
		Playlists: playlists,
		HasMore:   hasMore,
	}

	jsonBytes, err := json.Marshal(result)
	if err != nil {
		lastError = "Failed to marshal playlists: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseGetPlaylistDetail
// NeteaseGetPlaylistDetail 获取歌单详情（包含歌单信息和歌曲）
// playlistId: 歌单 ID
// 返回: JSON 字符串，包含歌单信息 {"id", "name", "songCount", "coverUrl", "creatorId", "songs": [...]}
func NeteaseGetPlaylistDetail(playlistId C.longlong) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	response, err := fetchPlaylistDetailAPI(int64(playlistId))
	if err != nil {
		lastError = "PlaylistDetail API failed: " + err.Error()
		return nil
	}

	// 解析歌单基本信息
	var result struct {
		ID        int64      `json:"id"`
		Name      string     `json:"name"`
		SongCount int        `json:"songCount"`
		CoverUrl  string     `json:"coverUrl"`
		CreatorId int64      `json:"creatorId"`
		Songs     []SongInfo `json:"songs"`
	}

	if id, err := jsonparser.GetInt(response, "playlist", "id"); err == nil {
		result.ID = id
	}
	if name, err := jsonparser.GetString(response, "playlist", "name"); err == nil {
		result.Name = name
	}
	if trackCount, err := jsonparser.GetInt(response, "playlist", "trackCount"); err == nil {
		result.SongCount = int(trackCount)
	}
	if coverUrl, err := jsonparser.GetString(response, "playlist", "coverImgUrl"); err == nil {
		result.CoverUrl = coverUrl
	}
	if creatorId, err := jsonparser.GetInt(response, "playlist", "userId"); err == nil {
		result.CreatorId = creatorId
	}

	// 解析歌曲列表
	_, _ = jsonparser.ArrayEach(response, func(value []byte, dataType jsonparser.ValueType, offset int, err error) {
		result.Songs = append(result.Songs, parseTrackToSongInfo(value))
	}, "playlist", "tracks")

	jsonBytes, err := json.Marshal(result)
	if err != nil {
		lastError = "Failed to marshal playlist detail: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseGetPlaylistSongs
// NeteaseGetPlaylistSongs 获取指定歌单的歌曲
// playlistId: 歌单 ID
// getAll: 1 = 获取全部歌曲, 0 = 只获取第一页
// 返回: JSON 数组字符串，包含歌曲信息
func NeteaseGetPlaylistSongs(playlistId C.longlong, getAll C.int) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	result, err := fetchPlaylistSongsDirect(int64(playlistId), getAll == 1)
	if err != nil {
		lastError = "FetchSongsOfPlaylist failed: " + err.Error()
		return nil
	}

	jsonBytes, err := json.Marshal(result)
	if err != nil {
		lastError = "Failed to marshal playlist songs: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

//export NeteaseSearchPlaylistsByKeyword
// NeteaseSearchPlaylistsByKeyword 根据关键词搜索用户歌单
// keyword: 搜索关键词 (支持 | 分隔多个关键词)
// 返回: JSON 数组字符串，包含匹配的歌单信息
func NeteaseSearchPlaylistsByKeyword(keywordC *C.char) *C.char {
	uid := loggedInUid() // 锁内取快照：currentUser 可能被其他线程的 invalidateSession 随时置空
	if uid == 0 {
		lastError = "Not logged in"
		return nil
	}

	keyword := C.GoString(keywordC)
	if keyword == "" {
		lastError = "Keyword is empty"
		return nil
	}

	// 拆分关键词 (支持 | 分隔)
	var keywords []string
	for _, k := range splitKeywords(keyword) {
		if k != "" {
			keywords = append(keywords, k)
		}
	}

	if len(keywords) == 0 {
		lastError = "No valid keywords"
		return nil
	}

	// 获取所有歌单并匹配 - 直接使用 API
	var matchedPlaylists []PlaylistInfo
	offset := 0
	for {
		userPlaylists := service.UserPlaylistService{
			Uid:    strconv.FormatInt(uid, 10),
			Limit:  "50",
			Offset: strconv.Itoa(offset),
		}
		code, response := userPlaylists.UserPlaylist()
		if code != 200 {
			break
		}

		count := 0
		_, _ = jsonparser.ArrayEach(response, func(value []byte, dataType jsonparser.ValueType, off int, err error) {
			count++
			name, _ := jsonparser.GetString(value, "name")
			for _, kw := range keywords {
				if containsIgnoreCase(name, kw) {
					var p PlaylistInfo
					if id, err := jsonparser.GetInt(value, "id"); err == nil {
						p.ID = id
					}
					p.Name = name
					if trackCount, err := jsonparser.GetInt(value, "trackCount"); err == nil {
						p.SongCount = int(trackCount)
					}
					if coverUrl, err := jsonparser.GetString(value, "coverImgUrl"); err == nil {
						p.CoverUrl = coverUrl
					}
					if creatorId, err := jsonparser.GetInt(value, "userId"); err == nil {
						p.CreatorId = creatorId
					}
					matchedPlaylists = append(matchedPlaylists, p)
					break // 已匹配，跳到下一个歌单
				}
			}
		}, "playlist")

		hasMore, _ := jsonparser.GetBoolean(response, "more")
		if !hasMore || count == 0 {
			break
		}
		offset += count
	}

	jsonBytes, err := json.Marshal(matchedPlaylists)
	if err != nil {
		lastError = "Failed to marshal matched playlists: " + err.Error()
		return nil
	}

	return C.CString(string(jsonBytes))
}

// splitKeywords 分割关键词 (支持 | 分隔)
func splitKeywords(s string) []string {
	var result []string
	current := ""
	for _, c := range s {
		if c == '|' {
			if current != "" {
				result = append(result, current)
				current = ""
			}
		} else {
			current += string(c)
		}
	}
	if current != "" {
		result = append(result, current)
	}
	return result
}

// containsIgnoreCase 不区分大小写的字符串包含检查
func containsIgnoreCase(s, substr string) bool {
	// 简单实现：转换为小写后比较
	sLower := ""
	for _, c := range s {
		if c >= 'A' && c <= 'Z' {
			sLower += string(c + 32)
		} else {
			sLower += string(c)
		}
	}
	substrLower := ""
	for _, c := range substr {
		if c >= 'A' && c <= 'Z' {
			substrLower += string(c + 32)
		} else {
			substrLower += string(c)
		}
	}
	
	// 检查是否包含
	for i := 0; i <= len(sLower)-len(substrLower); i++ {
		if sLower[i:i+len(substrLower)] == substrLower {
			return true
		}
	}
	return false
}

//export NeteaseSearchSongs
// NeteaseSearchSongs 全站搜索单曲（go-musicfox SearchService，Type=1）
// keyword: 搜索关键词；limit: 返回数量（默认 30）
// 返回: 网易云 search/get 原生 JSON（result.songs[]）
func NeteaseSearchSongs(keywordC *C.char, limitC *C.char) *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}

	keyword := C.GoString(keywordC)
	if keyword == "" {
		lastError = "Keyword is empty"
		return nil
	}

	limit := C.GoString(limitC)
	if limit == "" {
		limit = "30"
	}

	searchService := service.SearchService{
		S:      keyword,
		Type:   "1", // 1 = 单曲
		Limit:  limit,
		Offset: "0",
	}

	code, resp := searchService.Search()
	if code != 200 || len(resp) == 0 {
		lastError = "Search failed (code=" + strconv.Itoa(int(code)) + ")"
		return nil
	}

	return C.CString(string(resp))
}
