package main

import "testing"

func TestAddResult(t *testing.T) {
	for _, c := range []struct {
		code float64
		body string
		want int
	}{
		{200, `{"code":200}`, 200}, {200, `{"code":502}`, 502}, {301, `{"code":200}`, -1}, {200, "bad", -1}, {200, `{"code":200,"status":401}`, 401},
	} {
		if addResult(c.code, []byte(c.body)) != c.want {
			t.Fatal(c)
		}
	}
}
