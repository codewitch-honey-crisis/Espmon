using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using System.Text;

using Espmon.Service;

using Windows.Foundation;


namespace Espmon;

public enum ScreenViewHitType
{
    None = -1,
    TopLabel,
    TopValue1,
    TopValue1Bar,
    TopValue2,
    TopValue2Bar,
    BottomLabel,
    BottomValue1,
    BottomValue1Bar,
    BottomValue2,
    BottomValue2Bar,
    Graph
}
public class ScreenViewHitEventArgs
{
    public ScreenViewHitType HitType { get; }
    public double X { get; }
    public double Y { get; }
    public ScreenViewHitEventArgs(ScreenViewHitType hitType, double x, double y)
    {
        HitType = hitType;
        X = x;
        Y = y;
    }
}
public enum ScreenViewScalingMode
{
    None,           // Pixel-perfect, no DPI scaling
    DpiAware        // Scale with DPI like Avalonia version
}
[SupportedOSPlatform("windows")]
public partial class ScreenView : Canvas
{
    private WriteableBitmap? _bitmap;
    private Image? _image;
    private IntPtr _handle;
    private Size _lastSize;
    private bool _screenInitialized = false;
    private bool _requiresClear = false;
    private Abi.ResponseScreen _responseScreen = default;
    private Abi.ResponseData _responseData = default;
    private double _lastRasterizationScale = 1.0;
    public ScreenView()
    {
        _handle = Abi.Create();
        _responseScreen.Top.Label = new byte[16];
        _responseScreen.Top.Value1.Suffix = new byte[12];
        _responseScreen.Top.Value2.Suffix = new byte[12];

        _responseScreen.Bottom.Label = new byte[16];
        _responseScreen.Bottom.Value1.Suffix = new byte[12];
        _responseScreen.Bottom.Value2.Suffix = new byte[12];

        // Create an image element as a child
        _image = new Image
        {
            Stretch = Stretch.Fill
        };
        Children.Add(_image);

        // Keep red background for error detection
        Background = new SolidColorBrush(Microsoft.UI.Colors.Red);
        PointerPressed += Control_PointerPressed;
        SizeChanged += Control_SizeChanged;
        Loaded += Control_Loaded;
        Unloaded += Control_Unloaded;
    }


    public static readonly DependencyProperty ScalingModeProperty =
        DependencyProperty.Register(
            nameof(ScalingMode),
            typeof(ScreenViewScalingMode),
            typeof(ScreenView),
            new PropertyMetadata(ScreenViewScalingMode.DpiAware, OnScalingModeChanged));
    public ScreenViewScalingMode ScalingMode
    {
        get => (ScreenViewScalingMode)GetValue(ScalingModeProperty);
        set => SetValue(ScalingModeProperty, value);
    }

    private static void OnScalingModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScreenView view)
        {
            view._screenInitialized = false;
            view._bitmap = null;
            view.EnsureBitmap();
            view.RefreshScreen();
            view.RefreshValues();
        }
    }
    ScreenFormat? _format;
    ScreenData? _data;

    /// <summary>Shows a screen layout: what a device is sent when its screen changes.</summary>
    public void ShowScreen(ScreenFormat format)
    {
        // The same screen again without a Clear() in between is an in-place update
        // (e.g. a value's unit changed): like a device, the renderer repaints only
        // what changed and the graph keeps its history.
        bool inPlace = _screenInitialized && _format is { } shown && shown.Index == format.Index;
        _format = format;
        if (inPlace)
        {
            UpdateScreen();
            return;
        }
        _screenInitialized = false;
        _requiresClear = true;
        RefreshScreen();
        if (_data != null) RefreshValues();
    }

    /// <summary>Shows values for the current layout: what a device is sent at the screen's interval.</summary>
    public void ShowData(ScreenData data)
    {
        _data = data;
        RefreshValues();
    }

    /// <summary>Blanks the view, as a device does before it gets a new screen.</summary>
    public void Clear()
    {
        _format = null;
        _data = null;
        _screenInitialized = false;
        if (_handle != IntPtr.Zero) Abi.ClearData(_handle);
        if (_bitmap != null)
        {
            using (var stream = _bitmap.PixelBuffer.AsStream())
            {
                var zero = new byte[stream.Length];
                stream.Write(zero, 0, zero.Length);
            }
            _bitmap.Invalidate();
        }
    }

    private static Abi.ResponseColor ToColor(uint argb)
    {
        Abi.ResponseColor result;
        result.A = (byte)((argb >> 24) & 0xff);
        result.R = (byte)((argb >> 16) & 0xff);
        result.G = (byte)((argb >> 8) & 0xff);
        result.B = (byte)(argb & 0xff);
        return result;
    }

    /// <summary>
    /// Copies UTF-8 text into a fixed, NUL-terminated field, cut to fit on a
    /// character boundary. (The old code threw for a 16-byte label or a 12-byte unit.)
    /// </summary>
    private static void CopyText(string? text, byte[] field)
    {
        Array.Clear(field);
        if (string.IsNullOrEmpty(text)) return;
        var chars = text.AsSpan();
        while (Encoding.UTF8.GetByteCount(chars) > field.Length - 1) chars = chars[..^1];
        Encoding.UTF8.GetBytes(chars, field);
    }

    private void BuildResponseScreen()
    {
        if (_format is not { } fmt) return;
        _responseScreen.Header.Index = (sbyte)Math.Clamp(fmt.Index, sbyte.MinValue, sbyte.MaxValue);
        _responseScreen.Header.Flags = fmt.Flags;
        BuildEntry(fmt.Top, ref _responseScreen.Top);
        BuildEntry(fmt.Bottom, ref _responseScreen.Bottom);
    }

    private static void BuildEntry(ScreenEntryFormat entry, ref Abi.ResponseScreenEntry target)
    {
        CopyText(entry.Label, target.Label);
        target.Color = ToColor(entry.Color);
        CopyText(entry.Value1.Suffix, target.Value1.Suffix);
        target.Value1.Color = ToColor(entry.Value1.Color);
        CopyText(entry.Value2.Suffix, target.Value2.Suffix);
        target.Value2.Color = ToColor(entry.Value2.Color);
    }

    private void BuildResponseData()
    {
        if (_data is not { } d) return;
        _responseData.Top.Value1.Value = d.Top.Value1.Value;
        _responseData.Top.Value1.Scaled = d.Top.Value1.Scaled;
        _responseData.Top.Value2.Value = d.Top.Value2.Value;
        _responseData.Top.Value2.Scaled = d.Top.Value2.Scaled;
        _responseData.Bottom.Value1.Value = d.Bottom.Value1.Value;
        _responseData.Bottom.Value1.Scaled = d.Bottom.Value1.Scaled;
        _responseData.Bottom.Value2.Value = d.Bottom.Value2.Value;
        _responseData.Bottom.Value2.Scaled = d.Bottom.Value2.Scaled;
    }
    private void RefreshScreen()
    {
        if (_screenInitialized || _format == null) return;
        if (_handle == IntPtr.Zero || !EnsureBitmap() || _bitmap == null)
            return;
        Abi.ClearData(_handle); // also tells the renderer the next screen is a new one
        RenderScreen();
        _screenInitialized = true;
    }

    /// <summary>Sends the current format to the renderer without clearing it first.</summary>
    private void UpdateScreen()
    {
        if (_format == null || _handle == IntPtr.Zero || !EnsureBitmap() || _bitmap == null)
            return;
        RenderScreen();
    }

    private void RenderScreen()
    {
        if (_bitmap == null) return;
        BuildResponseScreen();

        uint bufferBytes = (uint)(_bitmap.PixelWidth * _bitmap.PixelHeight * 4);

        using (var stream = _bitmap.PixelBuffer.AsStream())
        {
            unsafe
            {
                byte[] buffer = new byte[bufferBytes];

                // Read current bitmap data
                stream.Seek(0, System.IO.SeekOrigin.Begin);
                stream.ReadExactly(buffer, 0, (int)bufferBytes);

                fixed (byte* pBuffer = buffer)
                {
                    // Set the buffer pointer - Update will render directly into it
                    Abi.SetTransfer(_handle, (IntPtr)pBuffer, bufferBytes);

                    // Update renders into the buffer
                    uint dirtyCount = 0;
                    Abi.Update(_handle, 1, ref _responseScreen, IntPtr.Zero, ref dirtyCount);
                }

                // Write modified buffer back to bitmap
                stream.Seek(0, System.IO.SeekOrigin.Begin);
                stream.Write(buffer, 0, (int)bufferBytes);
            }
        }

        _bitmap.Invalidate();
    }

    private void RefreshValues()
    {
        if (_handle == IntPtr.Zero || !EnsureBitmap())
            return;

        if (!_screenInitialized)
        {
            RefreshScreen();
        }
        if (!_screenInitialized || _data == null) return;
        BuildResponseData();
        if (_handle == IntPtr.Zero || _bitmap == null)
        {
            return;
        }

        uint bufferBytes = (uint)(_bitmap.PixelWidth * _bitmap.PixelHeight * 4);

        using (var stream = _bitmap.PixelBuffer.AsStream())
        {
            unsafe
            {
                byte[] buffer = new byte[bufferBytes];

                // Read current bitmap data
                stream.Seek(0, System.IO.SeekOrigin.Begin);
                stream.ReadExactly(buffer, 0, (int)bufferBytes);
                fixed (byte* pBuffer = buffer)
                {
                    // Set the buffer pointer - Update will render directly into it
                    Abi.SetTransfer(_handle, (IntPtr)pBuffer, bufferBytes);
                    if (_requiresClear && _handle != IntPtr.Zero)
                    {
                        _requiresClear = false;
                        Abi.ClearData(_handle);
                    }
                    // Update renders into the buffer
                    uint dirtyCount = 0;
                    Abi.Update(_handle, 2, ref _responseData, IntPtr.Zero, ref dirtyCount);
                }

                // Write modified buffer back to bitmap
                stream.Seek(0, System.IO.SeekOrigin.Begin);
                stream.Write(buffer, 0, (int)bufferBytes);
            }
        }

        _bitmap.Invalidate();
    }

    private void Control_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && e.NewSize != _lastSize)
        {
            _lastSize = e.NewSize;
            _bitmap = null;
            EnsureBitmap();
            RefreshScreen();
            RefreshValues();
        }
    }

    private void Control_Loaded(object sender, RoutedEventArgs e)
    {
        // A view can be unloaded and loaded again (e.g. page switches); recreate its renderer.
        if (_handle == IntPtr.Zero)
        {
            _handle = Abi.Create();
            _bitmap = null;
        }
        EnsureBitmap();
        RefreshScreen();
        RefreshValues();
    }

    private void Control_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_handle != IntPtr.Zero)
        {
            Abi.Destroy(_handle);
            _handle = IntPtr.Zero;
        }

        _screenInitialized = false;
    }
    public event EventHandler<ScreenViewHitEventArgs>? Hit;
    private void Control_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        //System.Diagnostics.Debug.WriteLine("Hit check started");
        if (_handle == IntPtr.Zero) return;

        var position = e.GetCurrentPoint(this).Position;
        double x = position.X;
        double y = position.Y;

        // Get the scaling factor based on ScalingMode
        double scaling = 1.0;
        if (ScalingMode == ScreenViewScalingMode.DpiAware)
        {
            // Get XamlRoot rasterization scale (WinUI3's DPI scaling)
            if (XamlRoot != null)
            {
                scaling = XamlRoot.RasterizationScale;
                _lastRasterizationScale = scaling;
            }
        }
        int pixelX = (int)(x * scaling);
        int pixelY = (int)(y * scaling);

        sbyte index = -1;
        Abi.HitTest(_handle, pixelX, pixelY, out index);
        //System.Diagnostics.Debug.WriteLine($"Hit reported to be {((ScreenViewHitType)index).ToString()}");
        // Keep x, y in DIPs for the event args
        Hit?.Invoke(this, new ScreenViewHitEventArgs((ScreenViewHitType)index, x, y));
    }
    private bool EnsureBitmap()
    {
        if (_bitmap != null) return true;
        double actualWidth = ActualWidth;
        double actualHeight = ActualHeight;

        if (actualWidth == 0 || actualHeight == 0)
        {
            return false;
        }

        // Get the scaling factor based on ScalingMode
        double scaling = 1.0;
        if (ScalingMode == ScreenViewScalingMode.DpiAware)
        {
            // Get XamlRoot rasterization scale (WinUI3's DPI scaling)
            if (XamlRoot != null)
            {
                scaling = XamlRoot.RasterizationScale;
                _lastRasterizationScale = scaling;
            }
        }
        // else ScalingMode.None uses scaling = 1.0 (pixel-perfect)

        // DIPs to pixels
        int width = (int)Math.Ceiling(actualWidth * scaling);
        int height = (int)Math.Ceiling(actualHeight * scaling);

        if (_bitmap != null)
        {
            if (_bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            {
                _bitmap = null;
            }
        }

        if (_bitmap == null)
        {
            _bitmap = new WriteableBitmap(width, height);

            // Set the image source
            if (_image != null)
            {
                _image.Source = _bitmap;
            }
        }

        // Force the Image to render at the control's DIP size, NOT at the
        // bitmap's pixel size. Without this, on high-DPI displays (e.g. 1.75x
        // on a handheld) the Image measures itself at bitmap-pixel dimensions
        // in DIPs and overflows the Canvas. With Stretch=Fill, the bitmap is
        // scaled into this DIP rect: in DpiAware mode the bitmap has more
        // pixels so it stays crisp; in None mode it's pixel-perfect (and may
        // look chunky on a high-DPI screen, which is the intended behavior).
        if (_image != null)
        {
            _image.Width = actualWidth;
            _image.Height = actualHeight;
        }

        if (_handle != IntPtr.Zero)
        {
            Abi.SetDimensions(_handle, (ushort)width, (ushort)height);
        }

        _screenInitialized = false;
        return true;
    }

    private static class Abi
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseValue
        {
            public float Value;
            public float Scaled;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseValueEntry
        {
            public ResponseValue Value1;
            public ResponseValue Value2;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseData
        {
            public ResponseValueEntry Top;
            public ResponseValueEntry Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseColor
        {
            public byte A;
            public byte R;
            public byte G;
            public byte B;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseScreenValueEntry
        {
            public ResponseColor Color;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)]
            public byte[] Suffix; // UTF-8
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseScreenEntry
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] Label; // UTF-8
            public ResponseColor Color;
            public ResponseScreenValueEntry Value1;
            public ResponseScreenValueEntry Value2;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseScreenHeader
        {
            public sbyte Index;
            public byte Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResponseScreen
        {
            public ResponseScreenHeader Header;
            public ResponseScreenEntry Top;
            public ResponseScreenEntry Bottom;
        }

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr Create();

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void Destroy(IntPtr handle);

        [DllImport("libespmon.dll", EntryPoint = "Update", CallingConvention = CallingConvention.Cdecl)]
        public static extern void Update(IntPtr handle, byte cmd, [In] ref ResponseData response, [In] IntPtr in_dirties_buffer, [In, Out] ref uint in_out_dirties_count);

        [DllImport("libespmon.dll", EntryPoint = "Update", CallingConvention = CallingConvention.Cdecl)]
        public static extern void Update(IntPtr handle, byte cmd, [In] ref ResponseScreen response, [In] IntPtr in_dirties_buffer, [In, Out] ref uint in_out_dirties_count);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SetTransfer(IntPtr handle, IntPtr buffer, uint bufferBytes);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SetDimensions(IntPtr handle, ushort width, ushort height);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SetGraph(IntPtr handle, byte isEnabled);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void SetMonochrome(IntPtr handle, byte isEnabled);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void HitTest(IntPtr handle, int x, int y, out sbyte hitIndex);

        [DllImport("libespmon.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void ClearData(IntPtr handle);
    }
}