//go:build !reference

// A single pass for the recorder catalog and the player's spatial statistics.
// Only the selected player's data are returned, never account IDs, names or chat.
package main

import (
	"encoding/json"
	"io"
	"os"
	"strconv"

	"github.com/akiver/cs-demo-analyzer/pkg/api"
)

func main() {
	// Read only after the Windows parent has applied its CPU and memory limits.
	raw, err := io.ReadAll(io.LimitReader(os.Stdin, 18))
	if err != nil || len(raw) != 17 || len(os.Args) != 2 {
		os.Exit(2)
	}
	account, err := strconv.ParseUint(string(raw), 10, 64)
	if err != nil || account == 0 {
		os.Exit(2)
	}
	api.HeatOwner = account
	match, err := api.AnalyzeDemo(os.Args[1], api.AnalyzeDemoOptions{})
	if err != nil || match == nil || string(match.Game) != "CS2" {
		os.Exit(3)
	}
	out := collect(match, account)
	f, err := os.OpenFile("spatial.json", os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		os.Exit(4)
	}
	if json.NewEncoder(f).Encode(out) != nil || f.Close() != nil {
		os.Exit(5)
	}
}
