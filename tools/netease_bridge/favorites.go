package main

import "C"
import (
	"encoding/json"
	"fmt"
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
	if !initialized {
		lastError = "Not initialized"
		return -1
	}
	if uid <= 0 || pid <= 0 || song <= 0 {
		lastError = "Invalid playlist or song ID"
		return -1
	}
	sessionMutex.Lock()
	loggedUid := int64(0)
	if currentUser != nil {
		loggedUid = currentUser.UserId
	}
	sessionMutex.Unlock()
	if loggedUid <= 0 || loggedUid != int64(uid) {
		lastError = "Not logged in"
		return 301
	}
	svc := service.PlaylistTrackAddService{
		Id:      strconv.FormatInt(int64(pid), 10),
		SongIds: []string{strconv.FormatInt(int64(song), 10)},
	}
	code, body := svc.AddTracks()
	res := addResult(code, body)
	if res == 301 || res == -462 || int(code) == 301 || int(code) == -462 {
		invalidateSession(fmt.Sprintf("AddToPlaylist code=%d", res))
		lastError = fmt.Sprintf("AddToPlaylist session invalid (code=%d)", res)
		return 301
	}
	if res != 200 {
		lastError = fmt.Sprintf("AddToPlaylist failed (http=%.0f, code=%d)", code, res)
	}
	return C.int(res)
}
