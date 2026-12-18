package main

import "testing"

func TestDailyMetadata(t *testing.T) {
	body := []byte(`{"code":200,"data":{"dailySongs":[{"id":42,"name":"A","dt":12345,"ar":[{"name":"B"}],"al":{"name":"C","id":7}},{"id":42,"name":"duplicate"},{"id":0,"name":"bad"}]}}`)
	got := dailyMetadata(body)
	if len(got) != 1 || got[0].Duration != 12.345 || got[0].Artists[0] != "B" || got[0].AlbumID != 7 {
		t.Fatal(got)
	}
	for _, raw := range []string{`{"code":301}`, `{"code":200,"data":{"dailySongs":[]}}`, "bad"} {
		if len(dailyMetadata([]byte(raw))) != 0 {
			t.Fatal(raw)
		}
	}
}
