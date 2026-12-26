using System.Text.Json;

namespace CsHighlights;

// Call SetEnabled, Accept and Tick serially. Times use the same monotonic clock.
public sealed class MatchTracker
{
    public event Action<string>? Started;
    public event Action<int, double[]>? Qualified;
    public event Action? Ended;

    private const double FinalKillGrace = 1.5;
    private string? _map;
    private string? _account;
    private double _lastSeen;
    private double _menuSince = double.PositiveInfinity;
    private int _round;
    private int _roundKills;
    private int? _matchKills;
    private readonly List<double> _times = [];
    private double _publishAt = double.PositiveInfinity;
    private bool _published;
    private bool _enabled = true;
    private bool _missingRoundBaseline;

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (enabled) return;

        // Hand off a qualifying round before the caller releases the replay buffer.
        // Keep the counters and the published flag across toggles in this round.
        Publish();
        _times.Clear();
    }

    public void Tick(double now, bool gameRunning)
    {
        if (_map is null) return;
        if (!gameRunning || now - _lastSeen >= 40 || now - _menuSince >= 10)
            EndMatch();
        else if (now >= _publishAt)
            Publish();
    }

    public void Accept(JsonElement root, double now)
    {
        var provider = Field(root, "provider");
        var account = Text(provider, "steamid");
        if (Number(provider, "appid") != 730 || string.IsNullOrWhiteSpace(account) || account == "0")
            return;

        var map = Field(root, "map");
        var name = Text(map, "name");
        var phase = Text(map, "phase");
        var player = Field(root, "player");
        var mode = Text(map, "mode");
        var roundPhase = Text(Field(root, "round"), "phase");
        bool self = Text(player, "steamid") == account;
        bool inMenu = Text(player, "activity") == "menu";
        bool excluded = phase == "warmup" || mode is "deathmatch" or "gungameprogressive"
            or "gungametrbomb" or "survival" or "training" or "retakes";

        Tick(now, true);
        if (_map != null && (excluded || account != _account || (!string.IsNullOrEmpty(name) && name != _map)))
            EndMatch();
        if (excluded) return;

        // On the final update the scoreboard may already say freezetime or omit the map name.
        bool final = phase == "gameover";
        if (!final && (inMenu || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(phase)))
        {
            if (_map != null) _menuSince = Math.Min(_menuSince, now);
            return;
        }
        _menuSince = double.PositiveInfinity;
        _lastSeen = now;

        // map.round counts completed rounds. It can advance in the packet containing
        // the last kill, before the next freeze time has actually begun.
        bool closing = final || phase == "intermission" || roundPhase == "over";
        int? completed = Number(map, "round");
        int current = completed is >= 0 and < 1000
            ? closing ? Math.Max(_round, completed.Value) : completed.Value + 1
            : _round;
        if (_map != null && phase == "live" && !closing && current < _round)
            EndMatch();

        bool starting = _map == null;
        if (starting)
        {
            if (!self || phase != "live" || closing || current <= 0 || string.IsNullOrWhiteSpace(name)
                || Text(player, "team") is not ("T" or "CT"))
                return;
            _map = name;
            _account = account;
            Started?.Invoke(name);
        }

        if (phase == "live" || closing)
        {
            if (_round != current) BeginRound(current);
            var state = Field(player, "state");
            if (self && (closing || roundPhase != "freezetime"))
                ObserveKills(Number(state, "round_kills"), Number(Field(player, "match_stats"), "kills"), now, starting);
            else if (self)
                _matchKills = Number(Field(player, "match_stats"), "kills") ?? _matchKills;

            // A trade or a delayed grenade kill can arrive after the death update.
            if (closing || (!self && !string.IsNullOrEmpty(Text(player, "steamid"))) || Number(state, "health") == 0)
                _publishAt = Math.Min(_publishAt, now + FinalKillGrace);
        }
        if (final) EndMatch();
    }

    private void ObserveKills(int? count, int? total, double now, bool starting)
    {
        // Prefer the round counter. Scoreboard deltas are only meaningful between
        // two snapshots of us in this round, never across a spectated teammate.
        if (!_enabled && count is null && (total is null || _matchKills is null))
        {
            _missingRoundBaseline = true;
            _matchKills = total;
            return;
        }
        int delta = total is >= 0 && _matchKills is >= 0 ? total.Value - _matchKills.Value : 0;
        if (total is >= 0 && total > (_matchKills ?? -1)) _matchKills = total;
        // Discard a stale scoreboard baseline if only the round counter advanced.
        if (!_enabled && total is null && count > _roundKills) _matchKills = null;
        if (_missingRoundBaseline && count is >= 0 and <= 32)
        {
            // If the paused snapshot lacked a usable counter, only a fresh
            // scoreboard delta can distinguish new kills from older ones.
            _roundKills = Math.Max(_roundKills, count.Value - Math.Clamp(delta, 0, 32));
            _missingRoundBaseline = false;
        }
        int next = count ?? (delta is > 0 and <= 32 ? _roundKills + delta : _roundKills);
        if (next <= _roundKills || next > 32) return;
        if (_enabled && !_published && !starting)
            for (int i = _roundKills; i < next; i++) _times.Add(now);
        _roundKills = next;
    }

    private void Publish()
    {
        if (_published || _times.Count < 3) return;
        _published = true;
        Qualified?.Invoke(_round, _times.ToArray());
    }

    private void BeginRound(int round)
    {
        Publish();
        _times.Clear();
        _round = round;
        _roundKills = 0;
        _matchKills = null;
        _missingRoundBaseline = false;
        _publishAt = double.PositiveInfinity;
        _published = false;
    }

    private void EndMatch()
    {
        BeginRound(0);
        _map = _account = null;
        _menuSince = double.PositiveInfinity;
        Ended?.Invoke();
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? Number(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : null;
    }
}
