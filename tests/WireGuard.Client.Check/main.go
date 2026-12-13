package main

import (
	"bufio"
	"context"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"io"
	"net/netip"
	"os"
	"strconv"
	"strings"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

func main() {
	if err := run(); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func run() error {
	if len(os.Args) == 2 && os.Args[1] == "--key" {
		return generateKey()
	}
	if len(os.Args) != 3 && !(len(os.Args) == 4 && os.Args[3] == "--proxy") {
		return fmt.Errorf("expected config and virtual TCP destination")
	}
	file, err := os.Open(os.Args[1])
	if err != nil {
		return err
	}
	defer file.Close()
	values := make(map[string]string)
	scan := bufio.NewScanner(file)
	section := ""
	for scan.Scan() {
		line := strings.TrimSpace(scan.Text())
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		if strings.HasPrefix(line, "[") {
			section = line
			continue
		}
		name, value, ok := strings.Cut(line, "=")
		if !ok {
			return fmt.Errorf("invalid client configuration")
		}
		key := section + strings.TrimSpace(name)
		if _, exists := values[key]; exists {
			return fmt.Errorf("duplicate client field")
		}
		values[key] = strings.TrimSpace(value)
	}
	if err := scan.Err(); err != nil {
		return err
	}
	address, err := netip.ParsePrefix(values["[Interface]Address"])
	if err != nil || address.Bits() != 32 {
		return fmt.Errorf("invalid client address")
	}
	target, err := netip.ParseAddrPort(os.Args[2])
	if err != nil {
		return err
	}
	if values["[Peer]AllowedIPs"] != target.Addr().String()+"/32" {
		return fmt.Errorf("client routes are broader than the virtual service")
	}
	mtu, err := strconv.Atoi(values["[Interface]MTU"])
	if err != nil {
		return err
	}
	tun, network, err := netstack.CreateNetTUN([]netip.Addr{address.Addr()}, nil, mtu)
	if err != nil {
		return err
	}
	bind := &outageBind{Bind: conn.NewDefaultBind()}
	dev := device.NewDevice(tun, bind, device.NewLogger(device.LogLevelSilent, ""))
	defer dev.Close()
	key := func(value string) (string, error) {
		raw, err := base64.StdEncoding.DecodeString(value)
		if err != nil || len(raw) != 32 {
			return "", fmt.Errorf("invalid WireGuard key")
		}
		return hex.EncodeToString(raw), nil
	}
	private, err := key(values["[Interface]PrivateKey"])
	if err != nil {
		return err
	}
	public, err := key(values["[Peer]PublicKey"])
	if err != nil {
		return err
	}
	ipc := "private_key=" + private + "\npublic_key=" + public + "\nendpoint=" + values["[Peer]Endpoint"] +
		"\nallowed_ip=" + values["[Peer]AllowedIPs"] + "\n"
	if keepalive := values["[Peer]PersistentKeepalive"]; keepalive != "" {
		ipc += "persistent_keepalive_interval=" + keepalive + "\n"
	}
	if err := dev.IpcSet(ipc); err != nil {
		return err
	}
	if err := dev.Up(); err != nil {
		return err
	}
	if len(os.Args) == 4 {
		return serveProxy(network, target, bind)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	stream, err := network.DialContextTCPAddrPort(ctx, target)
	if err != nil {
		return err
	}
	defer stream.Close()
	stream.SetDeadline(time.Now().Add(10 * time.Second))
	payload := []byte("wgslirp-j4-encrypted")
	if _, err := stream.Write(payload); err != nil {
		return err
	}
	reply := make([]byte, len(payload))
	if _, err := io.ReadFull(stream, reply); err != nil {
		return err
	}
	if string(reply) != string(payload) {
		return fmt.Errorf("encrypted echo mismatch")
	}
	denied, stop := context.WithTimeout(context.Background(), time.Second)
	defer stop()
	extra, err := network.DialContextTCPAddrPort(denied, netip.MustParseAddrPort("1.1.1.1:80"))
	if err == nil {
		extra.Close()
		return fmt.Errorf("unrelated Internet connection succeeded")
	}
	fmt.Println("WireGuard client configuration passed encrypted mapped TCP and narrow route checks.")
	return nil
}
