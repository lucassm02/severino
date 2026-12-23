//go:build !linux

package main

import "os"

// Only so the tests also run on the Windows machines that build the agent.
func tryLock(*os.File) error { return nil }
