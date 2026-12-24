using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>Adding files from a folder on the PC.</summary>
public sealed class ImportTests : IAsyncLifetime
{
    private MiraTestHost _host = null!;

    private string Source => Path.Combine(_host.Root, "Old photos");

    public async Task InitializeAsync()
    {
        _host = await MiraTestHost.StartAsync();
        Directory.CreateDirectory(Path.Combine(Source, "Sub"));
        _host.Shell = new CollectionTests.FakeShell(Source);
        await _host.RestartAsync();
        await _host.ConfigureDestinationAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<ImportDto> PickAsync() => await ReadAsync<ImportDto>(await _host.Admin.PostAsync("/api/v1/import/pick", null));

    private async Task<ImportDto> ImportAsync(Guid device, bool mediaOnly = true, string? album = null)
    {
        await EnsureSuccess(await _host.Admin.PostAsJsonAsync("/api/v1/import/start", new ImportRequest(device, mediaOnly, album), Json));
        for (var i = 0; i < 200; i++)
        {
            var state = await ReadAsync<ImportDto>(await _host.Admin.GetAsync("/api/v1/import"));
            if (!state.Run.Running)
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The import didn't finish.");
    }

    private static async Task<IReadOnlyList<BackupItemDto>> ListAsync(HttpClient phone, string query = "") =>
        (await ReadAsync<PagedResult<BackupItemDto>>(await phone.GetAsync("/api/v1/files" + query))).Items;

    /// <summary>A small JPEG with an EXIF "date taken".</summary>
    internal static byte[] Photo(string taken)
    {
        using var output = new MemoryStream();
        using (var bitmap = new Bitmap(16, 16))
        {
            bitmap.Save(output, ImageFormat.Jpeg);
        }

        var tiff = new List<byte>();
        void U16(int v) => tiff.AddRange(BitConverter.GetBytes((ushort)v));
        void U32(int v) => tiff.AddRange(BitConverter.GetBytes((uint)v));
        tiff.AddRange("II"u8.ToArray());
        U16(42);
        U32(8);
        U16(1); // IFD0: one entry pointing to the EXIF directory
        U16(0x8769);
        U16(4);
        U32(1);
        U32(26);
        U32(0);
        U16(1); // EXIF directory: DateTimeOriginal
        U16(0x9003);
        U16(2);
        U32(20);
        U32(44);
        U32(0);
        tiff.AddRange(Encoding.ASCII.GetBytes(taken + "\0"));
        var length = tiff.Count + 8;
        var jpeg = output.ToArray();
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. "Exif\0\0"u8, .. tiff, .. jpeg.AsSpan(2)];
    }

    [Fact]
    public async Task A_folder_is_added_once_with_its_dates_and_album_and_the_originals_stay()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        var photo = Photo("2011:07:20 14:30:00");
        File.WriteAllBytes(Path.Combine(Source, "a.jpg"), photo);
        var video = RandomBytes(ChunkSize * 2 + 100); // more than one chunk
        File.WriteAllBytes(Path.Combine(Source, "Sub", "b.mp4"), video);
        var modified = new DateTime(2015, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(Source, "Sub", "b.mp4"), modified);
        File.WriteAllText(Path.Combine(Source, "notes.txt"), "text");
        File.WriteAllText(Path.Combine(Source, "hidden.jpg"), "x");
        File.SetAttributes(Path.Combine(Source, "hidden.jpg"), FileAttributes.Hidden);

        var picked = await PickAsync();
        Assert.Equal((2, 3), (picked.Media.Files, picked.All.Files));
        var done = await ImportAsync(device.DeviceId, album: "Old");
        Assert.Equal((2, 0, 0, null), (done.Added, done.Already, done.FailedCount, done.Run.Message));

        var files = await ListAsync(phone);
        var a = files.Single(f => f.Name == "a.jpg");
        Assert.Equal(new DateTime(2011, 7, 20, 14, 30, 0, DateTimeKind.Local).ToUniversalTime(), a.OriginalCreatedAt);
        var b = files.Single(f => f.Name == "b.mp4");
        Assert.Equal(modified, b.OriginalCreatedAt);
        Assert.Equal(video, await phone.GetByteArrayAsync($"/api/v1/files/{b.FileId}/download"));
        Assert.Equal(photo, File.ReadAllBytes(Path.Combine(Source, "a.jpg")));
        Assert.Equal(2, Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums"))).Count);

        // Again, now with everything: only the new file is added, and the trash stays the trash.
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([a.BackupId], FileAction.Trash), Json));
        done = await ImportAsync(device.DeviceId, mediaOnly: false, album: "old");
        Assert.Equal((1, 2), (done.Added, done.Already));
        Assert.Equal(["b.mp4", "notes.txt"], (await ListAsync(phone)).Select(f => f.Name).Order());
        Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums")));
    }

    [Fact]
    public async Task One_unreadable_file_does_not_stop_the_rest_but_a_missing_drive_does()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        File.WriteAllBytes(Path.Combine(Source, "locked.jpg"), RandomBytes(100));
        File.WriteAllBytes(Path.Combine(Source, "ok.jpg"), RandomBytes(100));
        await PickAsync();
        using (new FileStream(Path.Combine(Source, "locked.jpg"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var state = await ImportAsync(device.DeviceId);
            Assert.Equal((1, "locked.jpg"), (state.Added, Assert.Single(state.Failed)));
        }

        _host.Volumes.Unplug(VolumeId);
        var stopped = await ImportAsync(device.DeviceId);
        Assert.Equal(0, stopped.Added);
        Assert.Contains("not connected", stopped.Run.Message);
        _host.Volumes.Replug(_host.Volume);
        Assert.Equal((1, 1), ((await ImportAsync(device.DeviceId)).Added, (await ReadAsync<ImportDto>(await _host.Admin.GetAsync("/api/v1/import"))).Already));
        Directory.Delete(Source, recursive: true);
        Assert.Contains("can't be read", (await ImportAsync(device.DeviceId)).Run.Message);
        Assert.Equal(2, (await ListAsync(phone)).Count);
    }

    [Fact]
    public async Task Miras_own_folders_revoked_phones_and_requests_from_phones_are_refused()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        await ReadProblemAsync(await _host.Admin.PostAsJsonAsync("/api/v1/import/start", new ImportRequest(device.DeviceId, true, null), Json), HttpStatusCode.BadRequest); // nothing picked
        Assert.Equal(HttpStatusCode.NotFound, (await phone.PostAsync("/api/v1/import/pick", null)).StatusCode);

        // A library inside the folder is skipped.
        Directory.CreateDirectory(Path.Combine(Source, "MIRA", "Library"));
        File.WriteAllText(Path.Combine(Source, "MIRA", ".mira-destination.json"), "{}");
        File.WriteAllText(Path.Combine(Source, "MIRA", "Library", "x.jpg"), "x");
        Assert.Equal(0, (await PickAsync()).All.Files);
        await EnsureSuccess(await _host.Admin.DeleteAsync($"/api/v1/devices/{device.DeviceId}"));
        await ReadProblemAsync(await _host.Admin.PostAsJsonAsync("/api/v1/import/start", new ImportRequest(device.DeviceId, true, null), Json), HttpStatusCode.NotFound);

        _host.Shell = new CollectionTests.FakeShell(Path.Combine(_host.DestinationRoot, "Library"));
        await _host.RestartAsync();
        await ReadProblemAsync(await _host.Admin.PostAsync("/api/v1/import/pick", null), HttpStatusCode.BadRequest);
    }
}
