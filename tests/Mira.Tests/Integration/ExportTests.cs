using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Mira.Application.Library;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>Copying files out of the library, and selecting more than one page.</summary>
public sealed class ExportTests : IAsyncLifetime
{
    private MiraTestHost _host = null!;

    private string Target => Path.Combine(_host.Root, "Usb");

    public async Task InitializeAsync()
    {
        _host = await MiraTestHost.StartAsync();
        Directory.CreateDirectory(Target);
        _host.Shell = new CollectionTests.FakeShell(Target);
        await _host.RestartAsync();
        await _host.ConfigureDestinationAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    internal static async Task<ExportDto> ExportAsync(MiraTestHost host, IReadOnlyList<Guid> ids, bool byMonth = false)
    {
        await EnsureSuccess(await host.Admin.PostAsJsonAsync("/api/v1/files/export", new ExportRequest(ids, byMonth), Json));
        for (var i = 0; i < 200; i++)
        {
            var state = await ReadAsync<ExportDto>(await host.Admin.GetAsync("/api/v1/files/export"));
            if (!state.Run.Running)
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The copy didn't finish.");
    }

    private string[] Copied() => Directory.GetFiles(Target, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Target, f)).Order().ToArray();

    [Fact]
    public async Task Copying_again_only_adds_what_is_missing_and_never_overwrites()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(700);
        var march = new DateTimeOffset(2015, 3, 15, 12, 0, 0, TimeSpan.Zero);
        var a = await UploadAsync(phone, "a.jpg", content, march);
        var b = await UploadAsync(phone, "b.jpg", RandomBytes(700), march.AddYears(1));

        var done = await ExportAsync(_host, [a.BackupId], byMonth: true);
        Assert.Equal((1, 0, 0, null), (done.Copied, done.Already, done.FailedCount, done.Run.Message));
        done = await ExportAsync(_host, [a.BackupId, b.BackupId, Guid.NewGuid()], byMonth: true);
        Assert.Equal((1, 1, 0), (done.Copied, done.Already, done.FailedCount));
        Assert.Equal([@"2015\2015-03\a.jpg", @"2016\2016-03\b.jpg"], Copied());
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(Target, "2015", "2015-03", "a.jpg")));

        // Edited there: kept, and the backup is put beside it.
        File.WriteAllText(Path.Combine(Target, "2015", "2015-03", "a.jpg"), "edited");
        done = await ExportAsync(_host, [a.BackupId], byMonth: true);
        Assert.Equal(1, done.Copied);
        Assert.Equal("edited", File.ReadAllText(Path.Combine(Target, "2015", "2015-03", "a.jpg")));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(Target, "2015", "2015-03", "a (2).jpg")));

        await EnsureSuccess(await _host.Admin.DeleteAsync("/api/v1/files/export"));
        Assert.Null((await ReadAsync<ExportDto>(await _host.Admin.GetAsync("/api/v1/files/export"))).Folder);
        Assert.Equal(HttpStatusCode.BadRequest, (await _host.Admin.PostAsJsonAsync("/api/v1/files/export", new ExportRequest([]), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await phone.PostAsJsonAsync("/api/v1/files/export", new ExportRequest([a.BackupId]), Json)).StatusCode);
    }

    [Fact]
    public async Task A_bad_file_is_reported_and_a_missing_drive_stops_the_copy()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var gone = await UploadAsync(phone, "gone.jpg", RandomBytes(300));
        var ok = await UploadAsync(phone, "ok.jpg", RandomBytes(300));
        File.Delete(Directory.GetFiles(Path.Combine(_host.DestinationRoot, "Library"), "gone.jpg", SearchOption.AllDirectories).Single());

        // Many ids, more than the usual size of a request allows.
        var ids = Enumerable.Range(0, 30_000).Select(_ => Guid.NewGuid()).Prepend(ok.BackupId).Prepend(gone.BackupId).ToList();
        var done = await ExportAsync(_host, ids);
        Assert.Equal((1, 1, "gone.jpg", 30_002), (done.Copied, done.FailedCount, Assert.Single(done.Failed), done.Run.Checked));
        Assert.Equal(["ok.jpg"], Copied());

        _host.Volumes.Unplug(VolumeId);
        done = await ExportAsync(_host, [ok.BackupId]);
        Assert.Equal(0, done.FailedCount);
        Assert.Contains("not connected", done.Run.Message);
        _host.Volumes.Replug(_host.Volume);

        Directory.Delete(Target, recursive: true);
        foreach (var byMonth in new[] { false, true })
        {
            done = await ExportAsync(_host, [ok.BackupId], byMonth);
            Assert.Contains("can't be reached", done.Run.Message);
            Assert.False(Directory.Exists(Target));
        }
    }

    [Fact]
    public async Task The_date_can_be_corrected_and_read_from_the_file_again()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        static DateTimeOffset At(int y, int m, int d, int h) => new(new DateTime(y, m, d, h, 30, 0, DateTimeKind.Local));
        var content = ImportTests.Photo("2011:07:20 14:30:00");
        var scan = await UploadAsync(phone, "scan.jpg", content, At(2020, 1, 1, 9));
        var plain = await UploadAsync(phone, "plain.txt", RandomBytes(100), At(2020, 1, 1, 10));
        var trashed = await UploadAsync(phone, "trashed.jpg", RandomBytes(100), At(2020, 1, 1, 11));
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([trashed.BackupId], FileAction.Trash), Json));

        var undated = await UploadAsync(phone, "undated.txt", RandomBytes(100));
        await using (var db = _host.OpenDatabase())
        {
            await db.DeviceBackups.Where(b => b.Id == plain.BackupId).ExecuteUpdateAsync(s => s.SetProperty(b => b.OriginalModifiedAt, DateTime.UtcNow));
        }

        async Task<int> Change(DateOnly? date) => (await ReadAsync<ChangedDto>(await _host.Admin.PostAsJsonAsync("/api/v1/files/date",
            new ChangeDateRequest([scan.BackupId, plain.BackupId, trashed.BackupId], date), Json))).Changed;
        async Task<string> Dates() => string.Join(" ", (await ReadAsync<Mira.Application.Common.PagedResult<BackupItemDto>>(await phone.GetAsync("/api/v1/files?sort=Taken")))
            .Items.Where(f => f.BackupId != undated.BackupId).Select(f => f.Name + "=" + f.OriginalCreatedAt!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));

        Assert.Equal(2, await Change(new DateOnly(1965, 5, 6))); // the time of day stays, and so does the order
        Assert.Equal("plain.txt=1965-05-06 10:30 scan.jpg=1965-05-06 09:30", await Dates());
        Assert.Equal(0, await Change(new DateOnly(1965, 5, 6)));
        Assert.Equal(2, await Change(null)); // the photo knows its date; the other gets the one the phone sent
        Assert.Equal("plain.txt=2020-01-01 10:30 scan.jpg=2011-07-20 14:30", await Dates());
        Assert.Equal(content, await phone.GetByteArrayAsync($"/api/v1/files/{scan.FileId}/download"));

        await using (var db = _host.OpenDatabase())
        {
            foreach (var date in new DateOnly?[] { new DateOnly(1999, 1, 1), null })
            {
                await EnsureSuccess(await _host.Admin.PostAsJsonAsync("/api/v1/files/date", new ChangeDateRequest([undated.BackupId], date), Json));
                Assert.Equal(date is null, await db.DeviceBackups.AnyAsync(b => b.Id == undated.BackupId && b.OriginalCreatedAt == null));
            }
        }

        // Backing the photo up again doesn't undo the correction.
        await UploadAsync(phone, "scan.jpg", content, At(2020, 1, 1, 9));
        Assert.EndsWith("scan.jpg=2011-07-20 14:30", await Dates());

        foreach (var wrong in new[] { new DateOnly(1700, 1, 1), DateOnly.FromDateTime(DateTime.Now.AddDays(2)) })
        {
            await ReadProblemAsync(await _host.Admin.PostAsJsonAsync("/api/v1/files/date", new ChangeDateRequest([scan.BackupId], wrong), Json), HttpStatusCode.BadRequest);
        }

        Assert.NotEqual(HttpStatusCode.OK, (await phone.PostAsJsonAsync("/api/v1/files/date", new ChangeDateRequest([scan.BackupId], null), Json)).StatusCode);
    }

    [Fact]
    public async Task All_matching_files_are_listed_for_the_pc_only()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        var (other, second) = await _host.PairDeviceAsync("Other");
        var a = await UploadAsync(phone, "a.jpg", RandomBytes(100), new DateTimeOffset(2015, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var b = await UploadAsync(phone, "b.txt", RandomBytes(100), new DateTimeOffset(2016, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var c = await UploadAsync(other, "c.jpg", RandomBytes(100), new DateTimeOffset(2017, 3, 1, 0, 0, 0, TimeSpan.Zero));

        async Task<MatchingFilesDto> All(string query) => await ReadAsync<MatchingFilesDto>(await _host.Admin.GetAsync("/api/v1/files/ids?" + query));
        var all = await All("pageSize=1");
        Assert.Equal([c.BackupId, b.BackupId, a.BackupId], all.BackupIds);
        Assert.Equal([second.DeviceId, device.DeviceId], all.DeviceIds);
        Assert.Equal([a.BackupId], (await All($"media=true&deviceId={device.DeviceId}")).BackupIds);
        Assert.Equal([b.BackupId], (await All("from=2016-01-01T00:00:00Z&to=2017-01-01T00:00:00Z")).BackupIds);
        Assert.NotEqual(HttpStatusCode.OK, (await phone.GetAsync("/api/v1/files/ids")).StatusCode);
    }
}
