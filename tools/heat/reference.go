//go:build reference

// Offline importer for public tournament demos only. The capture PC never
// executes this binary. Each account is explicitly listed by the pack builder.
package main

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"io"
	"os"
	"strconv"
	"strings"

	"github.com/akiver/cs-demo-analyzer/pkg/api"
	"github.com/akiver/cs-demo-analyzer/pkg/api/constants"
)

type selected struct {
	Key    string `json:"key"`
	Team   string `json:"team"`
	Replay result `json:"replay"`
}

func main() {
	if len(os.Args) != 2 {
		os.Exit(2)
	}
	var roster map[string][]string
	if json.NewDecoder(io.LimitReader(os.Stdin, 65536)).Decode(&roster) != nil || len(roster) == 0 || len(roster) > 256 {
		os.Exit(2)
	}
	for key, names := range roster {
		if data, err := hex.DecodeString(key); err != nil || len(data) != 32 || len(names) == 0 {
			os.Exit(2)
		}
	}
	// Match published account digests only once per attendee. The offline
	// manifest, generated layers and UI never need the original account IDs.
	known := map[uint64][]string{}
	api.HeatSelected = func(id uint64) bool {
		if id == 0 {
			return false
		}
		if names, ok := known[id]; ok {
			return len(names) > 0
		}
		sum := sha256.Sum256([]byte("cs2-heat-roster-v1:" + strconv.FormatUint(id, 10)))
		known[id] = roster[hex.EncodeToString(sum[:])]
		return len(known[id]) > 0
	}
	m, err := api.AnalyzeDemo(os.Args[1], api.AnalyzeDemoOptions{})
	// Several tournaments leave the SourceTV server name at its default.
	// For this curated set only, retry the common CS2 round parser used by
	// ESL. The builder independently verifies the roster, score and timeline.
	if err != nil && strings.Contains(err.Error(), "(UnknownSource)") {
		m, err = api.AnalyzeDemo(os.Args[1], api.AnalyzeDemoOptions{Source: constants.DemoSourceValve})
	}
	if err != nil || m == nil || string(m.Game) != "CS2" || m.TeamA == nil || m.TeamB == nil || len(m.Rounds) == 0 {
		if err != nil {
			_, _ = os.Stderr.WriteString(err.Error() + "\n")
		}
		os.Exit(3)
	}
	out := struct {
		Score   [2]int     `json:"score"`
		Roster  int        `json:"roster"`
		Players []selected `json:"players"`
	}{[2]int{m.TeamA.Score, m.TeamB.Score}, len(m.PlayersBySteamID), []selected{}}
	used := map[string]bool{}
	for id, names := range known {
		p := m.PlayersBySteamID[id]
		if p == nil || p.Team == nil {
			continue
		}
		for _, nick := range names {
			if strings.EqualFold(nick, strings.TrimSpace(p.Name)) {
				if used[names[0]] {
					os.Exit(4)
				}
				used[names[0]] = true
				out.Players = append(out.Players, selected{names[0], p.Team.Name, collect(m, id)})
				break
			}
		}
	}
	f, err := os.OpenFile("ref.json", os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil || json.NewEncoder(f).Encode(out) != nil || f.Close() != nil {
		os.Exit(5)
	}
}
