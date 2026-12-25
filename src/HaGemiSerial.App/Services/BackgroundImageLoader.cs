using System.Buffers;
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
                // Constrain tall portrait images whose height still exceeds maxDimension
                if (skiaBitmap.PixelSize.Height > maxDimension && stream.CanSeek)
                {
                    skiaBitmap.Dispose();
                    stream.Position = 0;
                    skiaBitmap = Bitmap.DecodeToHeight(stream, maxDimension);
                }

                if (skiaBitmap is not null && skiaBitmap.PixelSize.Width > 0 && skiaBitmap.PixelSize.Height > 0)
                {
                    return skiaBitmap;
                }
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

    public static Bitmap? TryCreateBlurredBitmap(Bitmap source, PixelRect cropRect, double blurRadius)
    {
        if (blurRadius <= 0 || cropRect.Width <= 0 || cropRect.Height <= 0) return null;
        using var input = CaptureBlurInput(source, cropRect, blurRadius);
        return input.Blur().ToBitmap();
    }

    // Snapshot only the crop while the UI owns the source. Workers never touch a live
    // Avalonia bitmap, so switching images and closing the window need no join or lock.
    internal static unsafe BlurInput CaptureBlurInput(Bitmap source, PixelRect crop, double radius)
    {
        if (source.Format is { } format && format != PixelFormat.Bgra8888 && format != PixelFormat.Rgba8888)
            throw new NotSupportedException($"Unsupported wallpaper pixel format: {format}");
        var stride = checked(crop.Width * 4);
        var bytes = ArrayPool<byte>.Shared.Rent(checked(stride * crop.Height));
        try
        {
            fixed (byte* ptr = bytes)
                source.CopyPixels(crop, (nint)ptr, bytes.Length, stride);
            return new BlurInput(bytes, crop.Size, radius, source.Format ?? PixelFormat.Bgra8888);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(bytes);
            throw;
        }
    }

    internal sealed record BlurredPixels(byte[] Bytes, PixelSize Size, PixelFormat Format)
    {
        public unsafe Bitmap ToBitmap()
        {
            fixed (byte* ptr = Bytes)
                return new Bitmap(Format, AlphaFormat.Premul, (nint)ptr, Size, new Vector(96, 96), Size.Width * 4);
        }
    }

    internal sealed class BlurInput(byte[] pixels, PixelSize size, double radius, PixelFormat format) : IDisposable
    {
        private byte[]? _pixels = pixels;

        public BlurredPixels Blur()
        {
            var srcPixels = Interlocked.Exchange(ref _pixels, null)
                ?? throw new ObjectDisposedException(nameof(BlurInput));
            byte[]? scratch = null;
            try
            {
                var scale = Math.Min(1.0, 640.0 / Math.Max(size.Width, size.Height));
                var width = Math.Max(1, (int)Math.Round(size.Width * scale));
                var height = Math.Max(1, (int)Math.Round(size.Height * scale));
                var output = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                {
                    var sy = (int)((y + 0.5) * size.Height / height);
                    for (var x = 0; x < width; x++)
                    {
                        var sx = (int)((x + 0.5) * size.Width / width);
                        srcPixels.AsSpan((sy * size.Width + sx) * 4, 4).CopyTo(output.AsSpan((y * width + x) * 4));
                    }
                }

                scratch = ArrayPool<byte>.Shared.Rent(output.Length);
                var r = Math.Clamp((int)Math.Round(radius * scale * 0.55), 1, 48);
                for (var pass = 0; pass < 3; pass++)
                {
                    BoxBlurHorizontal(output, scratch, width, height, r);
                    BoxBlurVertical(scratch, output, width, height, r);
                }
                return new BlurredPixels(output, new PixelSize(width, height), format);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(srcPixels);
                if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
            }
        }

        public void Dispose()
        {
            var buf = Interlocked.Exchange(ref _pixels, null);
            if (buf is not null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
    {
        var window = radius * 2 + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            int sumB = 0, sumG = 0, sumR = 0, sumA = 0;
            for (var k = -radius; k <= radius; k++)
            {
                var idx = row + Math.Clamp(k, 0, w - 1) * 4;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
                sumA += src[idx + 3];
            }

            for (var x = 0; x < w; x++)
            {
                var outIdx = row + x * 4;
                dst[outIdx] = (byte)(sumB / window);
                dst[outIdx + 1] = (byte)(sumG / window);
                dst[outIdx + 2] = (byte)(sumR / window);
                dst[outIdx + 3] = (byte)(sumA / window);

                var addIdx = row + Math.Min(w - 1, x + radius + 1) * 4;
                var remIdx = row + Math.Max(0, x - radius) * 4;
                sumB += src[addIdx] - src[remIdx];
                sumG += src[addIdx + 1] - src[remIdx + 1];
                sumR += src[addIdx + 2] - src[remIdx + 2];
                sumA += src[addIdx + 3] - src[remIdx + 3];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
    {
        var window = radius * 2 + 1;
        var stride = w * 4;
        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            int sumB = 0, sumG = 0, sumR = 0, sumA = 0;
            for (var k = -radius; k <= radius; k++)
            {
                var idx = Math.Clamp(k, 0, h - 1) * stride + col;
                sumB += src[idx];
                sumG += src[idx + 1];
                sumR += src[idx + 2];
                sumA += src[idx + 3];
            }

            for (var y = 0; y < h; y++)
            {
                var outIdx = y * stride + col;
                dst[outIdx] = (byte)(sumB / window);
                dst[outIdx + 1] = (byte)(sumG / window);
                dst[outIdx + 2] = (byte)(sumR / window);
                dst[outIdx + 3] = (byte)(sumA / window);

                var addIdx = Math.Min(h - 1, y + radius + 1) * stride + col;
                var remIdx = Math.Max(0, y - radius) * stride + col;
                sumB += src[addIdx] - src[remIdx];
                sumG += src[addIdx + 1] - src[remIdx + 1];
                sumR += src[addIdx + 2] - src[remIdx + 2];
                sumA += src[addIdx + 3] - src[remIdx + 3];
            }
        }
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
