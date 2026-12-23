package main

import (
	"errors"
	"net"
	"net/netip"
	"os"
	"regexp"
	"strings"
	"sync"
	"syscall"
)

// config is all Windows tells the agent: where to listen and which names lead there.
type config struct {
	Endpoints []string   `json:"endpoints"` // "127.77.0.5:80"
	Names     []nameLine `json:"names"`
}

type nameLine struct {
	Name    string `json:"name"`
	Address string `json:"address"`
}

type status struct {
	// Redirect is false when the distro has no usable iptables and the agent holds the ports
	// itself: an app there cannot open one of them on 0.0.0.0.
	Redirect bool         `json:"redirect"`
	Names    int          `json:"names"`
	Refused  []refusedTcp `json:"refused"` // endpoints not listening, and why
	Error    string       `json:"error,omitempty"`
}

type refusedTcp struct {
	Endpoint string `json:"endpoint"`
	Error    string `json:"error"`
}

// severinoRange is the only place the agent listens for: never the distro's own addresses.
var severinoRange = netip.MustParsePrefix("127.77.0.0/16")

var validName = regexp.MustCompile(`^[a-z0-9_]([a-z0-9_.-]*[a-z0-9_])?$`)

// front is the side the apps see: the listeners, the nat rules and the names in /etc/hosts.
type front struct {
	nat      *nat
	hosts    string
	accepted func(net.Conn, string)
	report   func(status)

	mu        sync.Mutex
	current   config
	redirect  bool
	listeners map[string]net.Listener
	last      *status
	closed    bool
}

func newFront(nat *nat, hosts string) *front {
	return &front{nat: nat, hosts: hosts, listeners: map[string]net.Listener{}, redirect: nat.available()}
}

func (f *front) configure(c config) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.current = c
	f.last = nil // a config is always answered
	f.apply()
}

// check tries refused ports again and puts back what another program took out.
func (f *front) check() {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.apply()
}

func (f *front) apply() {
	if f.closed {
		return
	}
	result := status{Redirect: f.redirect, Refused: []refusedTcp{}}
	wanted := map[string]bool{}
	for _, endpoint := range f.current.Endpoints {
		address, err := netip.ParseAddrPort(endpoint)
		if err != nil || !severinoRange.Contains(address.Addr()) || address.Port() == 0 {
			result.Refused = append(result.Refused, refusedTcp{endpoint, "not a Severino address"})
			continue
		}
		wanted[endpoint] = true
	}
	for endpoint, listener := range f.listeners {
		if !wanted[endpoint] {
			listener.Close()
			delete(f.listeners, endpoint)
		}
	}

	if !f.redirect {
		f.listen(wanted, &result)
	} else {
		f.listen(wanted, &result)
		targets := map[string]string{}
		for endpoint, listener := range f.listeners {
			targets[endpoint] = listener.Addr().String()
		}
		if err := f.nat.apply(targets); err != nil {
			// The kernel or the distro refused the rules: hold the ports directly from now on.
			f.nat.remove()
			f.closeListeners()
			f.redirect, result.Redirect = false, false
			result.Refused = result.Refused[:0]
			f.listen(wanted, &result)
		}
	}

	// A name goes in only when something answers for it; otherwise it would hide the real one.
	answering := map[string]bool{}
	for endpoint := range wanted {
		if f.listeners[endpoint] != nil || heldByAnother(result.Refused, endpoint) {
			answering[netip.MustParseAddrPort(endpoint).Addr().String()] = true
		}
	}
	var lines []nameLine
	for _, line := range f.current.Names {
		if answering[line.Address] && validName.MatchString(line.Name) {
			lines = append(lines, line)
		}
	}
	result.Names = len(lines)
	if err := writeHosts(f.hosts, lines); err != nil {
		result.Error = err.Error()
	}
	if f.last == nil || !same(*f.last, result) {
		f.last = &result
		f.report(result)
	}
}

const heldText = "held by the Severino agent of another distro"

// heldByAnother: WSL 2 distros may share one network. Without iptables, the agent of the first
// distro holds the exact address and serves the others too; this one takes over when it leaves.
func heldByAnother(refused []refusedTcp, endpoint string) bool {
	for _, r := range refused {
		if r.Endpoint == endpoint {
			return r.Error == heldText
		}
	}
	return false
}

func (f *front) listen(wanted map[string]bool, result *status) {
	for endpoint := range wanted {
		if f.listeners[endpoint] != nil {
			continue
		}
		at := endpoint
		if f.redirect {
			// A high port of its own, with a rule bringing the real one here: listening on
			// 127.77.0.5:5432 itself would stop a database in the distro from opening
			// 0.0.0.0:5432. On 127.0.0.1 because WSL's mirrored network only answers there.
			at = "127.0.0.1:0"
		}
		listener, err := net.Listen("tcp4", at)
		if err != nil {
			reason := err.Error()
			if errors.Is(err, syscall.EADDRINUSE) {
				reason = "the port is in use in the distro"
				if table, err := os.ReadFile("/proc/net/tcp"); err == nil && heldExactly(string(table), endpoint) {
					reason = heldText
				}
			}
			result.Refused = append(result.Refused, refusedTcp{endpoint, reason})
			continue
		}
		f.listeners[endpoint] = listener
		go func() {
			for {
				socket, err := listener.Accept()
				if errors.Is(err, net.ErrClosed) {
					return
				}
				if err != nil {
					continue
				}
				f.accepted(socket, endpoint)
			}
		}()
	}
}

func (f *front) closeListeners() {
	for endpoint, listener := range f.listeners {
		listener.Close()
		delete(f.listeners, endpoint)
	}
}

// close leaves the distro as it was.
func (f *front) close() {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.closed = true
	writeHosts(f.hosts, nil)
	f.nat.remove()
	f.closeListeners()
}

func same(a, b status) bool {
	if a.Redirect != b.Redirect || a.Names != b.Names || a.Error != b.Error || len(a.Refused) != len(b.Refused) {
		return false
	}
	reasons := map[refusedTcp]bool{}
	for _, r := range a.Refused {
		reasons[r] = true
	}
	for _, r := range b.Refused {
		if !reasons[r] {
			return false
		}
	}
	return true
}

// heldExactly: /proc/net/tcp has a listener on that very address, not on 0.0.0.0.
func heldExactly(table, endpoint string) bool {
	address := netip.MustParseAddrPort(endpoint)
	ip := address.Addr().As4()
	const hex = "0123456789ABCDEF"
	var local strings.Builder
	for i := 3; i >= 0; i-- { // the kernel prints the address as a little-endian number
		local.WriteByte(hex[ip[i]>>4])
		local.WriteByte(hex[ip[i]&15])
	}
	local.WriteByte(':')
	for shift := 12; shift >= 0; shift -= 4 {
		local.WriteByte(hex[address.Port()>>shift&15])
	}
	for _, line := range strings.Split(table, "\n") {
		if fields := strings.Fields(line); len(fields) > 3 && fields[1] == local.String() && fields[3] == "0A" {
			return true
		}
	}
	return false
}
