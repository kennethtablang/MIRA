using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mira.Application.Abstractions;

namespace Mira.Infrastructure.Storage;

/// <summary>"Date taken" and "Media created" as File Explorer shows them.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMediaDates : IMediaDates
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly PropertyKey DateTaken = new() { Format = new Guid("14B81DA1-0135-4D31-96D9-6CBFC9671A99"), Id = 36867 };
    private static readonly PropertyKey DateEncoded = new() { Format = new Guid("2E4B640D-5019-46D8-8881-55414CC5CAA0"), Id = 100 };

    public async Task<DateTime?> GetTakenAsync(string path, CancellationToken ct)
    {
        if (!WindowsThumbnailRenderer.IsMedia(path)) // never links, which the shell would follow
        {
            return null;
        }

        var result = new TaskCompletionSource<DateTime?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.TrySetResult(Read(path));
            }
            catch (Exception)
            {
                result.TrySetResult(null); // damaged, or no reader for this format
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
            return null;
        }
    }

    private static DateTime? Read(string path)
    {
        var iid = typeof(IShellItem2).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
        try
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
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public int Id;
    }

    // Only GetFileTime is used; the others keep its place in the interface.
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
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);
}
