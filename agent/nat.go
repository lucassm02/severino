package main

import (
	"fmt"
	"hash/fnv"
	"net/netip"
	"os/exec"
	"sort"
	"strings"
)

type runner func(stdin string, name string, args ...string) error

func runCommand(stdin string, name string, args ...string) error {
	command := exec.Command(name, args...)
	command.Stdin = strings.NewReader(stdin)
	if out, err := command.CombinedOutput(); err != nil {
		return fmt.Errorf("%s: %w: %s", name, err, strings.TrimSpace(string(out)))
	}
	return nil
}

// nat keeps the rules that bring the Severino addresses to the agent's ports, in a chain of its
// own hooked to OUTPUT: only connections made in the distro itself go through it.
type nat struct {
	chain   string
	run     runner
	applied string
}

// newNat names the chain after the distro: WSL 2 distros may share one nat table.
func newNat(distro string, run runner) *nat {
	h := fnv.New32a()
	h.Write([]byte(distro))
	return &nat{chain: fmt.Sprintf("SEVERINO-%08x", h.Sum32()), run: run}
}

func (n *nat) available() bool {
	return n.run("", "iptables", "-w", "5", "-t", "nat", "-L", "OUTPUT", "-n") == nil &&
		n.run("", "iptables-restore", "--version") == nil
}

func (n *nat) apply(targets map[string]string) error {
	endpoints := make([]string, 0, len(targets))
	for endpoint := range targets {
		endpoints = append(endpoints, endpoint)
	}
	sort.Strings(endpoints)
	var rules strings.Builder
	fmt.Fprintf(&rules, "*nat\n:%s - [0:0]\n", n.chain)
	for _, endpoint := range endpoints {
		address := netip.MustParseAddrPort(endpoint)
		fmt.Fprintf(&rules, "-A %s -d %s/32 -p tcp --dport %d -j DNAT --to-destination %s\n", n.chain, address.Addr(), address.Port(), targets[endpoint])
	}
	rules.WriteString("COMMIT\n")

	hooked := n.run("", "iptables", "-w", "5", "-t", "nat", "-C", "OUTPUT", "-j", n.chain) == nil
	if hooked && n.applied == rules.String() {
		return nil
	}
	// Declaring the chain empties it, and the whole table changes at once.
	if err := n.run(rules.String(), "iptables-restore", "-w", "5", "--noflush"); err != nil {
		return err
	}
	if !hooked {
		if err := n.run("", "iptables", "-w", "5", "-t", "nat", "-I", "OUTPUT", "-j", n.chain); err != nil {
			return err
		}
	}
	n.applied = rules.String()
	return nil
}

func (n *nat) remove() {
	if n.applied == "" && n.run("", "iptables", "-w", "5", "-t", "nat", "-L", n.chain, "-n") != nil {
		return
	}
	for i := 0; i < 20 && n.run("", "iptables", "-w", "5", "-t", "nat", "-D", "OUTPUT", "-j", n.chain) == nil; i++ {
	}
	n.run("", "iptables", "-w", "5", "-t", "nat", "-F", n.chain)
	n.run("", "iptables", "-w", "5", "-t", "nat", "-X", n.chain)
	n.applied = ""
}
