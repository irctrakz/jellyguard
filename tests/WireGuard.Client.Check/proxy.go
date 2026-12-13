package main

import (
	"bufio"
	"context"
	"crypto/ecdh"
	"crypto/rand"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httputil"
	"net/netip"
	"net/url"
	"os"
	"sync/atomic"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

// Acceptance-only packet loss, controlled over stdin rather than server APIs.
type outageBind struct {
	conn.Bind
	drop atomic.Bool
}

func (b *outageBind) Send(bufs [][]byte, ep conn.Endpoint) error {
	if b.drop.Load() {
		return nil
	}
	return b.Bind.Send(bufs, ep)
}

func (b *outageBind) Open(port uint16) ([]conn.ReceiveFunc, uint16, error) {
	readers, actual, err := b.Bind.Open(port)
	for i, read := range readers {
		readers[i] = func(packets [][]byte, sizes []int, eps []conn.Endpoint) (int, error) {
			n, err := read(packets, sizes, eps)
			if b.drop.Load() {
				for j := 0; j < n; j++ {
					sizes[j] = 0
				}
			}
			return n, err
		}
	}
	return readers, actual, err
}

func generateKey() error {
	key, err := ecdh.X25519().GenerateKey(rand.Reader)
	if err != nil {
		return err
	}
	return json.NewEncoder(os.Stdout).Encode(map[string]string{
		"privateKey": base64.StdEncoding.EncodeToString(key.Bytes()),
		"publicKey":  base64.StdEncoding.EncodeToString(key.PublicKey().Bytes()),
	})
}

func mappedProxy(target netip.AddrPort, dial func(context.Context) (net.Conn, error)) *httputil.ReverseProxy {
	destination := &url.URL{Scheme: "http", Host: target.String()}
	return &httputil.ReverseProxy{
		Rewrite: func(request *httputil.ProxyRequest) {
			request.SetURL(destination)
			request.Out.Host = destination.Host
			// Do not fabricate original-peer attribution or trust caller proxy headers.
			request.Out.Header.Del("X-Forwarded-For")
			request.Out.Header.Del("X-Real-IP")
		},
		Transport: &http.Transport{
			DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
				deadline, cancel := context.WithTimeout(ctx, 20*time.Second)
				defer cancel()
				return dial(deadline)
			},
			ResponseHeaderTimeout: 10 * time.Second,
			IdleConnTimeout:       10 * time.Second,
		},
		ErrorHandler: func(w http.ResponseWriter, _ *http.Request, _ error) {
			http.Error(w, "encrypted test tunnel unavailable", http.StatusBadGateway)
		},
	}
}

func serveProxy(network *netstack.Net, target netip.AddrPort, bind *outageBind) error {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return err
	}
	defer listener.Close()
	proxy := mappedProxy(target, func(ctx context.Context) (net.Conn, error) { return network.DialContextTCPAddrPort(ctx, target) })
	server := &http.Server{Handler: proxy, ReadHeaderTimeout: 10 * time.Second, IdleTimeout: 10 * time.Second}
	defer server.Close()
	if err := json.NewEncoder(os.Stdout).Encode(map[string]string{"proxy": "http://" + listener.Addr().String()}); err != nil {
		return err
	}
	go func() {
		scanner := bufio.NewScanner(os.Stdin)
		for scanner.Scan() {
			switch scanner.Text() {
			case "close-idle":
				proxy.Transport.(*http.Transport).CloseIdleConnections()
				_ = json.NewEncoder(os.Stdout).Encode(map[string]bool{"idle_closed": true})
				continue
			case "drop":
				bind.drop.Store(true)
			case "resume":
				bind.drop.Store(false)
			default:
				continue
			}
			_ = json.NewEncoder(os.Stdout).Encode(map[string]bool{"dropping": bind.drop.Load()})
		}
		_ = server.Close()
	}()
	if err := server.Serve(listener); err != nil && err != http.ErrServerClosed {
		return fmt.Errorf("test proxy stopped: %w", err)
	}
	return nil
}
