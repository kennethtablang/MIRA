using System.Collections.Concurrent;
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

    /// <summary>A photo or video of a type that is safe to hand to the shell.</summary>
    internal static bool IsMedia(string path) => Allowed.Contains(Path.GetExtension(path)) && !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Files whose render timed out and is still running. They aren't tried again until it ends.</summary>
    private static readonly ConcurrentDictionary<string, bool> Stuck = new(StringComparer.OrdinalIgnoreCase);

    // Static: the admin and device hosts have separate containers, but share the computer.
    private static readonly SemaphoreSlim Gate = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));

    public async Task<byte[]?> RenderJpegAsync(string path, int maxSide, CancellationToken ct)
    {
        if (!Allowed.Contains(Path.GetExtension(path)) || Stuck.ContainsKey(path))
        {
            return null;
        }

        // A render can't be aborted, so its thread keeps the slot until it really ends, even after the caller gave up.
        // That keeps the limit true when files make Windows hang; other callers then wait only for the timeout.
        if (!await Gate.WaitAsync(Timeout, ct))
        {
            return null;
        }

        var started = false;
        var result = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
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
                finally
                {
                    Stuck.TryRemove(path, out _);
                    Gate.Release();
                }
            })
            {
                IsBackground = true,
                Name = "MIRA thumbnail",
            };
            thread.SetApartmentState(ApartmentState.STA); // shell thumbnail handlers expect a single-threaded apartment
            thread.Start();
            started = true;
            return await result.Task.WaitAsync(Timeout, ct);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Windows took too long to make a thumbnail for {Path}", path);
            Stuck[path] = true;
            if (result.Task.IsCompleted)
            {
                Stuck.TryRemove(path, out _); // it ended at the last moment
            }

            return null;
        }
        finally
        {
            if (!started)
            {
                Gate.Release();
            }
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
