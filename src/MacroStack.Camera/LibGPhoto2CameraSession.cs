using System.Runtime.InteropServices;
using MacroStack.Camera.Interop;
using MacroStack.Camera.Models;

namespace MacroStack.Camera;

/// <summary>
/// Persistent single-session libgphoto2 camera driver.
/// Keeping one USB session open preserves Canon Live View (eosviewfinder) across
/// manualfocusdrive steps and eliminates per-command USB re-enumeration overhead.
/// </summary>
public sealed class LibGPhoto2CameraSession : ICameraSession
{
    private readonly SemaphoreSlim _usbLock = new(1, 1);
    private nint _context;
    private nint _camera;
    private bool _disposed;

    public bool IsConnected { get; private set; }
    public string Model { get; private set; } = string.Empty;
    public string Port { get; private set; } = string.Empty;

    /// <summary>
    /// Enumerates all cameras currently visible over USB via libgphoto2.
    /// </summary>
    public static Task<IReadOnlyList<DetectedCamera>> DetectCamerasAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<DetectedCamera>>(() =>
        {
            nint context = LibGPhoto2Native.gp_context_new();
            nint list = nint.Zero;
            try
            {
                LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_list_new(out list), "gp_list_new");
                LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_autodetect(list, context), "gp_camera_autodetect");

                int count = LibGPhoto2Native.gp_list_count(list);
                LibGPhoto2Native.ThrowIfError(count, "gp_list_count");

                var cameras = new List<DetectedCamera>(count);
                for (int i = 0; i < count; i++)
                {
                    LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_list_get_name(list, i, out nint namePtr), "gp_list_get_name");
                    LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_list_get_value(list, i, out nint portPtr), "gp_list_get_value");

                    string model = Marshal.PtrToStringUTF8(namePtr) ?? "Unknown";
                    string port = Marshal.PtrToStringUTF8(portPtr) ?? string.Empty;
                    cameras.Add(new DetectedCamera(model, port));
                }

                return cameras;
            }
            finally
            {
                if (list != nint.Zero)
                {
                    LibGPhoto2Native.gp_list_free(list);
                }
                if (context != nint.Zero)
                {
                    LibGPhoto2Native.gp_context_unref(context);
                }
            }
        }, cancellationToken);
    }

    public async Task ConnectAsync(string? port = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsConnected)
            {
                return;
            }

            var detected = await DetectCamerasAsync(cancellationToken).ConfigureAwait(false);
            if (detected.Count == 0)
            {
                throw new GPhoto2Exception("No USB camera detected. Check cable, power, and ensure gvfs-gphoto2 is disabled.");
            }

            DetectedCamera target = port is null
                ? detected[0]
                : detected.FirstOrDefault(c => string.Equals(c.Port, port, StringComparison.OrdinalIgnoreCase))
                  ?? throw new GPhoto2Exception($"Requested camera port '{port}' was not found.");

            _context = LibGPhoto2Native.gp_context_new();
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_new(out _camera), "gp_camera_new");

            if (!string.IsNullOrWhiteSpace(target.Port))
            {
                AssignPortInfo(_camera, target.Port);
            }

            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_init(_camera, _context), "gp_camera_init");

            Model = target.Model;
            Port = target.Port;
            IsConnected = true;
        }
        catch
        {
            CleanupNativeHandles();
            throw;
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task<CameraWidgetInfo?> GetWidgetAsync(string widgetName, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int res = LibGPhoto2Native.gp_camera_get_single_config(_camera, widgetName, out nint widget, _context);
            if (res == LibGPhoto2Native.GpOk && widget != nint.Zero)
            {
                try
                {
                    return ReadWidgetInfo(widget);
                }
                finally
                {
                    LibGPhoto2Native.gp_widget_free(widget);
                }
            }

            // Fallback to full tree lookup
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_get_config(_camera, out nint root, _context), "gp_camera_get_config");
            try
            {
                int childRes = LibGPhoto2Native.gp_widget_get_child_by_name(root, widgetName, out nint child);
                if (childRes < LibGPhoto2Native.GpOk || child == nint.Zero)
                {
                    return null;
                }

                return ReadWidgetInfo(child);
            }
            finally
            {
                LibGPhoto2Native.gp_widget_free(root);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task<IReadOnlyList<CameraWidgetInfo>> ListAllWidgetsAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_get_config(_camera, out nint root, _context), "gp_camera_get_config");
            try
            {
                var results = new List<CameraWidgetInfo>();
                CollectWidgetsRecursive(root, results);
                return results;
            }
            finally
            {
                LibGPhoto2Native.gp_widget_free(root);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task SetWidgetValueAsync(string widgetName, string value, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int res = LibGPhoto2Native.gp_camera_get_single_config(_camera, widgetName, out nint widget, _context);
            if (res == LibGPhoto2Native.GpOk && widget != nint.Zero)
            {
                try
                {
                    SetWidgetTypedValue(widget, value);
                    LibGPhoto2Native.ThrowIfError(
                        LibGPhoto2Native.gp_camera_set_single_config(_camera, widgetName, widget, _context),
                        $"gp_camera_set_single_config({widgetName}={value})");
                    return;
                }
                finally
                {
                    LibGPhoto2Native.gp_widget_free(widget);
                }
            }

            // Fallback: full tree
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_get_config(_camera, out nint root, _context), "gp_camera_get_config");
            try
            {
                LibGPhoto2Native.ThrowIfError(
                    LibGPhoto2Native.gp_widget_get_child_by_name(root, widgetName, out nint child),
                    $"gp_widget_get_child_by_name({widgetName})");

                SetWidgetTypedValue(child, value);
                LibGPhoto2Native.ThrowIfError(
                    LibGPhoto2Native.gp_camera_set_config(_camera, root, _context),
                    $"gp_camera_set_config({widgetName}={value})");
            }
            finally
            {
                LibGPhoto2Native.gp_widget_free(root);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public Task SetWidgetToggleAsync(string widgetName, bool enabled, CancellationToken cancellationToken = default)
    {
        return SetWidgetValueAsync(widgetName, enabled ? "1" : "0", cancellationToken);
    }

    public async Task<byte[]> CaptureLiveViewPreviewAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_file_new(out nint file), "gp_file_new");
            try
            {
                LibGPhoto2Native.ThrowIfError(
                    LibGPhoto2Native.gp_camera_capture_preview(_camera, file, _context),
                    "gp_camera_capture_preview");

                return ReadCameraFileBytes(file);
            }
            finally
            {
                LibGPhoto2Native.gp_file_unref(file);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task<IReadOnlyList<CameraFilePathInfo>> TriggerCaptureAndWaitAsync(
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Drain any stale queued events before triggering a new frame
            DrainPendingEvents();

            // Canon EOS: gp_camera_trigger_capture collides with the Live View bulk
            // stream and returns GP_ERROR_IO_IN_PROGRESS (-110). The eosremoterelease
            // widget is the Canon-native release path and plays nicely with Live View.
            if (!TryTriggerEosRemoteRelease())
            {
                LibGPhoto2Native.ThrowIfError(
                    LibGPhoto2Native.gp_camera_trigger_capture(_camera, _context),
                    "gp_camera_trigger_capture");
            }

            var files = new List<CameraFilePathInfo>();
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            bool captureComplete = false;

            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int remainingMs = (int)Math.Max(50, Math.Min(500, (deadline - DateTime.UtcNow).TotalMilliseconds));
                int waitRes = LibGPhoto2Native.gp_camera_wait_for_event(
                    _camera,
                    remainingMs,
                    out int eventType,
                    out nint eventData,
                    _context);

                if (waitRes == LibGPhoto2Native.GpErrorTimeout)
                {
                    if (captureComplete && files.Count > 0)
                    {
                        break;
                    }
                    continue;
                }

                LibGPhoto2Native.ThrowIfError(waitRes, "gp_camera_wait_for_event");

                try
                {
                    if (eventType == LibGPhoto2Native.GpEventFileAdded && eventData != nint.Zero)
                    {
                        files.Add(ReadCameraFilePath(eventData));
                    }
                    else if (eventType == LibGPhoto2Native.GpEventCaptureComplete)
                    {
                        captureComplete = true;
                        // Give Canon RAW+JPEG a brief 600ms drain window in case the second file event follows CaptureComplete
                        if (files.Count > 0)
                        {
                            var drainDeadline = DateTime.UtcNow.AddMilliseconds(600);
                            if (drainDeadline < deadline)
                            {
                                deadline = drainDeadline;
                            }
                        }
                    }
                }
                finally
                {
                    if (eventData != nint.Zero &&
                        (eventType == LibGPhoto2Native.GpEventFileAdded || eventType == LibGPhoto2Native.GpEventFolderAdded))
                    {
                        LibGPhoto2Native.free(eventData);
                    }
                }
            }

            if (files.Count == 0)
            {
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for camera capture file events.");
            }

            return files;
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task DownloadFileAsync(CameraFilePathInfo remoteFile, string destinationPath, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);

        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_file_new(out nint file), "gp_file_new");
            try
            {
                LibGPhoto2Native.ThrowIfError(
                    LibGPhoto2Native.gp_camera_file_get(
                        _camera,
                        remoteFile.Folder,
                        remoteFile.FileName,
                        LibGPhoto2Native.GpFileTypeNormal,
                        file,
                        _context),
                    $"gp_camera_file_get({remoteFile.FullCardPath})");

                byte[] bytes = ReadCameraFileBytes(file);
                await File.WriteAllBytesAsync(destinationPath, bytes, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                LibGPhoto2Native.gp_file_unref(file);
            }
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async Task DeleteFileAsync(CameraFilePathInfo remoteFile, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        await _usbLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LibGPhoto2Native.ThrowIfError(
                LibGPhoto2Native.gp_camera_file_delete(_camera, remoteFile.Folder, remoteFile.FileName, _context),
                $"gp_camera_file_delete({remoteFile.FullCardPath})");
        }
        finally
        {
            _usbLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _usbLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            CleanupNativeHandles();
        }
        finally
        {
            _usbLock.Release();
            _usbLock.Dispose();
        }
    }

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsConnected || _camera == nint.Zero)
        {
            throw new InvalidOperationException("Camera session is not connected. Call ConnectAsync first.");
        }
    }

    private void CleanupNativeHandles()
    {
        IsConnected = false;
        if (_camera != nint.Zero)
        {
            if (_context != nint.Zero)
            {
                LibGPhoto2Native.gp_camera_exit(_camera, _context);
            }
            LibGPhoto2Native.gp_camera_unref(_camera);
            _camera = nint.Zero;
        }

        if (_context != nint.Zero)
        {
            LibGPhoto2Native.gp_context_unref(_context);
            _context = nint.Zero;
        }
    }

    private static void AssignPortInfo(nint camera, string portPath)
    {
        nint portList = nint.Zero;
        try
        {
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_port_info_list_new(out portList), "gp_port_info_list_new");
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_port_info_list_load(portList), "gp_port_info_list_load");

            int idx = LibGPhoto2Native.gp_port_info_list_lookup_path(portList, portPath);
            LibGPhoto2Native.ThrowIfError(idx, $"gp_port_info_list_lookup_path({portPath})");

            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_port_info_list_get_info(portList, idx, out nint info), "gp_port_info_list_get_info");
            LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_camera_set_port_info(camera, info), "gp_camera_set_port_info");
        }
        finally
        {
            if (portList != nint.Zero)
            {
                LibGPhoto2Native.gp_port_info_list_free(portList);
            }
        }
    }

    private bool TryTriggerEosRemoteRelease()
    {
        int res = LibGPhoto2Native.gp_camera_get_single_config(_camera, "eosremoterelease", out nint widget, _context);
        if (res != LibGPhoto2Native.GpOk || widget == nint.Zero)
        {
            return false;
        }

        try
        {
            int count = LibGPhoto2Native.gp_widget_count_choices(widget);
            string? immediate = null;
            string? pressFull = null;
            string? releaseFull = null;
            string? none = null;

            for (int i = 0; i < count; i++)
            {
                if (LibGPhoto2Native.gp_widget_get_choice(widget, i, out nint cp) != LibGPhoto2Native.GpOk || cp == nint.Zero)
                {
                    continue;
                }
                string? c = Marshal.PtrToStringUTF8(cp);
                if (string.IsNullOrEmpty(c)) continue;

                if (immediate is null && c.Equals("Immediate", StringComparison.OrdinalIgnoreCase)) immediate = c;
                else if (pressFull is null && c.Contains("Press Full", StringComparison.OrdinalIgnoreCase)) pressFull = c;
                else if (releaseFull is null && c.Contains("Release Full", StringComparison.OrdinalIgnoreCase)) releaseFull = c;
                else if (none is null && c.Equals("None", StringComparison.OrdinalIgnoreCase)) none = c;
            }

            if (immediate is not null)
            {
                SetWidgetTypedValue(widget, immediate);
                int setRes = LibGPhoto2Native.gp_camera_set_single_config(_camera, "eosremoterelease", widget, _context);
                if (setRes < LibGPhoto2Native.GpOk) return false;

                ResetEosRemoteRelease(none);
                return true;
            }

            if (pressFull is not null && releaseFull is not null)
            {
                SetWidgetTypedValue(widget, pressFull);
                int pressRes = LibGPhoto2Native.gp_camera_set_single_config(_camera, "eosremoterelease", widget, _context);
                if (pressRes < LibGPhoto2Native.GpOk) return false;

                LibGPhoto2Native.gp_widget_free(widget);
                widget = nint.Zero;
                int r2 = LibGPhoto2Native.gp_camera_get_single_config(_camera, "eosremoterelease", out widget, _context);
                if (r2 != LibGPhoto2Native.GpOk || widget == nint.Zero) return false;

                SetWidgetTypedValue(widget, releaseFull);
                int relRes = LibGPhoto2Native.gp_camera_set_single_config(_camera, "eosremoterelease", widget, _context);
                if (relRes < LibGPhoto2Native.GpOk) return false;

                ResetEosRemoteRelease(none);
                return true;
            }

            return false;
        }
        finally
        {
            if (widget != nint.Zero)
            {
                LibGPhoto2Native.gp_widget_free(widget);
            }
        }
    }

    // Canon latches the eosremoterelease state after a fire; without parking it back
    // to "None" the next release is a silent no-op, so we never get a FILE_ADDED event.
    private void ResetEosRemoteRelease(string? noneChoice)
    {
        if (noneChoice is null) return;

        int r = LibGPhoto2Native.gp_camera_get_single_config(_camera, "eosremoterelease", out nint w, _context);
        if (r != LibGPhoto2Native.GpOk || w == nint.Zero) return;
        try
        {
            SetWidgetTypedValue(w, noneChoice);
            LibGPhoto2Native.gp_camera_set_single_config(_camera, "eosremoterelease", w, _context);
        }
        finally
        {
            LibGPhoto2Native.gp_widget_free(w);
        }
    }

    private void DrainPendingEvents()
    {
        for (int i = 0; i < 16; i++)
        {
            int res = LibGPhoto2Native.gp_camera_wait_for_event(_camera, 10, out int eventType, out nint eventData, _context);
            if (eventData != nint.Zero &&
                (eventType == LibGPhoto2Native.GpEventFileAdded || eventType == LibGPhoto2Native.GpEventFolderAdded))
            {
                LibGPhoto2Native.free(eventData);
            }

            if (res < LibGPhoto2Native.GpOk || eventType == LibGPhoto2Native.GpEventTimeout)
            {
                break;
            }
        }
    }

    private static byte[] ReadCameraFileBytes(nint file)
    {
        LibGPhoto2Native.ThrowIfError(
            LibGPhoto2Native.gp_file_get_data_and_size(file, out nint dataPtr, out nuint size),
            "gp_file_get_data_and_size");

        if (size == 0 || dataPtr == nint.Zero)
        {
            return [];
        }

        int len = checked((int)size);
        byte[] buffer = new byte[len];
        Marshal.Copy(dataPtr, buffer, 0, len);
        return buffer;
    }

    private static CameraFilePathInfo ReadCameraFilePath(nint eventData)
    {
        // struct CameraFilePath { char name[128]; char folder[1024]; }
        string name = Marshal.PtrToStringUTF8(eventData) ?? string.Empty;
        string folder = Marshal.PtrToStringUTF8(eventData + 128) ?? string.Empty;
        return new CameraFilePathInfo(folder, name);
    }

    private static void CollectWidgetsRecursive(nint widget, List<CameraWidgetInfo> output)
    {
        LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_widget_get_type(widget, out int rawType), "gp_widget_get_type");
        var widgetType = (CameraWidgetType)rawType;

        if (widgetType is not CameraWidgetType.Window and not CameraWidgetType.Section)
        {
            output.Add(ReadWidgetInfo(widget));
            return;
        }

        int childCount = LibGPhoto2Native.gp_widget_count_children(widget);
        for (int i = 0; i < childCount; i++)
        {
            if (LibGPhoto2Native.gp_widget_get_child(widget, i, out nint child) == LibGPhoto2Native.GpOk && child != nint.Zero)
            {
                CollectWidgetsRecursive(child, output);
            }
        }
    }

    private static CameraWidgetInfo ReadWidgetInfo(nint widget)
    {
        LibGPhoto2Native.gp_widget_get_name(widget, out nint namePtr);
        LibGPhoto2Native.gp_widget_get_label(widget, out nint labelPtr);
        LibGPhoto2Native.gp_widget_get_type(widget, out int rawType);

        string name = Marshal.PtrToStringUTF8(namePtr) ?? string.Empty;
        string label = Marshal.PtrToStringUTF8(labelPtr) ?? string.Empty;
        var type = (CameraWidgetType)rawType;

        string? strVal = null;
        int? intVal = null;
        float? floatVal = null;

        switch (type)
        {
            case CameraWidgetType.Text:
            case CameraWidgetType.Radio:
            case CameraWidgetType.Menu:
                if (LibGPhoto2Native.gp_widget_get_value(widget, out nint strPtr) == LibGPhoto2Native.GpOk && strPtr != nint.Zero)
                {
                    strVal = Marshal.PtrToStringUTF8(strPtr);
                }
                break;
            case CameraWidgetType.Toggle:
            case CameraWidgetType.Date:
                if (LibGPhoto2Native.gp_widget_get_value_int(widget, out int iv) == LibGPhoto2Native.GpOk)
                {
                    intVal = iv;
                    strVal = iv.ToString();
                }
                break;
            case CameraWidgetType.Range:
                if (LibGPhoto2Native.gp_widget_get_value_float(widget, out float fv) == LibGPhoto2Native.GpOk)
                {
                    floatVal = fv;
                    strVal = fv.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                break;
        }

        var choices = new List<string>();
        if (type is CameraWidgetType.Radio or CameraWidgetType.Menu)
        {
            int count = LibGPhoto2Native.gp_widget_count_choices(widget);
            for (int i = 0; i < count; i++)
            {
                if (LibGPhoto2Native.gp_widget_get_choice(widget, i, out nint choicePtr) == LibGPhoto2Native.GpOk && choicePtr != nint.Zero)
                {
                    string? choice = Marshal.PtrToStringUTF8(choicePtr);
                    if (!string.IsNullOrEmpty(choice))
                    {
                        choices.Add(choice);
                    }
                }
            }
        }

        return new CameraWidgetInfo(name, label, type, strVal, intVal, floatVal, choices);
    }

    private static void SetWidgetTypedValue(nint widget, string value)
    {
        LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_widget_get_type(widget, out int rawType), "gp_widget_get_type");
        var type = (CameraWidgetType)rawType;

        switch (type)
        {
            case CameraWidgetType.Toggle:
            case CameraWidgetType.Date:
                int intVal = value is "1" or "true" or "True" or "on" ? 1 : int.Parse(value);
                LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_widget_set_value_int(widget, ref intVal), "gp_widget_set_value_int");
                break;
            case CameraWidgetType.Range:
                float floatVal = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_widget_set_value_float(widget, ref floatVal), "gp_widget_set_value_float");
                break;
            default:
                LibGPhoto2Native.ThrowIfError(LibGPhoto2Native.gp_widget_set_value(widget, value), "gp_widget_set_value");
                break;
        }
    }
}
