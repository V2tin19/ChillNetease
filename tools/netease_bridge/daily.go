package main

/*
#include <stdlib.h>
*/
import "C"

import (
	"encoding/json"
	"fmt"
	"github.com/go-musicfox/netease-music/service"
)

func dailyMetadata(body []byte) []SongInfo {
	var response struct {
		Code int
		Data struct {
			DailySongs []struct {
				ID   int64
				Name string
				Dt   int64
				Ar   []struct{ Name string }
				Al   struct {
					ID           int64
					Name, PicUrl string
				}
			}
		}
	}
	if json.Unmarshal(body, &response) != nil || response.Code != 200 {
		return nil
	}
	var songs []SongInfo
	seen := make(map[int64]bool)
	for _, s := range response.Data.DailySongs {
		if s.ID <= 0 || seen[s.ID] || s.Name == "" {
			continue
		}
		seen[s.ID] = true
		item := SongInfo{ID: s.ID, Name: s.Name, Duration: float64(s.Dt) / 1000,
			Album: s.Al.Name, AlbumID: s.Al.ID, CoverUrl: s.Al.PicUrl}
		for _, a := range s.Ar {
			item.Artists = append(item.Artists, a.Name)
		}
		songs = append(songs, item)
	}
	return songs
}

//export NeteaseGetDailySongs
func NeteaseGetDailySongs() *C.char {
	if !initialized {
		lastError = "Not initialized"
		return nil
	}
	sessionMutex.Lock()
	loggedIn := currentUser != nil && currentUser.UserId > 0
	sessionMutex.Unlock()
	if !loggedIn {
		lastError = "Not logged in"
		return nil
	}
	svc := service.RecommendSongsService{}
	code, body := svc.RecommendSongs()
	if code != 200 {
		if int(code) == 301 || int(code) == -462 {
			invalidateSession(fmt.Sprintf("DailySongs HTTP/API code %.0f", code))
		}
		lastError = fmt.Sprintf("DailySongs API returned code %.0f", code)
		return nil
	}
	var status struct {
		Code int `json:"code"`
	}
	if json.Unmarshal(body, &status) == nil && status.Code != 200 {
		if status.Code == 301 || status.Code == -462 {
			invalidateSession(fmt.Sprintf("DailySongs response code %d", status.Code))
		}
		lastError = fmt.Sprintf("DailySongs returned code %d", status.Code)
		return nil
	}
	songs := dailyMetadata(body)
	if len(songs) == 0 {
		lastError = "DailySongs returned empty list"
		return nil
	}
	data, err := json.Marshal(songs)
	if err != nil {
		lastError = "Failed to marshal daily songs: " + err.Error()
		return nil
	}
	return C.CString(string(data))
}
