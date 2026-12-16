using System.Reflection;
using System.Runtime.InteropServices;

namespace MacroStack.Camera.Interop;

/// <summary>
/// Direct P/Invoke bindings to libgphoto2 (Linux ARM64/x64) for persistent single-session
/// Canon EOS USB control (Live View, manualfocusdrive, capture, and event-driven download).
/// </summary>
internal static partial class LibGPhoto2Native
{
    private const string LibGPhoto2 = "libgphoto2";
    private const string LibGPhoto2Port = "libgphoto2_port";
    private const string LibC = "libc";

    public const int GpOk = 0;
    public const int GpErrorTimeout = -10;

    public const int GpCaptureImage = 0;
    public const int GpFileTypeNormal = 1;

    public const int GpEventUnknown = 0;
    public const int GpEventTimeout = 1;
    public const int GpEventFileAdded = 2;
    public const int GpEventFolderAdded = 3;
    public const int GpEventCaptureComplete = 4;

    static LibGPhoto2Native()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibGPhoto2Native).Assembly, ResolveNativeLibrary);
    }

    private static nint ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        string[] candidates = libraryName switch
        {
            LibGPhoto2 => ["libgphoto2.so.6", "libgphoto2.so", "libgphoto2"],
            LibGPhoto2Port => ["libgphoto2_port.so.12", "libgphoto2_port.so", "libgphoto2_port"],
            LibC => ["libc.so.6", "libc"],
            _ => [libraryName]
        };

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out nint handle))
            {
                return handle;
            }
        }

        return nint.Zero;
    }

    public static string GetErrorString(int errorCode)
    {
        try
        {
            nint ptr = gp_result_as_string(errorCode);
            return Marshal.PtrToStringUTF8(ptr) ?? $"Unknown error ({errorCode})";
        }
        catch (DllNotFoundException)
        {
            return $"libgphoto2 native library not found (code {errorCode})";
        }
    }

    public static void ThrowIfError(int result, string operation)
    {
        if (result < GpOk)
        {
            throw new GPhoto2Exception(operation, result);
        }
    }

    // --- Context ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint gp_context_new();

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern void gp_context_unref(nint context);

    // --- Camera Lifecycle & Auto-Detect ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_new(out nint camera);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_unref(nint camera);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_init(nint camera, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_exit(nint camera, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_autodetect(nint list, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_set_port_info(nint camera, nint info);

    // --- Port Info List ---
    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_port_info_list_new(out nint list);

    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_port_info_list_free(nint list);

    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_port_info_list_load(nint list);

    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_port_info_list_lookup_path(
        nint list,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_port_info_list_get_info(nint list, int n, out nint info);

    [DllImport(LibGPhoto2Port, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint gp_result_as_string(int result);

    // --- CameraList ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_list_new(out nint list);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_list_free(nint list);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_list_count(nint list);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_list_get_name(nint list, int index, out nint name);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_list_get_value(nint list, int index, out nint value);

    // --- Config Widgets ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_get_config(nint camera, out nint window, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_set_config(nint camera, nint window, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_get_single_config(
        nint camera,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out nint widget,
        nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_set_single_config(
        nint camera,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        nint widget,
        nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_free(nint widget);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_child_by_name(
        nint widget,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out nint child);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_type(nint widget, out int type);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_name(nint widget, out nint name);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_label(nint widget, out nint label);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_value(nint widget, out nint value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl, EntryPoint = "gp_widget_get_value")]
    public static extern int gp_widget_get_value_int(nint widget, out int value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl, EntryPoint = "gp_widget_get_value")]
    public static extern int gp_widget_get_value_float(nint widget, out float value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_set_value(
        nint widget,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl, EntryPoint = "gp_widget_set_value")]
    public static extern int gp_widget_set_value_int(nint widget, ref int value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl, EntryPoint = "gp_widget_set_value")]
    public static extern int gp_widget_set_value_float(nint widget, ref float value);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_count_choices(nint widget);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_choice(nint widget, int choiceNumber, out nint choice);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_count_children(nint widget);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_widget_get_child(nint widget, int childNumber, out nint child);

    // --- Capture, Live View, Files & Events ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_capture_preview(nint camera, nint file, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_trigger_capture(nint camera, nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_wait_for_event(
        nint camera,
        int timeoutMs,
        out int eventType,
        out nint eventData,
        nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_file_get(
        nint camera,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string folder,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string file,
        int type,
        nint cameraFile,
        nint context);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_camera_file_delete(
        nint camera,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string folder,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string file,
        nint context);

    // --- CameraFile ---
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_file_new(out nint file);

    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_file_unref(nint file);

    // Note: size is unsigned long (64-bit on LP64 linux-arm64) -> nuint
    [DllImport(LibGPhoto2, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gp_file_get_data_and_size(nint file, out nint data, out nuint size);

    [DllImport(LibC, CallingConvention = CallingConvention.Cdecl)]
    public static extern void free(nint ptr);
}
