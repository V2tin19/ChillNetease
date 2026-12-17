package main

import "C"
import (
	"encoding/json"
	"github.com/go-musicfox/netease-music/service"
	"strconv"
)

func addResult(code float64, body []byte) int {
	var reply struct {
		Code   int
		Status int
	}
	if json.Unmarshal(body, &reply) != nil {
		return -1
	}
	if code != 200 || reply.Code != 200 {
		if reply.Code > 0 && reply.Code != 200 {
			return reply.Code
		}
		return -1
	}
	if reply.Status != 0 && reply.Status != 200 {
		return reply.Status
	}
	return 200
}

//export NeteaseAddToPlaylist
func NeteaseAddToPlaylist(uid, pid, song C.longlong) C.int {
	if uid <= 0 || pid <= 0 || song <= 0 || currentUser == nil || currentUser.UserId != int64(uid) {
		return 301
	}
	svc := service.PlaylistTrackAddService{
		Id:      strconv.FormatInt(int64(pid), 10),
		SongIds: []string{strconv.FormatInt(int64(song), 10)},
	}
	return C.int(addResult(svc.AddTracks()))
}
