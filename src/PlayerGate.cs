using System.Text.Json;

namespace CsHighlights;

// Recording can finish because packets stopped. That alone must never open a player.
public sealed class PlayerGate
{
    // GSI sends a heartbeat every three seconds. Permit one missed heartbeat.
    private const double FreshSeconds = 7;
    private const double MenuSeconds = 9;
    private double _lastPacket = double.NegativeInfinity;
    private double? _menuSince;
    private string? _account;
    private bool _confirmed, _menu;

    public bool MayShow { get; private set; }
    public bool InMatch { get; private set; }
    public bool Fresh(double now) => now - _lastPacket < FreshSeconds;
    public bool InMenu(double now) => _menu && Fresh(now);

    public void Tick(double now, bool gameRunning)
    {
        if (!gameRunning)
        {
            _lastPacket = double.NegativeInfinity;
            _account = null;
            _menuSince = null;
            _confirmed = InMatch = _menu = false;
            MayShow = true;
            return;
        }

        if (!Fresh(now))
        {
            _menuSince = null;
            _confirmed = false;
        }
        MayShow = _confirmed;
    }

    public void Observe(JsonElement root, double now)
    {
        if (now < _lastPacket) return;
        Tick(now, true);
        MayShow = _confirmed = _menu = false;
        var provider = Field(root, "provider");
        var app = Field(provider, "appid");
        string? account = Text(provider, "steamid");
        if (app.ValueKind != JsonValueKind.Number || !app.TryGetInt32(out int id) || id != 730
            || string.IsNullOrWhiteSpace(account) || account == "0")
        {
            _menuSince = null;
            return;
        }

        if (_account != account) _menuSince = null;
        _account = account;
        _lastPacket = now;

        var map = Field(root, "map");
        var round = Field(root, "round");
        var player = Field(root, "player");
        bool gameOver = Text(map, "phase") == "gameover";
        bool onMap = !Empty(map) || !Empty(round);
        _menu = Text(player, "activity") == "menu";
        // ESC can set player.activity to menu while the current map is still active.
        if (!onMap && _menu)
            _menuSince ??= now;
        else
            _menuSince = null;

        // Only another real menu packet can confirm a sustained return to the lobby.
        MayShow = _confirmed = gameOver || now - _menuSince >= MenuSeconds;
        if (MayShow) InMatch = false;
        else if (onMap) InMatch = true;
    }

    private static bool Empty(JsonElement value) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        || (value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any());

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
