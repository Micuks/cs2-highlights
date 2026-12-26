namespace CsHighlights;

// Wire values exchanged only between the recorder and its own child process.
internal enum NotchState { Waiting, Ready, Starting, Recording, Unavailable, Off, OffOnce, Disconnected }
