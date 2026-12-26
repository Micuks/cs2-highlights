using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace CsHighlights.Player;

// Call from the owning form's Share button. Returning only acknowledges the sheet request.
// The user chooses the target and confirms sending through Windows.
internal sealed class WindowsShare : IDisposable
{
    [ComImport, Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataTransferManagerInterop
    {
        nint GetForWindow(nint hwnd, [In] ref Guid iid);
        void ShowShareUIForWindow(nint hwnd);
    }

    private DataTransferManager? _manager;
    private DataPackage? _pending;
    private bool _opening, _disposed;

    // Probe only the desktop integration. No package, file or UI is sent to Windows Share.
    internal static void CheckInterop(nint hwnd)
    {
        if (!DataTransferManager.IsSupported()) throw new PlatformNotSupportedException();
        var interop = DataTransferManager.As<IDataTransferManagerInterop>();
        Guid iid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
        nint ptr = interop.GetForWindow(hwnd, ref iid);
        if (ptr == 0) throw new PlatformNotSupportedException();
        Marshal.Release(ptr);
    }

    public async Task ShowAsync(nint hwnd, string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_opening) return;
        if (hwnd == 0 || !DataTransferManager.IsSupported())
            throw new PlatformNotSupportedException("Windows 分享面板不可用。");
        if (!string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new FileNotFoundException("找不到要分享的 MP4 视频。", path);

        _opening = true;
        try
        {
            Detach();
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            if (_disposed) return;
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.Properties.Title = file.Name;
            package.SetStorageItems([file], readOnly: true);

            var interop = DataTransferManager.As<IDataTransferManagerInterop>();
            Guid iid = new("A5CAEE9B-8708-49D1-8D36-67D25A8DA00C");
            nint ptr = interop.GetForWindow(hwnd, ref iid);
            if (ptr == 0) throw new PlatformNotSupportedException("无法打开 Windows 分享面板。");
            try { _manager = WinRT.MarshalInterface<DataTransferManager>.FromAbi(ptr); }
            finally { Marshal.Release(ptr); }

            _pending = package;
            _manager.DataRequested += OnDataRequested;
            interop.ShowShareUIForWindow(hwnd);
        }
        catch
        {
            Detach();
            throw;
        }
        finally { _opening = false; }
    }

    private void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        try
        {
            if (_pending != null) args.Request.Data = _pending;
        }
        catch (COMException)
        {
            args.Request.FailWithDisplayText("无法将视频添加到分享面板。");
        }
        finally { Detach(); }
    }

    private void Detach()
    {
        if (_manager != null) _manager.DataRequested -= OnDataRequested;
        _manager = null;
        _pending = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}
