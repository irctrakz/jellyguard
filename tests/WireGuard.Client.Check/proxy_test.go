package main

import (
	"context"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"testing"

	"golang.zx2c4.com/wireguard/conn"
)

type countedBind struct {
	conn.Bind
	sends int
}

func (b *countedBind) Send(_ [][]byte, _ conn.Endpoint) error { b.sends++; return nil }
func (b *countedBind) Open(port uint16) ([]conn.ReceiveFunc, uint16, error) {
	return []conn.ReceiveFunc{func(_ [][]byte, sizes []int, _ []conn.Endpoint) (int, error) { sizes[0] = 4; return 1, nil }}, port, nil
}
func TestPacketLossAndRecovery(t *testing.T) {
	inner := &countedBind{}
	bind := &outageBind{Bind: inner}
	readers, _, err := bind.Open(1)
	if err != nil {
		t.Fatal(err)
	}
	for _, drop := range []bool{false, true, false} {
		bind.drop.Store(drop)
		before := inner.sends
		if err := bind.Send(nil, nil); err != nil {
			t.Fatal(err)
		}
		if (inner.sends == before) != drop {
			t.Fatal("outgoing loss not applied")
		}
		sizes := []int{0}
		_, err := readers[0](nil, sizes, nil)
		if err != nil || (sizes[0] == 0) != drop {
			t.Fatal("incoming loss/recovery not applied")
		}
	}
}
func TestProxyCannotChangeMappedDestinationOrSpoofSource(t *testing.T) {
	backend := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Host != "10.77.0.1:8096" || r.URL.RequestURI() != "/jellyfin/System/Info/Public?q=1" {
			t.Error("mapped host or base path changed")
		}
		if r.Header.Get("X-Forwarded-For") != "" || r.Header.Get("X-Real-IP") != "" {
			t.Error("source address fabricated")
		}
		_, _ = io.WriteString(w, "mapped")
	}))
	defer backend.Close()
	proxy := httptest.NewServer(mappedProxy(netip.MustParseAddrPort("10.77.0.1:8096"), func(ctx context.Context) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, "tcp", backend.Listener.Addr().String())
	}))
	defer proxy.Close()
	request, _ := http.NewRequest(http.MethodGet, proxy.URL+"/jellyfin/System/Info/Public?q=1", nil)
	request.Host = "unrelated.invalid"
	request.Header.Set("X-Forwarded-For", "1.2.3.4")
	request.Header.Set("X-Real-IP", "1.2.3.4")
	reply, err := http.DefaultClient.Do(request)
	if err != nil {
		t.Fatal(err)
	}
	defer reply.Body.Close()
	bytes, err := io.ReadAll(reply.Body)
	if err != nil || string(bytes) != "mapped" {
		t.Fatal("mapped proxy failed")
	}
}
