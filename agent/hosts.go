package main

import (
	"os"
	"strings"
)

// Same markers as the Windows hosts block.
const (
	startMarker = "# >>> Severino managed block (do not edit)"
	endMarker   = "# <<< Severino"
)

// withBlock puts the block first, since WSL may copy the Windows lines of the same names
// (127.0.0.1, which is the distro itself here) and the first line wins. Every other line stays
// byte for byte; no lines, no block.
func withBlock(text string, lines []nameLine) string {
	var block strings.Builder
	if len(lines) > 0 {
		block.WriteString(startMarker + "\n")
		for _, line := range lines {
			block.WriteString(line.Address + "  " + line.Name + "\n")
		}
		block.WriteString(endMarker + "\n")
	}
	inside := false
	for _, line := range strings.SplitAfter(text, "\n") {
		trimmed := strings.TrimLeft(line, " \t")
		if strings.HasPrefix(trimmed, "# >>> Severino") {
			inside = true
			continue
		}
		if inside {
			inside = !strings.HasPrefix(trimmed, "# <<< Severino")
			continue
		}
		block.WriteString(line)
	}
	return block.String()
}

// writeHosts rewrites the file in place, same inode, as WSL may have it bind-mounted. Only when
// something changes.
func writeHosts(path string, lines []nameLine) error {
	current, err := os.ReadFile(path)
	if err != nil {
		return err
	}
	updated := withBlock(string(current), lines)
	if updated == string(current) {
		return nil
	}
	return os.WriteFile(path, []byte(updated), 0o644)
}
