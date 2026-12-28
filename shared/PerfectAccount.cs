using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.Shared;

// The only credential we access belongs to this app and this pinned CS2 player.
internal static class PerfectAccount
{
    private static string Folder => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "history"));
    private static string Target
    {
        get
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Folder, "options.json")));
            string hash = file.RootElement.GetProperty("playerHash").GetString() ?? "";
            if (!Regex.IsMatch(hash, @"\A[A-F0-9]{64}\z")) throw new InvalidDataException();
            return "CS2Highlights/PerfectWorld/" + hash;
        }
    }
    private const uint Generic = 1, LocalMachine = 2;
    private const int NotFound = 1168, MaxBytes = 2300;

    public static bool IsConnected => File.Exists(Path.Combine(Folder, "pw-sync.request")) && Read(false) != null;

    internal static string Parse(string address)
    {
        const string prefix = "https://partner.wmpvp.com/#/login?";
        if (address.Length > 8192 || !address.StartsWith(prefix, StringComparison.Ordinal) ||
            address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) throw new FormatException();
        string? value = null;
        bool state = false;
        foreach (string pair in address[prefix.Length..].Split('&'))
        {
            if (pair == "state=appAdmin" && !state) state = true;
            else if (pair.StartsWith("token=", StringComparison.Ordinal) && value == null)
                value = Uri.UnescapeDataString(pair[6..]);
            else throw new FormatException();
        }
        if (!state || value == null || !Regex.IsMatch(value, @"\A[A-Za-z0-9._~+/=-]{1,2300}\z"))
            throw new FormatException();
        return value;
    }

    public static void Connect(string address)
    {
        var bytes = Encoding.UTF8.GetBytes(Parse(address));
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            if (!File.Exists(Path.Combine(Folder, "pw-runtime", "python.exe")) ||
                !File.Exists(Path.Combine(Folder, "perfect_sync.py"))) throw new FileNotFoundException();
            var cred = new Credential
            {
                Type = Generic, TargetName = Target, UserName = "CS2Highlights", Persist = LocalMachine,
                Size = (uint)bytes.Length, Data = pinned.AddrOfPinnedObject()
            };
            if (!CredWriteW(ref cred, 0)) throw new IOException();
            try { RequestSync(); }
            catch { Disconnect(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); pinned.Free(); }
    }

    internal static string? Read(bool includeSecret)
    {
        if (!CredReadW(Target, Generic, 0, out var pointer))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new IOException();
        }
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(pointer);
            if (cred.Size is 0 or > MaxBytes || cred.Data == 0) throw new InvalidDataException();
            return includeSecret ? Marshal.PtrToStringUTF8(cred.Data, (int)cred.Size) : "";
        }
        finally { CredFree(pointer); }
    }

    public static void RequestSync()
    {
        if (Read(false) == null) throw new InvalidOperationException();
        string request = Guid.NewGuid().ToString("N");
        Write("pw-sync.request", request);
        Write("pw-sync.json", JsonSerializer.Serialize(new { state = "queued", request, updatedAt = DateTimeOffset.Now }));
    }

    public static void Disconnect()
    {
        if (!CredDeleteW(Target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound) throw new IOException();
        File.Delete(Path.Combine(Folder, "pw-sync.request"));
        Write("pw-sync.json", JsonSerializer.Serialize(new { state = "disconnected", updatedAt = DateTimeOffset.Now }));
    }

    private static void Write(string name, string content)
    {
        string path = Path.Combine(Folder, name), temp = path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temp, content); File.Move(temp, path, true); }
        finally { File.Delete(temp); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string? TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint Size;
        public nint Data;
        public uint Persist, AttributeCount;
        public nint Attributes;
        public string? Alias, UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string name, uint type, uint flags, out nint credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string name, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(nint buffer);
}
