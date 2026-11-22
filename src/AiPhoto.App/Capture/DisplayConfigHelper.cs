using System.Runtime.InteropServices;
using AiPhoto.App.Diagnostics;
using AiPhoto.App.Native;
using static AiPhoto.App.Native.NativeMethods;

namespace AiPhoto.App.Capture;

/// <summary>Reads the per-monitor "SDR content brightness" that Windows applies on HDR displays.</summary>
internal static class DisplayConfigHelper
{
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>Maps GDI device names (e.g. <c>\\.\DISPLAY1</c>) to their SDR white level in nits.</summary>
    public static Dictionary<string, float> GetSdrWhiteLevels()
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        try
        {
            DISPLAYCONFIG_PATH_INFO[]? paths = null;
            uint pathCount = 0;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var sizeRc = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out var modeCount);
                if (sizeRc != 0)
                {
                    Log.Warn($"GetDisplayConfigBufferSizes failed: {sizeRc}");
                    return result;
                }

                paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                var queryRc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (queryRc == 0) break;
                if (queryRc == ErrorInsufficientBuffer)
                {
                    paths = null;
                    continue;
                }

                Log.Warn($"QueryDisplayConfig failed: {queryRc}");
                return result;
            }

            if (paths is null) return result;

            for (var i = 0; i < pathCount; i++)
            {
                var path = paths[i];
                var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = path.sourceInfo.adapterId,
                        id = path.sourceInfo.id,
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref source) != 0) continue;

                var white = new DISPLAYCONFIG_SDR_WHITE_LEVEL
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                        size = Marshal.SizeOf<DISPLAYCONFIG_SDR_WHITE_LEVEL>(),
                        adapterId = path.targetInfo.adapterId,
                        id = path.targetInfo.id,
                    },
                };
                if (DisplayConfigGetDeviceInfo(ref white) != 0 || white.SDRWhiteLevel == 0) continue;

                var deviceName = source.viewGdiDeviceName?.TrimEnd('\0');
                if (!string.IsNullOrEmpty(deviceName))
                {
                    result[deviceName] = white.SDRWhiteLevel / 1000f * 80f;
                }
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Very old Windows builds: fall back to defaults.
        }
        return result;
    }
}
