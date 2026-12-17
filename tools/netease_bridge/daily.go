package main

/*
#include <stdlib.h>
*/
import "C"

import (
	"encoding/json"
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
		return nil
	}
	svc := service.RecommendSongsService{}
	code, body := svc.RecommendSongs()
	if code != 200 {
		return nil
	}
	songs := dailyMetadata(body)
	if len(songs) == 0 {
		return nil
	}
	data, err := json.Marshal(songs)
	if err != nil {
		return nil
	}
	return C.CString(string(data))
}
