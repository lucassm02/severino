package main

import (
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"sync"
)

// The protocol, mirrored by WslTunnel.cs. After the magic, frames both ways:
// type (1 byte), connection (4, big endian), length (4, big endian), payload.
const (
	magic    = "\x00SEVERINO-TUNNEL\n"
	protocol = 1

	frameHello  = 1 // agent → Windows: JSON
	frameConfig = 2 // Windows → agent: JSON
	frameStatus = 3 // agent → Windows: JSON
	frameOpen   = 4 // agent → Windows: the endpoint the app called, "127.77.0.5:80"
	frameData   = 5
	frameEnd    = 6 // this side sends nothing more (half-close)
	frameReset  = 7 // the connection is gone, both ways
	frameCredit = 8 // 4 bytes: how much more the other side may send

	headerSize = 9
	maxData    = 64 * 1024
	maxFrame   = 16 * 1024 * 1024 // a config with thousands of names still fits

	// window is what one connection may have in flight each way. A connection whose reader is
	// slow stops there, and the others go on.
	window = 1024 * 1024
)

type hello struct {
	Protocol int    `json:"protocol"`
	Version  string `json:"version"`
}

type tunnel struct {
	out       io.Writer
	writing   sync.Mutex
	broken    chan struct{} // closed when out fails: nobody is on the other side
	breakOnce sync.Once
	configure func(config)

	mu    sync.Mutex
	conns map[uint32]*conn
	next  uint32
}

func newTunnel(out io.Writer, configure func(config)) *tunnel {
	return &tunnel{out: out, configure: configure, conns: map[uint32]*conn{}, broken: make(chan struct{})}
}

func (t *tunnel) send(kind byte, id uint32, payload []byte) {
	frame := make([]byte, headerSize+len(payload))
	frame[0] = kind
	binary.BigEndian.PutUint32(frame[1:], id)
	binary.BigEndian.PutUint32(frame[5:], uint32(len(payload)))
	copy(frame[headerSize:], payload)
	t.writing.Lock()
	_, err := t.out.Write(frame)
	t.writing.Unlock()
	if err != nil {
		t.breakOnce.Do(func() { close(t.broken) })
	}
}

func (t *tunnel) sendJSON(kind byte, value any) {
	payload, _ := json.Marshal(value)
	t.send(kind, 0, payload)
}

// read handles what Windows sends until it leaves; a clean end is nil.
func (t *tunnel) read(in io.Reader) error {
	header := make([]byte, headerSize)
	for {
		if _, err := io.ReadFull(in, header); err != nil {
			return nil // Severino left
		}
		id, size := binary.BigEndian.Uint32(header[1:]), binary.BigEndian.Uint32(header[5:])
		if size > maxFrame {
			return fmt.Errorf("frame of %d bytes", size)
		}
		payload := make([]byte, size)
		if _, err := io.ReadFull(in, payload); err != nil {
			return nil
		}
		switch header[0] {
		case frameConfig:
			var c config
			if err := json.Unmarshal(payload, &c); err != nil {
				return fmt.Errorf("config: %w", err)
			}
			t.configure(c)
		case frameData, frameEnd, frameReset, frameCredit:
			t.mu.Lock()
			c := t.conns[id]
			t.mu.Unlock()
			if c == nil {
				continue // closed here a moment ago
			}
			switch header[0] {
			case frameData:
				c.push(payload)
			case frameEnd:
				c.push(nil)
			case frameReset:
				c.abort(false)
			case frameCredit:
				if size == 4 {
					c.addCredit(int(binary.BigEndian.Uint32(payload)))
				}
			}
		default:
			return fmt.Errorf("unknown frame %d", header[0])
		}
	}
}

// accept takes a connection an app made to endpoint and starts carrying it.
func (t *tunnel) accept(socket net.Conn, endpoint string) {
	c := &conn{tunnel: t, socket: socket, credit: window}
	c.changed = sync.NewCond(&c.mu)
	t.mu.Lock()
	t.next++
	c.id = t.next
	t.conns[c.id] = c
	t.mu.Unlock()

	t.send(frameOpen, c.id, []byte(endpoint))
	go c.toWindows()
	go c.toApp()
}

type conn struct {
	tunnel *tunnel
	socket net.Conn
	id     uint32

	mu      sync.Mutex
	changed *sync.Cond
	queue   [][]byte // from Windows, not yet written to the app
	queued  int
	ended   bool // Windows sends nothing more
	credit  int  // what may still be sent to Windows
	gone    bool
	halves  int // directions finished
}

func (c *conn) push(data []byte) {
	c.mu.Lock()
	if data == nil {
		c.ended = true
	} else {
		c.queue = append(c.queue, data)
		c.queued += len(data)
	}
	over := c.queued > window
	c.changed.Broadcast()
	c.mu.Unlock()
	if over {
		c.abort(true) // the other side ignored the window
	}
}

func (c *conn) addCredit(n int) {
	c.mu.Lock()
	c.credit += n
	c.changed.Broadcast()
	c.mu.Unlock()
}

func (c *conn) toWindows() {
	buffer := make([]byte, maxData)
	for {
		c.mu.Lock()
		for c.credit <= 0 && !c.gone {
			c.changed.Wait()
		}
		if c.gone {
			c.mu.Unlock()
			return
		}
		limit := min(c.credit, maxData)
		c.mu.Unlock()

		n, err := c.socket.Read(buffer[:limit])
		if n > 0 {
			c.mu.Lock()
			c.credit -= n
			c.mu.Unlock()
			c.tunnel.send(frameData, c.id, buffer[:n])
		}
		if errors.Is(err, io.EOF) {
			c.tunnel.send(frameEnd, c.id, nil)
			c.finishHalf()
			return
		}
		if err != nil {
			c.abort(true)
			return
		}
	}
}

func (c *conn) toApp() {
	written := 0
	for {
		c.mu.Lock()
		for len(c.queue) == 0 && !c.ended && !c.gone {
			c.changed.Wait()
		}
		if c.gone {
			c.mu.Unlock()
			return
		}
		if len(c.queue) == 0 {
			c.mu.Unlock()
			if half, ok := c.socket.(interface{ CloseWrite() error }); ok {
				half.CloseWrite()
			}
			c.finishHalf()
			return
		}
		data := c.queue[0]
		c.queue = c.queue[1:]
		c.mu.Unlock()

		if _, err := c.socket.Write(data); err != nil {
			c.abort(true)
			return
		}
		c.mu.Lock()
		c.queued -= len(data)
		c.mu.Unlock()
		if written += len(data); written >= window/4 {
			credit := make([]byte, 4)
			binary.BigEndian.PutUint32(credit, uint32(written))
			c.tunnel.send(frameCredit, c.id, credit)
			written = 0
		}
	}
}

// finishHalf closes the connection once both directions ended.
func (c *conn) finishHalf() {
	c.mu.Lock()
	c.halves++
	last := c.halves == 2 && !c.gone
	if last {
		c.gone = true
	}
	c.mu.Unlock()
	if last {
		c.forget()
		c.socket.Close()
	}
}

// abort drops the connection at once, telling Windows unless it was the one who dropped it.
func (c *conn) abort(tell bool) {
	c.mu.Lock()
	if c.gone {
		c.mu.Unlock()
		return
	}
	c.gone = true
	c.queue = nil
	c.changed.Broadcast()
	c.mu.Unlock()
	c.forget()
	if tcp, ok := c.socket.(*net.TCPConn); ok {
		tcp.SetLinger(0) // the app sees a reset, not a clean end
	}
	c.socket.Close()
	if tell {
		c.tunnel.send(frameReset, c.id, nil)
	}
}

func (c *conn) forget() {
	c.tunnel.mu.Lock()
	delete(c.tunnel.conns, c.id)
	c.tunnel.mu.Unlock()
}
