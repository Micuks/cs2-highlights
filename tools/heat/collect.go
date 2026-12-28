package main

import (
	"math"

	"github.com/akiver/cs-demo-analyzer/pkg/api"
)

// Both import paths use the same origin, target, side and death definitions.
type kill struct {
	Round int  `json:"round"`
	Tick  int  `json:"tick"`
	Valid bool `json:"valid"`
}
type result struct {
	Id     string `json:"id"`
	Source string `json:"source"`
	Map    string `json:"map"`
	Rate   int    `json:"rate"`
	End    int    `json:"end"`
	Found  bool   `json:"found"`
	Kills  []kill `json:"kills"`
	// Round rows contain number, movement start and round end. Event rows
	// are round, tick, side, kind, x, y, z. Samples are the same without kind.
	Rounds  [][3]int `json:"rounds"`
	Events  [][7]int `json:"events"`
	Samples [][6]int `json:"samples"`
}

func coordinate(x, y, z float64) (int, int, int, bool) {
	if math.Abs(x) > 65536 || math.Abs(y) > 65536 || math.Abs(z) > 65536 ||
		math.IsNaN(x+y+z) || (x == 0 && y == 0 && z == 0) {
		return 0, 0, 0, false
	}
	return int(math.Round(x)), int(math.Round(y)), int(math.Floor(z)), true
}
func collect(m *api.Match, owner uint64) result {
	out := result{Id: m.Checksum, Source: string(m.Source), Map: m.MapName, Rate: int(math.Round(m.TickRate)), End: m.TickCount,
		Found: m.PlayersBySteamID[owner] != nil, Kills: []kill{}, Rounds: [][3]int{}, Events: [][7]int{}, Samples: [][6]int{}}
	if !out.Found {
		return out
	}
	for _, r := range m.Rounds {
		out.Rounds = append(out.Rounds, [3]int{r.Number, r.FreezeTimeEndTick, r.EndTick})
	}
	for _, k := range m.Kills {
		a, b := int(k.KillerSide), int(k.VictimSide)
		add := func(kind, side int, x, y, z float64) {
			if u, v, w, ok := coordinate(x, y, z); ok {
				out.Events = append(out.Events, [7]int{k.RoundNumber, k.Tick, side, kind, u, v, w})
			}
		}
		if k.KillerSteamID64 == owner {
			valid := (a == 2 && b == 3 || a == 3 && b == 2) && k.VictimSteamID64 != owner && !k.IsKillerControllingBot
			out.Kills = append(out.Kills, kill{k.RoundNumber, k.Tick, valid})
			if valid {
				add(0, a, k.KillerX, k.KillerY, k.KillerZ)
				add(3, a, k.VictimX, k.VictimY, k.VictimZ)
			}
		}
		if k.VictimSteamID64 == owner && !k.IsVictimControllingBot && (b == 2 || b == 3) {
			add(1, b, k.VictimX, k.VictimY, k.VictimZ)
		}
	}
	for _, p := range m.PlayerPositionSamples {
		if p.SteamID64 != owner {
			continue
		}
		if x, y, z, ok := coordinate(p.X, p.Y, p.Z); ok {
			out.Samples = append(out.Samples, [6]int{p.RoundNumber, p.Tick, int(p.Side), x, y, z})
		}
	}
	return out
}
