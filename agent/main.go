// The Severino agent: runs as root inside a WSL distro, only while Severino is open on Windows.
//
// It listens for the addresses Severino gives out (127.77.x.y) and carries every connection, byte
// for byte, over its own stdin and stdout, which wsl.exe ties to Severino. It knows nothing about
// routes, HTTPS or rules: Windows decides where each connection goes. When stdin closes, because
// Severino left or was killed, it puts /etc/hosts and the nat table back and ends.
package main

import (
	"bufio"
	"fmt"
	"os"
	"os/signal"
	"syscall"
	"time"
)

// version is set by the build (-X main.version=…).
var version = "dev"

const (
	hostsPath = "/etc/hosts"
	lockPath  = "/run/severino-agent.lock"

	// checkEvery is how often a refused port is tried again and the hosts block and rules are
	// checked, since Docker or a firewall may rewrite the nat table.
	checkEvery = 15 * time.Second
)

func main() {
	if len(os.Args) == 2 && os.Args[1] == "version" {
		fmt.Println(version)
		return
	}
	if len(os.Args) != 3 || os.Args[1] != "run" {
		fmt.Fprintln(os.Stderr, "usage: severino-agent run <distro> (started by Severino on Windows)")
		os.Exit(2)
	}
	if err := run(os.Args[2]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func run(distro string) error {
	if os.Geteuid() != 0 {
		return fmt.Errorf("the agent needs root in the distro")
	}
	// The previous agent may still be cleaning up; its cleanup must not undo this one's setup.
	lock, err := acquireLock(lockPath, 5*time.Second)
	if err != nil {
		return err
	}
	defer lock.Close()

	// A closed stdout is the end of the tunnel, not a reason to die before cleaning up.
	signal.Ignore(syscall.SIGPIPE)
	stop := make(chan os.Signal, 1)
	signal.Notify(stop, syscall.SIGTERM, syscall.SIGINT, syscall.SIGHUP)

	front := newFront(newNat(distro, runCommand), hostsPath)
	defer front.close()

	t := newTunnel(os.Stdout, front.configure)
	front.accepted = t.accept
	front.report = func(s status) { t.sendJSON(frameStatus, s) }

	if _, err := os.Stdout.WriteString(magic); err != nil {
		return err
	}
	t.sendJSON(frameHello, hello{Protocol: protocol, Version: version})

	done := make(chan error, 1)
	go func() { done <- t.read(bufio.NewReaderSize(os.Stdin, 256*1024)) }()

	check := time.NewTicker(checkEvery)
	defer check.Stop()
	for {
		select {
		case err := <-done:
			return err
		case <-t.broken:
			return nil
		case <-stop:
			return nil
		case <-check.C:
			front.check()
		}
	}
}

func acquireLock(path string, wait time.Duration) (*os.File, error) {
	file, err := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return nil, err
	}
	deadline := time.Now().Add(wait)
	for {
		if err = tryLock(file); err == nil {
			return file, nil
		}
		if time.Now().After(deadline) {
			file.Close()
			return nil, fmt.Errorf("another Severino agent is running in this distro")
		}
		time.Sleep(50 * time.Millisecond)
	}
}
