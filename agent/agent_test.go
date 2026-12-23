package main

import (
	"bytes"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestBlockGoesFirstAndLeavesNoTrace(t *testing.T) {
	original := "127.0.0.1\tlocalhost\r\n127.0.0.1 meuapp.sev\nno newline at the end"
	lines := []nameLine{{"meuapp.sev", "127.77.0.1"}, {"pedidos.loja", "127.77.0.5"}}
	with := withBlock(original, lines)
	want := startMarker + "\n127.77.0.1  meuapp.sev\n127.77.0.5  pedidos.loja\n" + endMarker + "\n" + original
	if with != want {
		t.Fatalf("got %q", with)
	}
	if again := withBlock(with, lines); again != with {
		t.Fatalf("not idempotent: %q", again)
	}
	if back := withBlock(with, nil); back != original {
		t.Fatalf("got %q", back)
	}
}

func TestNatWritesOneRulePerPortAndHooksOnce(t *testing.T) {
	var calls []string
	hooked := false
	n := newNat("Ubuntu", func(stdin, name string, args ...string) error {
		line := name + " " + strings.Join(args, " ")
		calls = append(calls, line+"\n"+stdin)
		if strings.Contains(line, "-C OUTPUT") && !hooked {
			return errors.New("no rule")
		}
		hooked = hooked || strings.Contains(line, "-I OUTPUT")
		return nil
	})
	targets := map[string]string{"127.77.0.5:5432": "127.0.0.1:40001"}
	if err := n.apply(targets); err != nil {
		t.Fatal(err)
	}
	if len(calls) != 3 || !strings.Contains(calls[1], "-d 127.77.0.5/32 -p tcp --dport 5432 -j DNAT --to-destination 127.0.0.1:40001\nCOMMIT\n") {
		t.Fatalf("got %q", calls)
	}
	n.apply(targets)
	if len(calls) != 4 {
		t.Fatalf("an unchanged set was written again: %q", calls[4:])
	}
	if len(n.chain) > 28 {
		t.Fatalf("chain name too long: %s", n.chain)
	}
}

func TestHeldExactly(t *testing.T) {
	table := "  sl  local_address rem_address   st\n   0: 05004D7F:0050 00000000:0000 0A 0\n   1: 00000000:1538 00000000:0000 0A 0\n"
	if !heldExactly(table, "127.77.0.5:80") || heldExactly(table, "127.77.0.5:5432") {
		t.Fatal("wrong reading of /proc/net/tcp")
	}
}

func TestFrontRefusesAddressesOutsideItsRangeAndLeavesTheirNamesOut(t *testing.T) {
	hosts := filepath.Join(t.TempDir(), "hosts")
	os.WriteFile(hosts, []byte("127.0.0.1 localhost\n"), 0o644)
	ok := func(string, string, ...string) error { return nil }
	f := newFront(newNat("x", ok), hosts)
	var got status
	f.report = func(s status) { got = s }
	f.configure(config{
		Endpoints: []string{"127.77.0.5:80", "0.0.0.0:80", "127.0.0.1:22"},
		Names:     []nameLine{{"pedidos.loja", "127.77.0.5"}, {"outro.loja", "127.77.0.9"}, {"bad name\n1.2.3.4 x", "127.77.0.5"}},
	})
	if len(got.Refused) != 2 || got.Names != 1 || !got.Redirect {
		t.Fatalf("got %+v", got)
	}
	text, _ := os.ReadFile(hosts)
	if !strings.HasPrefix(string(text), startMarker+"\n127.77.0.5  pedidos.loja\n"+endMarker+"\n") {
		t.Fatalf("got %q", text)
	}
	f.close()
	if text, _ = os.ReadFile(hosts); string(text) != "127.0.0.1 localhost\n" {
		t.Fatalf("got %q", text)
	}
}

// peer plays Windows over pipes.
type peer struct {
	t   *testing.T
	in  *io.PipeWriter
	out *io.PipeReader
}

func (p peer) next() (byte, uint32, []byte) {
	header := make([]byte, headerSize)
	if _, err := io.ReadFull(p.out, header); err != nil {
		p.t.Fatal(err)
	}
	payload := make([]byte, binary.BigEndian.Uint32(header[5:]))
	io.ReadFull(p.out, payload)
	return header[0], binary.BigEndian.Uint32(header[1:]), payload
}

func (p peer) send(kind byte, id uint32, payload []byte) {
	(&tunnel{out: p.in}).send(kind, id, payload)
}

func newPeer(t *testing.T) (*tunnel, peer) {
	inRead, inWrite := io.Pipe()
	outRead, outWrite := io.Pipe()
	tun := newTunnel(outWrite, func(config) {})
	go tun.read(inRead)
	return tun, peer{t, inWrite, outRead}
}

func tcpPair(t *testing.T) (app, agent net.Conn) {
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	app, err = net.Dial("tcp4", listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	agent, _ = listener.Accept()
	return app, agent
}

func TestConnectionCarriesBothWaysAndHalfCloses(t *testing.T) {
	tun, p := newPeer(t)
	app, agent := tcpPair(t)
	go tun.accept(agent, "127.77.0.5:80")
	kind, id, payload := p.next()
	if kind != frameOpen || string(payload) != "127.77.0.5:80" {
		t.Fatalf("got %d %q", kind, payload)
	}
	app.Write([]byte("hello"))
	if kind, _, payload = p.next(); kind != frameData || string(payload) != "hello" {
		t.Fatalf("got %d %q", kind, payload)
	}
	app.(*net.TCPConn).CloseWrite()
	if kind, _, _ = p.next(); kind != frameEnd {
		t.Fatalf("got %d", kind)
	}
	p.send(frameData, id, []byte("answer after the half-close"))
	p.send(frameEnd, id, nil)
	answer, err := io.ReadAll(app)
	if err != nil || string(answer) != "answer after the half-close" {
		t.Fatalf("got %q %v", answer, err)
	}
	for i := 0; ; i++ {
		tun.mu.Lock()
		left := len(tun.conns)
		tun.mu.Unlock()
		if left == 0 {
			break
		}
		if i > 100 {
			t.Fatal("the connection was not forgotten")
		}
		time.Sleep(10 * time.Millisecond)
	}
}

func TestASenderStopsAtTheWindowAndGoesOnWithCredit(t *testing.T) {
	tun, p := newPeer(t)
	app, agent := tcpPair(t)
	go tun.accept(agent, "127.77.0.5:80")
	_, id, _ := p.next()
	data := bytes.Repeat([]byte("severino"), (window+300000)/8)
	go func() { app.Write(data); app.(*net.TCPConn).CloseWrite() }()

	var got []byte
	for len(got) < window {
		_, _, payload := p.next()
		got = append(got, payload...)
	}
	if len(got) != window {
		t.Fatalf("sent %d past a window of %d", len(got), window)
	}
	frames := make(chan byte, 1)
	go func() {
		kind, _, payload := p.next()
		got = append(got, payload...)
		frames <- kind
	}()
	select {
	case <-frames:
		t.Fatal("sent more without credit")
	case <-time.After(100 * time.Millisecond):
	}
	credit := make([]byte, 4)
	binary.BigEndian.PutUint32(credit, window)
	p.send(frameCredit, id, credit)
	<-frames
	for {
		kind, _, payload := p.next()
		if kind == frameEnd {
			break
		}
		got = append(got, payload...)
	}
	if !bytes.Equal(got, data) {
		t.Fatal("bytes changed on the way")
	}
}

func TestAResetReachesTheApp(t *testing.T) {
	tun, p := newPeer(t)
	app, agent := tcpPair(t)
	go tun.accept(agent, "127.77.0.5:80")
	_, id, _ := p.next()
	p.send(frameReset, id, nil)
	app.SetReadDeadline(time.Now().Add(5 * time.Second))
	if _, err := app.Read(make([]byte, 1)); err == nil || err == io.EOF {
		t.Fatalf("expected a reset, got %v", err)
	}
}
