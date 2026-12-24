using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mira.Application.Abstractions;

namespace Mira.Infrastructure.Storage;

/// <summary>"Date taken", "Media created" and the camera, size and length, as File Explorer shows them.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMediaDates : IMediaDates
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly PropertyKey DateTaken = new() { Format = new Guid("14B81DA1-0135-4D31-96D9-6CBFC9671A99"), Id = 36867 };
    private static readonly PropertyKey DateEncoded = new() { Format = new Guid("2E4B640D-5019-46D8-8881-55414CC5CAA0"), Id = 100 };
    private static readonly Guid Photo = new("14B81DA1-0135-4D31-96D9-6CBFC9671A99");
    private static readonly Guid Image = new("6444048F-4C8B-11D1-8B70-080036B11A03");
    private static readonly Guid Video = new("64440491-4C8B-11D1-8B70-080036B11A03");
    private static readonly Guid Audio = new("64440490-4C8B-11D1-8B70-080036B11A03");

    public Task<DateTime?> GetTakenAsync(string path, CancellationToken ct) => ReadAsync(path, ReadTaken, ct);

    public Task<MediaDetails?> GetDetailsAsync(string path, CancellationToken ct) => ReadAsync(path, ReadDetails, ct);

    private static async Task<T?> ReadAsync<T>(string path, Func<IShellItem2, T?> read, CancellationToken ct)
    {
        if (!WindowsThumbnailRenderer.IsMedia(path)) // never links, which the shell would follow
        {
            return default;
        }

        var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.TrySetResult(Open(path, read));
            }
            catch (Exception)
            {
                result.TrySetResult(default); // damaged, or no reader for this format
            }
        })
        {
            IsBackground = true,
            Name = "MIRA media date",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            return await result.Task.WaitAsync(Timeout, ct);
        }
        catch (TimeoutException)
        {
            return default;
        }
    }

    private static T? Open<T>(string path, Func<IShellItem2, T?> read)
    {
        var iid = typeof(IShellItem2).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
        try
        {
            return read(item);
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    private static DateTime? ReadTaken(IShellItem2 item)
    {
        foreach (var key in new[] { DateTaken, DateEncoded })
        {
            var property = key;
            if (item.GetFileTime(ref property, out var time) >= 0 && time > 0)
            {
                return DateTime.FromFileTimeUtc(time);
            }
        }

        return null;
    }

    private static MediaDetails? ReadDetails(IShellItem2 item)
    {
        int? Number(Guid format, int id)
        {
            var key = new PropertyKey { Format = format, Id = id };
            return item.GetUInt32(ref key, out var value) >= 0 && value is > 0 and < int.MaxValue ? (int)value : null;
        }

        string? Text(int id)
        {
            var key = new PropertyKey { Format = Photo, Id = id };
            if (item.GetString(ref key, out var memory) < 0)
            {
                return null;
            }

            var text = Marshal.PtrToStringUni(memory) ?? string.Empty;
            Marshal.FreeCoTaskMem(memory);
            // Written by whoever made the file.
            text = new string(text.Where(c => !char.IsControl(c)).Take(80).ToArray()).Trim();
            return text.Length > 0 ? text : null;
        }

        var (maker, model) = (Text(271), Text(272));
        var camera = maker is null || model?.StartsWith(maker, StringComparison.OrdinalIgnoreCase) == true ? model : $"{maker} {model}".Trim();
        var duration = new PropertyKey { Format = Audio, Id = 3 };
        double? seconds = item.GetUInt64(ref duration, out var ticks) >= 0 && ticks > 0 ? ticks / 1e7 : null;
        var details = new MediaDetails(camera, Number(Image, 3) ?? Number(Video, 3), Number(Image, 4) ?? Number(Video, 4), seconds);
        return details == new MediaDetails(null, null, null, null) ? null : details;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public int Id;
    }

    // The unused methods keep the others in their place.
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName();
        void GetAttributes();
        void Compare();
        void GetPropertyStore();
        void GetPropertyStoreWithCreateObject();
        void GetPropertyStoreForKeys();
        void GetPropertyDescriptionList();
        void Update();
        void GetProperty();
        void GetCLSID();

        [PreserveSig]
        int GetFileTime(ref PropertyKey key, out long time);

        void GetInt32();

        [PreserveSig]
        int GetString(ref PropertyKey key, out IntPtr text);

        [PreserveSig]
        int GetUInt32(ref PropertyKey key, out uint value);

        [PreserveSig]
        int GetUInt64(ref PropertyKey key, out ulong value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);
}
