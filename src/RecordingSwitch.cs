namespace CsHighlights;

internal sealed class RecordingSwitch(string home, Action<string> log)
{
    public bool Enabled { get; private set; } = !File.Exists(Path.Combine(home, "recording.disabled"));
    private bool temporary;

    // Even on a read-only disk a stop request must stop the running capture.
    public bool Change(bool enable)
    {
        if (enable == Enabled) return false;
        string file = Path.Combine(home, "recording.disabled");
        try
        {
            if (enable) File.Delete(file);
            else File.WriteAllText(file, "off");
            temporary = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log("Could not persist recording switch: " + e.Message);
            if (enable) return false;
            temporary = true;
        }
        Enabled = enable;
        log(enable ? "Recording enabled" : "Recording disabled");
        return true;
    }

    public NotchState Status(bool fresh, MatchRecording? active)
    {
        if (!Enabled) return temporary ? NotchState.OffOnce : NotchState.Off;
        if (!fresh) return NotchState.Waiting;
        return active?.Status ?? NotchState.Ready;
    }
}
