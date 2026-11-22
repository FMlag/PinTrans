using System.Runtime.InteropServices;
using AiPhoto.App.Diagnostics;
using AiPhoto.Core.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using static AiPhoto.App.Native.NativeMethods;

namespace AiPhoto.App.Capture;

/// <summary>
/// Windows Graphics Capture (WGC) single-frame fallback for monitors, supporting native FP16 scRGB
/// (<c>R16G16B16A16Float</c>) on HDR displays even when the desktop is completely static or when
/// DXGI Desktop Duplication is unavailable / returns an unpresented black frame.
/// </summary>
internal static unsafe class WgcMonitorCapturer
{
    private static readonly Guid IidIGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidIGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidIGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-39289448C782");
    private static readonly Guid IidIDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    /// <summary>
    /// Prompts DWM to run one composition cycle on <paramref name="monitorBounds"/> without stealing focus,
    /// closing menus, or appearing in the capture (<c>WDA_EXCLUDEFROMCAPTURE</c>, 1×1, alpha=1).
    /// This unblocks freshly created DXGI Desktop Duplications on a completely static desktop.
    /// </summary>
    public static void NudgeDwmComposition(PixelRect monitorBounds)
    {
        var hwnd = IntPtr.Zero;
        try
        {
            const uint exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            hwnd = CreateWindowEx(
                exStyle,
                "STATIC",
                string.Empty,
                WS_POPUP,
                monitorBounds.X,
                monitorBounds.Y,
                1,
                1,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;

            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            DwmFlush();
        }
        catch (Exception ex)
        {
            Log.Warn($"DWM composition nudge failed: {ex.Message}");
        }
        finally
        {
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
        }
    }

    /// <summary>
    /// Captures <paramref name="localRect"/> (in un-rotated desktop coordinates relative to the monitor)
    /// from <paramref name="hMonitor"/> via WGC. Requests <c>R16G16B16A16Float</c> when <paramref name="requestHdr"/> is true.
    /// </summary>
    public static (Bgra32Image? Sdr, RgbaHalfImage? Hdr)? TryCaptureMonitor(
        IntPtr hMonitor,
        ID3D11Device device,
        ID3D11DeviceContext context,
        bool requestHdr,
        PixelRect localRect,
        int timeoutMs = 1200)
    {
        if (hMonitor == IntPtr.Zero) return null;
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) return null;
        }
        catch
        {
            return null;
        }

        GraphicsCaptureItem? item = null;
        IDirect3DDevice? winrtDevice = null;
        try
        {
            item = CreateCaptureItemForMonitor(hMonitor);
            if (item is null || item.Size.Width <= 0 || item.Size.Height <= 0) return null;

            // Direct3D11CaptureFramePool.CreateFreeThreaded uses the D3D11 device from a worker thread.
            using (var multithread = device.QueryInterfaceOrNull<ID3D11Multithread>())
            {
                multithread?.SetMultithreadProtected(true);
            }

            winrtDevice = CreateWinRtDevice(device);
            if (winrtDevice is null) return null;

            var pixelFormat = requestHdr ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrtDevice, pixelFormat, 1, item.Size);
            using var session = framePool.CreateCaptureSession(item);
            TryConfigureSession(session);

            using var frameArrived = new ManualResetEventSlim(false);
            framePool.FrameArrived += (_, _) => frameArrived.Set();
            session.StartCapture();

            if (!frameArrived.Wait(timeoutMs))
            {
                Log.Warn($"WGC monitor capture timed out after {timeoutMs} ms (hdr={requestHdr}).");
                return null;
            }

            using var frame = framePool.TryGetNextFrame();
            if (frame is null) return null;

            using var texture = ExtractD3D11Texture(frame.Surface);
            if (texture is null) return null;

            return ReadTextureRegion(device, context, texture, localRect);
        }
        catch (Exception ex)
        {
            Log.Warn($"WGC monitor capture failed (hdr={requestHdr}): {ex.Message}");
            return null;
        }
        finally
        {
            winrtDevice?.Dispose();
            // GraphicsCaptureItem does not implement IDisposable.
            _ = item;
        }
    }

    /// <summary>
    /// Full-desktop WGC capture fallback used when DXGI Desktop Duplication fails to initialize altogether.
    /// Enumerates active DXGI outputs to preserve HDR color space, peak luminance, and exact monitor bounds.
    /// </summary>
    public static ScreenSnapshot? TryCaptureAll(CaptureToneMapping mapping, Dictionary<string, float> whiteLevels)
    {
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) return null;
        }
        catch
        {
            return null;
        }

        var monitors = new List<MonitorCapture>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    ID3D11Device? device = null;
                    ID3D11DeviceContext? context = null;
                    try
                    {
                        for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                        {
                            using (output)
                            {
                                var desc = output.Description;
                                if (!desc.AttachedToDesktop) continue;

                                if (device is null)
                                {
                                    var hr = D3D11.D3D11CreateDevice(
                                        adapter,
                                        DriverType.Unknown,
                                        DeviceCreationFlags.BgraSupport,
                                        [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                                        out device,
                                        out context);
                                    if (hr.Failure || device is null || context is null) break;
                                }

                                var deviceName = desc.DeviceName.TrimEnd('\0');
                                var r = desc.DesktopCoordinates;
                                var bounds = PixelRect.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                                var isHdr = false;
                                var peakNits = 1000f;
                                using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                                if (output6 is not null)
                                {
                                    var d1 = output6.Description1;
                                    isHdr = DesktopDuplicationCapturer.IsHdrColorSpaceType(d1.ColorSpace);
                                    if (d1.MaxLuminance > 0) peakNits = d1.MaxLuminance;
                                }

                                var fullLocal = new PixelRect(0, 0, bounds.Width, bounds.Height);
                                var captured = TryCaptureMonitor(desc.Monitor, device, context!, isHdr, fullLocal);
                                if (captured is { Hdr: { } hdr })
                                {
                                    var (white, whiteSource) = ResolveSdrWhite(deviceName, mapping, whiteLevels);
                                    var sdr = ToneMapper.ToSdr(hdr, new ToneMapOptions { SdrWhiteNits = white, PeakNits = peakNits, Operator = mapping.Operator });
                                    Log.Info($"Monitor {deviceName} ({bounds.Width}x{bounds.Height}): backend=WGC-FP16, hdrColorSpace={isHdr}, sdrWhite={white:F0} nits ({whiteSource}), peak={peakNits:F0} nits, op={mapping.Operator}");
                                    monitors.Add(new MonitorCapture
                                    {
                                        Bounds = bounds,
                                        DeviceName = deviceName,
                                        IsHdr = true,
                                        SdrWhiteNits = white,
                                        PeakNits = peakNits,
                                        Sdr = sdr,
                                        Hdr = hdr,
                                    });
                                }
                                else if (captured is { Sdr: { } sdr })
                                {
                                    Log.Info($"Monitor {deviceName} ({bounds.Width}x{bounds.Height}): backend=WGC-BGRA, hdrColorSpace={isHdr}");
                                    monitors.Add(new MonitorCapture { Bounds = bounds, DeviceName = deviceName, Sdr = sdr });
                                }
                                else
                                {
                                    Log.Warn($"WGC fallback failed for {deviceName} (hdrColorSpace={isHdr}); using GDI.");
                                    monitors.Add(new MonitorCapture { Bounds = bounds, DeviceName = deviceName, Sdr = GdiCapturer.Capture(bounds) });
                                }
                            }
                        }
                    }
                    finally
                    {
                        context?.Dispose();
                        device?.Dispose();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"WGC full-desktop fallback failed: {ex.Message}");
            return null;
        }

        return monitors.Count > 0 ? new ScreenSnapshot(monitors) : null;
    }

    internal static (float WhiteNits, string Source) ResolveSdrWhite(
        string deviceName,
        CaptureToneMapping mapping,
        Dictionary<string, float> whiteLevels)
    {
        if (mapping.SdrWhiteOverrideNits > 0) return (mapping.SdrWhiteOverrideNits, "Override");
        if (whiteLevels.TryGetValue(deviceName, out var nits) && nits > 0) return (nits, "DisplayConfig");
        return (ToneMapper.DefaultSdrWhiteNits, "Default");
    }

    private static GraphicsCaptureItem? CreateCaptureItemForMonitor(IntPtr hMonitor)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        IntPtr hstring = IntPtr.Zero;
        IntPtr factory = IntPtr.Zero;
        IntPtr itemAbi = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(className, (uint)className.Length, out hstring) < 0 || hstring == IntPtr.Zero)
                return null;

            if (RoGetActivationFactory(hstring, in IidIGraphicsCaptureItemInterop, out factory) < 0 || factory == IntPtr.Zero)
                return null;

            // IGraphicsCaptureItemInterop::CreateForMonitor is vtable slot 4 (after QI/AddRef/Release/CreateForWindow).
            var vtbl = *(IntPtr**)factory;
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[4];
            var iid = IidIGraphicsCaptureItem;
            var hr = createForMonitor(factory, hMonitor, &iid, &itemAbi);
            if (hr < 0 || itemAbi == IntPtr.Zero) return null;

            return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemAbi);
        }
        finally
        {
            if (itemAbi != IntPtr.Zero) Marshal.Release(itemAbi);
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            if (hstring != IntPtr.Zero) WindowsDeleteString(hstring);
        }
    }

    private static IDirect3DDevice? CreateWinRtDevice(ID3D11Device d3dDevice)
    {
        using var dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
        var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var winrtDeviceAbi);
        if (hr < 0 || winrtDeviceAbi == IntPtr.Zero) return null;
        try
        {
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winrtDeviceAbi);
        }
        finally
        {
            Marshal.Release(winrtDeviceAbi);
        }
    }

    private static void TryConfigureSession(GraphicsCaptureSession session)
    {
        try
        {
            session.IsCursorCaptureEnabled = false;
        }
        catch
        {
            // Ignore on older OS builds without IsCursorCaptureEnabled.
        }

        // Disable the yellow capture border on Windows 10 2104+ / Windows 11 via IGraphicsCaptureSession3::put_IsBorderRequired.
        IntPtr sessionAbi = IntPtr.Zero;
        IntPtr session3 = IntPtr.Zero;
        try
        {
            sessionAbi = WinRT.MarshalInspectable<GraphicsCaptureSession>.FromManaged(session);
            if (sessionAbi == IntPtr.Zero) return;
            if (Marshal.QueryInterface(sessionAbi, in IidIGraphicsCaptureSession3, out session3) >= 0 && session3 != IntPtr.Zero)
            {
                // IUnknown (0..2), IInspectable (3..5), get_IsBorderRequired (6), put_IsBorderRequired (7)
                var vtbl = *(IntPtr**)session3;
                var putIsBorderRequired = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)vtbl[7];
                _ = putIsBorderRequired(session3, 0);
            }
        }
        catch
        {
            // Older Windows 10 builds do not expose IGraphicsCaptureSession3.
        }
        finally
        {
            if (session3 != IntPtr.Zero) Marshal.Release(session3);
            if (sessionAbi != IntPtr.Zero) Marshal.Release(sessionAbi);
        }
    }

    private static ID3D11Texture2D? ExtractD3D11Texture(IDirect3DSurface surface)
    {
        IntPtr surfaceAbi = IntPtr.Zero;
        IntPtr accessPtr = IntPtr.Zero;
        try
        {
            surfaceAbi = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
            if (surfaceAbi == IntPtr.Zero) return null;
            if (Marshal.QueryInterface(surfaceAbi, in IidIDirect3DDxgiInterfaceAccess, out accessPtr) < 0 || accessPtr == IntPtr.Zero)
                return null;

            // IDirect3DDxgiInterfaceAccess::GetInterface is vtable slot 3.
            var vtbl = *(IntPtr**)accessPtr;
            var getInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[3];
            var iid = IidID3D11Texture2D;
            IntPtr texPtr = IntPtr.Zero;
            var hr = getInterface(accessPtr, &iid, &texPtr);
            if (hr < 0 || texPtr == IntPtr.Zero) return null;

            // Vortice wraps the existing COM reference without adding a new one.
            return new ID3D11Texture2D(texPtr);
        }
        finally
        {
            if (accessPtr != IntPtr.Zero) Marshal.Release(accessPtr);
            if (surfaceAbi != IntPtr.Zero) Marshal.Release(surfaceAbi);
        }
    }

    private static (Bgra32Image? Sdr, RgbaHalfImage? Hdr)? ReadTextureRegion(
        ID3D11Device device,
        ID3D11DeviceContext context,
        ID3D11Texture2D source,
        PixelRect localRect)
    {
        var desc = source.Description;
        var readRect = localRect.Intersect(new PixelRect(0, 0, (int)desc.Width, (int)desc.Height));
        if (readRect.IsEmpty) return null;

        using var staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });

        context.CopyResource(staging, source);
        var hr = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
        if (hr.Failure) return null;
        try
        {
            var src = (byte*)mapped.DataPointer;
            var pitch = (int)mapped.RowPitch;

            if (desc.Format == Format.R16G16B16A16_Float)
            {
                var hdr = new RgbaHalfImage(readRect.Width, readRect.Height);
                var dst = MemoryMarshal.AsBytes(hdr.Pixels.AsSpan());
                var rowBytes = readRect.Width * RgbaHalfImage.BytesPerPixel;
                for (var y = 0; y < readRect.Height; y++)
                {
                    new ReadOnlySpan<byte>(src + (readRect.Y + y) * pitch + readRect.X * 8, rowBytes)
                        .CopyTo(dst.Slice(y * rowBytes, rowBytes));
                }
                var halves = hdr.Pixels;
                for (var i = 3; i < halves.Length; i += 4) halves[i] = Half.One;
                return (null, hdr);
            }

            if (desc.Format == Format.B8G8R8A8_UNorm)
            {
                var sdr = new Bgra32Image(readRect.Width, readRect.Height);
                for (var y = 0; y < readRect.Height; y++)
                {
                    var row = sdr.GetRow(y);
                    new ReadOnlySpan<byte>(src + (readRect.Y + y) * pitch + readRect.X * 4, row.Length).CopyTo(row);
                    for (var i = 3; i < row.Length; i += 4) row[i] = 255;
                }
                return (sdr, null);
            }

            Log.Warn($"WGC returned unsupported texture format {desc.Format}.");
            return null;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }
}
