using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HaGemiSerial.App.Services;

/// <summary>
/// Multi-format background image loader:
/// 1) Primary path: Avalonia/Skia (<see cref="Bitmap.DecodeToWidth"/>) for PNG, JPG/JPEG/JFIF, WebP, BMP, GIF, ICO.
/// 2) Fallback path: Windows Imaging Component (WIC) COM decoder for TIFF, HEIC/HEIF, AVIF, JXR/WDP, DDS,
///    and any additional codecs installed on Windows, with automatic downscaling to <= <paramref name="maxDimension"/>.
/// </summary>
public static class BackgroundImageLoader
{
    public static readonly string[] SupportedExtensions =
    [
        "*.png", "*.jpg", "*.jpeg", "*.jfif", "*.webp", "*.bmp",
        "*.gif", "*.ico", "*.tif", "*.tiff", "*.heic", "*.heif",
        "*.avif", "*.jxr", "*.wdp",
    ];

    public static Bitmap? TryLoadBitmap(string filePath, int maxDimension = 1920)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        maxDimension = Math.Clamp(maxDimension, 256, 4096);

        // 1. Primary path: Skia native codec (PNG, JPG/JPEG/JFIF, WebP, BMP, GIF, ICO)
        try
        {
            using var stream = File.OpenRead(filePath);
            var skiaBitmap = Bitmap.DecodeToWidth(stream, maxDimension);
            if (skiaBitmap is not null && skiaBitmap.PixelSize.Width > 0 && skiaBitmap.PixelSize.Height > 0)
            {
                return skiaBitmap;
            }

            skiaBitmap?.Dispose();
        }
        catch
        {
            // Fall through to Windows WIC decoder for TIFF / HEIC / AVIF / JXR / exotic BMP/ICO
        }

        // 2. Fallback path: Windows Imaging Component (WIC)
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return TryDecodeWithWic(filePath, maxDimension);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    internal static unsafe Bitmap? TryDecodeWithWic(string filePath, int maxDimension = 1920)
    {
        if (!TryDecodePixelsWithWic(filePath, maxDimension, out var width, out var height, out var pixels))
        {
            return null;
        }

        var stride = checked(width * 4);
        fixed (byte* ptr = pixels)
        {
            return new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Premul,
                (nint)ptr,
                new PixelSize(width, height),
                new Vector(96, 96),
                stride);
        }
    }

    public static unsafe bool TryDecodePixelsWithWic(
        string filePath,
        int maxDimension,
        out int width,
        out int height,
        out byte[] bgraPixels)
    {
        width = 0;
        height = 0;
        bgraPixels = [];

        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        var clsidFactory = new Guid("CACAF262-9370-4615-A13B-9F5539DA4C0A"); // CLSID_WICImagingFactory
        var iidFactory = new Guid("EC5EC8A9-C395-4314-9C77-54D7A935FF70");   // IID_IWICImagingFactory
        var dstFormat = new Guid("6FDDC324-4E03-4BFE-B185-3D77768DC910");    // GUID_WICPixelFormat32bppPBGRA

        var coInitHr = CoInitializeEx(nint.Zero, COINIT_APARTMENTTHREADED);
        var shouldUninit = coInitHr is 0 or 1; // S_OK or S_FALSE

        nint factory = nint.Zero;
        nint decoder = nint.Zero;
        nint frame = nint.Zero;
        nint scaler = nint.Zero;
        nint converter = nint.Zero;

        try
        {
            var hr = CoCreateInstance(in clsidFactory, nint.Zero, CLSCTX_INPROC_SERVER, in iidFactory, out factory);
            if (hr < 0 || factory == nint.Zero)
            {
                return false;
            }

            // IWICImagingFactory::CreateDecoderFromFilename (vtable slot 3)
            var createDecoder = (delegate* unmanaged[Stdcall]<nint, char*, nint, uint, uint, nint*, int>)GetVtableSlot(factory, 3);
            fixed (char* pathPtr = filePath)
            {
                hr = createDecoder(factory, pathPtr, nint.Zero, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder);
            }
            if (hr < 0 || decoder == nint.Zero)
            {
                return false;
            }

            // IWICBitmapDecoder::GetFrame (vtable slot 13)
            var getFrame = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)GetVtableSlot(decoder, 13);
            hr = getFrame(decoder, 0, &frame);
            if (hr < 0 || frame == nint.Zero)
            {
                return false;
            }

            // IWICBitmapSource::GetSize (vtable slot 3)
            var getSize = (delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)GetVtableSlot(frame, 3);
            uint srcW = 0, srcH = 0;
            hr = getSize(frame, &srcW, &srcH);
            if (hr < 0 || srcW == 0 || srcH == 0)
            {
                return false;
            }

            var source = frame;
            var outW = srcW;
            var outH = srcH;

            if (srcW > (uint)maxDimension || srcH > (uint)maxDimension)
            {
                var scale = Math.Min((double)maxDimension / srcW, (double)maxDimension / srcH);
                outW = Math.Max(1u, (uint)Math.Round(srcW * scale));
                outH = Math.Max(1u, (uint)Math.Round(srcH * scale));

                // IWICImagingFactory::CreateBitmapScaler (vtable slot 11)
                var createScaler = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtableSlot(factory, 11);
                hr = createScaler(factory, &scaler);
                if (hr >= 0 && scaler != nint.Zero)
                {
                    // IWICBitmapScaler::Initialize (vtable slot 8)
                    var initScaler = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, int>)GetVtableSlot(scaler, 8);
                    hr = initScaler(scaler, frame, outW, outH, WICBitmapInterpolationModeFant);
                    if (hr >= 0)
                    {
                        source = scaler;
                    }
                    else
                    {
                        outW = srcW;
                        outH = srcH;
                    }
                }
                else
                {
                    outW = srcW;
                    outH = srcH;
                }
            }

            // Guard against absurdly huge images if scaling somehow failed
            if ((ulong)outW * outH > 16_777_216UL)
            {
                return false;
            }

            // IWICImagingFactory::CreateFormatConverter (vtable slot 10)
            var createConverter = (delegate* unmanaged[Stdcall]<nint, nint*, int>)GetVtableSlot(factory, 10);
            hr = createConverter(factory, &converter);
            if (hr < 0 || converter == nint.Zero)
            {
                return false;
            }

            // IWICFormatConverter::Initialize (vtable slot 8)
            var initConverter = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)GetVtableSlot(converter, 8);
            hr = initConverter(converter, source, &dstFormat, 0, nint.Zero, 0.0, 0);
            if (hr < 0)
            {
                return false;
            }

            var stride = checked((int)outW * 4);
            var bufferSize = checked(stride * (int)outH);
            var pixels = new byte[bufferSize];

            // IWICBitmapSource::CopyPixels (vtable slot 7)
            var copyPixels = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)GetVtableSlot(converter, 7);
            fixed (byte* dstPtr = pixels)
            {
                hr = copyPixels(converter, nint.Zero, (uint)stride, (uint)bufferSize, dstPtr);
            }
            if (hr < 0)
            {
                return false;
            }

            width = (int)outW;
            height = (int)outH;
            bgraPixels = pixels;
            return true;
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(factory);
            if (shouldUninit) CoUninitialize();
        }
    }

    private static unsafe nint GetVtableSlot(nint comPtr, int slotIndex)
    {
        var vtable = *(nint**)comPtr;
        return vtable[slotIndex];
    }

    private static void ReleaseCom(nint ptr)
    {
        if (ptr != nint.Zero)
        {
            Marshal.Release(ptr);
        }
    }

    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint COINIT_APARTMENTTHREADED = 2;
    private const uint GENERIC_READ = 0x80000000;
    private const uint WICDecodeMetadataCacheOnLoad = 1;
    private const uint WICBitmapInterpolationModeFant = 3;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);
}
