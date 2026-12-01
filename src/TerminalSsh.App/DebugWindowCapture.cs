#if DEBUG
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TerminalSsh.App;

/// <summary>
/// Captures only the fixture process's own HWND. It never reads the desktop or another window.
/// PrintWindow success confirms a bitmap was returned, not that accelerated child content rendered.
/// </summary>
internal static class DebugWindowCapture
{
    private const uint PrintRenderFullContent = 0x00000002;
    private const uint DibRgbColors = 0;
    private static readonly nint InvalidGdiObject = new(-1);

    internal static async Task CaptureAsync(Window window, string path)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke", StringComparer.Ordinal))
            throw new InvalidOperationException("Window capture is available only in the isolated --ui-smoke fixture.");

        var target = Path.GetFullPath(path);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(App.DataDirectory)) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !string.Equals(Path.GetExtension(target), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The capture must be a PNG inside the fixture data directory.", nameof(path));

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".tmp";
        try
        {
            // Allow theme/Mica and navigation transitions to settle before capturing.
            await Task.Delay(650);
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var processId) == 0 || processId != (uint)Environment.ProcessId)
                throw new InvalidOperationException("The supplied HWND does not belong to this fixture process.");
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                throw new InvalidOperationException($"The fixture window must be visible and restored before capture (visible={IsWindowVisible(hwnd)}, iconic={IsIconic(hwnd)}, appWindowVisible={window.AppWindow.IsVisible}).");

            // Native drawing runs on the caller's UI thread after composition settles.
            var capture = CapturePixels(hwnd);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                (uint)capture.Width, (uint)capture.Height, 96, 96, capture.Pixels);
            await encoder.FlushAsync();
            stream.Seek(0);
            using (var source = stream.AsStreamForRead())
            {
                await using var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                await source.CopyToAsync(output);
            }
            File.Move(temporary, target, true);
            if (File.Exists(target + ".error.txt")) File.Delete(target + ".error.txt");
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                await File.WriteAllTextAsync(target + ".error.txt", $"{DateTimeOffset.Now:O}\nPrintWindow capture failed. No successful capture is reported.\n{ex}");
            }
            catch { /* Preserve the original capture exception even if diagnostics cannot be written. */ }
            throw;
        }
    }

    private static CaptureResult CapturePixels(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var rectangle)) throw NativeFailure("GetWindowRect");
        var width = checked(rectangle.Right - rectangle.Left);
        var height = checked(rectangle.Bottom - rectangle.Top);
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384)
            throw new InvalidOperationException($"Invalid fixture window dimensions: {width}×{height}.");
        var byteCount = checked(width * height * 4);
        nint windowDc = 0, memoryDc = 0, bitmap = 0, previous = 0;
        try
        {
            windowDc = GetWindowDC(hwnd);
            if (windowDc == 0) throw NativeFailure("GetWindowDC");
            memoryDc = CreateCompatibleDC(windowDc);
            if (memoryDc == 0) throw NativeFailure("CreateCompatibleDC");
            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height,
                    Planes = 1, BitCount = 32, Compression = 0, SizeImage = (uint)byteCount
                }
            };
            bitmap = CreateDIBSection(memoryDc, ref info, DibRgbColors, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) throw NativeFailure("CreateDIBSection");
            var bytes = new byte[byteCount];
            Marshal.Copy(bytes, 0, pixels, bytes.Length);
            previous = SelectObject(memoryDc, bitmap);
            if (previous == 0 || previous == InvalidGdiObject) throw NativeFailure("SelectObject");
            if (!PrintWindow(hwnd, memoryDc, PrintRenderFullContent)) throw NativeFailure("PrintWindow(PW_RENDERFULLCONTENT)");
            if (!GdiFlush()) throw NativeFailure("GdiFlush");
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            // GDI does not promise meaningful alpha; the captured native window is opaque.
            for (var index = 3; index < bytes.Length; index += 4) bytes[index] = 255;
            return new CaptureResult(width, height, bytes);
        }
        finally
        {
            if (memoryDc != 0 && previous != 0 && previous != InvalidGdiObject) _ = SelectObject(memoryDc, previous);
            if (bitmap != 0) _ = DeleteObject(bitmap);
            if (memoryDc != 0) _ = DeleteDC(memoryDc);
            if (windowDc != 0) _ = ReleaseDC(hwnd, windowDc);
        }
    }

    private static Win32Exception NativeFailure(string operation) => new(Marshal.GetLastWin32Error(), operation + " failed.");
    private sealed record CaptureResult(int Width, int Height, byte[] Pixels);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo { public BitmapInfoHeader Header; public uint Color; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out Rect rectangle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetWindowDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
}
#endif
