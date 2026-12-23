using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Mira.Application.Abstractions;

namespace Mira.Infrastructure.Storage;

/// <summary>
/// Thumbnails from the Windows shell: the same images File Explorer shows. That covers every photo and video format
/// Windows has a codec for (HEIC and HEVC need Microsoft's extensions from the Store), and PDFs when an app installs a
/// thumbnail handler, without shipping decoders in MIRA.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsThumbnailRenderer(ILogger<WindowsThumbnailRenderer> logger) : IThumbnailRenderer
{
    private const int ThumbnailOnly = 0x8; // SIIGBF_THUMBNAILONLY: fail rather than return a generic file icon

    /// <summary>
    /// The only types handed to the shell. Files come from phones, and the shell follows links: a .lnk, .url or
    /// .library-ms could make it read another file on this PC or contact another computer.
    /// </summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif", ".avif", ".tif", ".tiff", ".dng",
        ".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".mkv", ".webm", ".avi", ".wmv", ".mpg", ".mpeg", ".ts", ".mts",
        ".pdf",
    };

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // Static: the admin and device hosts have separate containers, but share the computer.
    private static readonly SemaphoreSlim Gate = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));

    public async Task<byte[]?> RenderJpegAsync(string path, int maxSide, CancellationToken ct)
    {
        if (!Allowed.Contains(Path.GetExtension(path)))
        {
            return null;
        }

        await Gate.WaitAsync(ct);
        try
        {
            var result = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    result.TrySetResult(Render(path, maxSide));
                }
                catch (Exception ex)
                {
                    // Damaged files and missing codecs end up here; neither is a server problem.
                    logger.LogDebug("No thumbnail for {Path}: {Message}", path, ex.Message);
                    result.TrySetResult(null);
                }
            })
            {
                IsBackground = true,
                Name = "MIRA thumbnail",
            };
            thread.SetApartmentState(ApartmentState.STA); // shell thumbnail handlers expect a single-threaded apartment
            thread.Start();
            return await result.Task.WaitAsync(Timeout, ct);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Windows took too long to make a thumbnail for {Path}", path);
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static byte[] Render(string path, int maxSide)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
        var handle = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(factory.GetImage(new NativeSize { Width = maxSide, Height = maxSide }, ThumbnailOnly, out handle));
            using var bitmap = Image.FromHbitmap(handle);
            using var output = new MemoryStream();
            var jpeg = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(Encoder.Quality, 85L);
            bitmap.Save(output, jpeg, parameters);
            return output.ToArray();
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                DeleteObject(handle);
            }

            Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
