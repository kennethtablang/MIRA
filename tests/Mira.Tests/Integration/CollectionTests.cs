using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Application.Uploads;
using Mira.Domain.Enums;
using Mira.Infrastructure.Persistence;
using Mira.Server;
using Mira.Server.Endpoints;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>Trash, favorites, albums, file health and the PC's file management.</summary>
public sealed class CollectionTests : IAsyncLifetime
{
    private MiraTestHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await MiraTestHost.StartAsync();
        await _host.ConfigureDestinationAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private string[] LibraryFiles() =>
        Directory.GetFiles(Path.Combine(_host.DestinationRoot, "Library"), "*", SearchOption.AllDirectories);

    private static async Task<IReadOnlyList<BackupItemDto>> ListAsync(HttpClient client, string query = "") =>
        (await ReadAsync<PagedResult<BackupItemDto>>(await client.GetAsync("/api/v1/files" + query))).Items;

    private static async Task<int> ActAsync(HttpClient client, FileAction action, params Guid[] ids) =>
        (await ReadAsync<ChangedDto>(await client.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest(ids, action), Json))).Changed;

    private async Task<int> EmptyTrashAsync(params Guid[]? ids) =>
        (await ReadAsync<ChangedDto>(await _host.Admin.PostAsJsonAsync("/api/v1/files/trash/empty", new BackupIdsRequest(ids), Json))).Changed;

    [Fact]
    public async Task Trashed_files_are_hidden_can_be_restored_and_only_the_pc_deletes_them_for_good()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var file = await UploadAsync(phone, "a.jpg", RandomBytes(500));

        Assert.Equal(1, await ActAsync(phone, FileAction.Trash, file.BackupId));
        Assert.Empty(await ListAsync(phone));
        Assert.NotNull(Assert.Single(await ListAsync(phone, "?trash=true")).DeletedAt);
        Assert.Single(LibraryFiles()); // nothing is deleted yet

        Assert.Equal(1, await ActAsync(phone, FileAction.Restore, file.BackupId));
        Assert.Single(await ListAsync(phone));
        Assert.Equal(0, await EmptyTrashAsync(file.BackupId)); // not in the trash: must survive
        Assert.Single(LibraryFiles());

        await ActAsync(phone, FileAction.Trash, file.BackupId);
        Assert.Equal(HttpStatusCode.NotFound, (await phone.PostAsJsonAsync("/api/v1/files/trash/empty", new BackupIdsRequest(null), Json)).StatusCode);
        Assert.Single(LibraryFiles());

        Assert.Equal(1, await EmptyTrashAsync(null));
        Assert.Empty(LibraryFiles());
        Assert.Empty(await ListAsync(phone, "?trash=true"));
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync($"/api/v1/files/{file.FileId}")).StatusCode);

        // The same photo can be backed up again afterwards.
        await UploadAsync(phone, "a.jpg", RandomBytes(500));
        Assert.Single(LibraryFiles());
    }

    [Fact]
    public async Task Deleting_one_phones_copy_keeps_a_file_that_another_phone_shares()
    {
        var (first, _) = await _host.PairDeviceAsync("First");
        var (second, _) = await _host.PairDeviceAsync("Second");
        var content = RandomBytes(700);
        var a = await UploadAsync(first, "same.jpg", content);
        var b = await UploadAsync(second, "same.jpg", content);
        Assert.Equal(a.FileId, b.FileId);

        Assert.Equal(0, await ActAsync(second, FileAction.Trash, a.BackupId)); // someone else's backup
        await ActAsync(first, FileAction.Trash, a.BackupId);
        Assert.Equal(1, await EmptyTrashAsync(null));

        Assert.Equal(content, await second.GetByteArrayAsync($"/api/v1/files/{b.FileId}/download"));
        Assert.Equal(HttpStatusCode.NotFound, (await first.GetAsync($"/api/v1/files/{a.FileId}/download")).StatusCode);
    }

    [Fact]
    public async Task Old_trash_is_deleted_but_large_batches_and_revoked_phones_wait_for_the_owner()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < CollectionService.NeedsApproval; i++)
        {
            ids.Add((await UploadAsync(phone, $"{i}.jpg", RandomBytes(50))).BackupId);
        }

        await using var db = new MiraDbContext(new DbContextOptionsBuilder<MiraDbContext>()
            .UseSqlite($"Data Source={Directory.GetFiles(_host.Root, "mira.db", SearchOption.AllDirectories).Single()}").Options);
        async Task<int> PurgeAfterDaysAsync(int days)
        {
            await db.DeviceBackups.Where(b => b.DeletedAt != null)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, DateTime.UtcNow.AddDays(-days)));
            await using var scope = _host.Host.AdminServices.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CollectionService>().PurgeExpiredAsync(default);
        }

        async Task<bool> OwnerIsAskedAsync() =>
            (await ReadAsync<List<AttentionItem>>(await _host.Admin.GetAsync("/api/v1/attention"))).Any(a => a.Key.StartsWith("trash"));

        await ActAsync(phone, FileAction.Trash, [.. ids]);
        Assert.True(await OwnerIsAskedAsync());
        Assert.Equal(0, await PurgeAfterDaysAsync(400));
        Assert.Equal(ids.Count, LibraryFiles().Length);

        // A few files are deleted by themselves, but not early.
        await ActAsync(phone, FileAction.Restore, [.. ids.Skip(2)]);
        Assert.False(await OwnerIsAskedAsync());
        Assert.Equal(0, await PurgeAfterDaysAsync(29));
        Assert.Equal(2, await PurgeAfterDaysAsync(31));
        Assert.Equal(ids.Count - 2, LibraryFiles().Length);

        // Revoking a lost phone keeps what it trashed.
        await ActAsync(phone, FileAction.Trash, ids[2]);
        await EnsureSuccess(await _host.Admin.DeleteAsync($"/api/v1/devices/{device.DeviceId}"));
        Assert.True(await OwnerIsAskedAsync());
        Assert.Equal(0, await PurgeAfterDaysAsync(400));
        Assert.Equal(1, await EmptyTrashAsync(null));
    }

    [Fact]
    public async Task Backing_a_file_up_again_takes_it_out_of_the_trash()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(300);
        var file = await UploadAsync(phone, "a.jpg", content);
        await ActAsync(phone, FileAction.Trash, file.BackupId);

        await UploadAsync(phone, "a.jpg", content);
        await EmptyTrashAsync(null);
        Assert.Equal(file.BackupId, Assert.Single(await ListAsync(phone)).BackupId);
        Assert.Single(LibraryFiles());
    }

    [Fact]
    public async Task Trash_is_kept_when_the_drive_is_missing()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var file = await UploadAsync(phone, "a.jpg", RandomBytes(300));
        await ActAsync(phone, FileAction.Trash, file.BackupId);

        _host.Volumes.Unplug(VolumeId);
        Assert.Equal(0, await EmptyTrashAsync(null));
        Assert.Single(await ListAsync(phone, "?trash=true"));
    }

    [Fact]
    public async Task Favorites_and_albums_belong_to_one_phone()
    {
        var (phone, _) = await _host.PairDeviceAsync("Mine");
        var (other, _) = await _host.PairDeviceAsync("Other");
        var a = await UploadAsync(phone, "a.jpg", RandomBytes(100));
        var b = await UploadAsync(phone, "b.jpg", RandomBytes(100));
        var foreign = await UploadAsync(other, "c.jpg", RandomBytes(100));

        Assert.Equal(1, await ActAsync(phone, FileAction.Favorite, a.BackupId, foreign.BackupId));
        Assert.Equal("a.jpg", Assert.Single(await ListAsync(phone, "?favorite=true")).Name);
        Assert.Empty(await ListAsync(other, "?favorite=true"));

        var album = await ReadAsync<AlbumDto>(await phone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest("  Trip "), Json));
        Assert.Equal("Trip", album.Name);
        var items = $"/api/v1/albums/{album.Id}/items";
        async Task<int> Add(HttpClient c, params Guid[] ids) =>
            (await ReadAsync<ChangedDto>(await c.PostAsJsonAsync(items, new AlbumItemsRequest(ids), Json))).Changed;
        Assert.Equal(2, await Add(phone, a.BackupId, b.BackupId, foreign.BackupId));
        Assert.Equal(0, await Add(phone, a.BackupId)); // already in it
        Assert.Equal(2, (await ListAsync(phone, $"?albumId={album.Id}")).Count);

        // Another phone can't see or change it.
        Assert.Empty(await ReadAsync<List<AlbumDto>>(await other.GetAsync("/api/v1/albums")));
        Assert.Empty(await ListAsync(other, $"?albumId={album.Id}"));
        var refused = await other.PostAsJsonAsync(items, new AlbumItemsRequest([foreign.BackupId]), Json);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/v1/albums/{album.Id}")).StatusCode);

        var cover = Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums"))).CoverFileId;
        Assert.Contains(await ListAsync(phone, $"?albumId={album.Id}"), i => i.FileId == cover);

        // Trashed files leave the album's count and come back with a restore; deleting for good removes them.
        await ActAsync(phone, FileAction.Trash, a.BackupId);
        var left = Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums")));
        Assert.Equal((1, b.FileId), (left.Count, left.CoverFileId));
        await EmptyTrashAsync(null);

        Assert.Equal(HttpStatusCode.NoContent, (await phone.PutAsJsonAsync($"/api/v1/albums/{album.Id}", new AlbumNameRequest("Beach"), Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await phone.DeleteAsync($"/api/v1/albums/{album.Id}")).StatusCode);
        Assert.Equal("b.jpg", Assert.Single(await ListAsync(phone)).Name); // the album is gone, its file isn't
        await ReadProblemAsync(await phone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest(" "), Json), HttpStatusCode.BadRequest);
    }

    private async Task<IntegrityDto> CheckHealthAsync()
    {
        await EnsureSuccess(await _host.Admin.PostAsync("/api/v1/integrity/run", null));
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(50);
            var health = await ReadAsync<IntegrityDto>(await _host.Admin.GetAsync("/api/v1/integrity"));
            if (health.Run is { Running: false, FinishedAt: not null })
            {
                return health;
            }
        }

        throw new TimeoutException("The health check did not finish.");
    }

    [Fact]
    public async Task Health_check_finds_changed_and_missing_files_and_a_new_backup_repairs_the_set()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var damaged = RandomBytes(400);
        await UploadAsync(phone, "good.jpg", RandomBytes(400));
        await UploadAsync(phone, "damaged.jpg", damaged);
        await UploadAsync(phone, "missing.jpg", RandomBytes(400));
        var changed = damaged.ToArray();
        changed[10] ^= 1; // same size: only the hash can tell
        File.WriteAllBytes(LibraryFiles().Single(f => f.EndsWith("damaged.jpg")), changed);
        File.Delete(LibraryFiles().Single(f => f.EndsWith("missing.jpg")));

        var health = await CheckHealthAsync();
        Assert.Equal((1, 1, 1, 0), (health.Healthy, health.Damaged, health.Missing, health.NotChecked));
        Assert.Equal(["damaged.jpg", "missing.jpg"], health.Problems.Select(p => p.Name).Order());

        // A damaged copy is not reused for a new upload of the same content.
        var again = await UploadAsync(phone, "damaged.jpg", damaged);
        Assert.False(again.Duplicate);
        Assert.Equal(damaged, await phone.GetByteArrayAsync($"/api/v1/files/{again.FileId}/download"));
    }

    [Fact]
    public async Task Health_check_does_not_blame_files_when_the_drive_is_unplugged()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(400));
        _host.Volumes.Unplug(VolumeId);

        var health = await CheckHealthAsync();
        Assert.Equal((0, 0, 1), (health.Missing, health.Damaged, health.NotChecked));
        Assert.NotNull(health.Run.Message);
    }

    internal sealed class FakeShell(string folder) : IDesktopShell
    {
        public List<string> Opened { get; } = [];
        public DesktopSettings Settings { get; private set; } = new(true, false);
        public DesktopSettings Save(DesktopSettings settings) => Settings = settings;
        public void Notify(string title, string text) { }
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(folder);
        public void Restart() => Opened.Add("restart");
        public void Open(string path) => Opened.Add(path);
        public void Reveal(string path) => Opened.Add("reveal:" + path);
    }

    [Fact]
    public async Task The_pc_exports_copies_and_opens_only_safe_types_as_copies()
    {
        var export = Path.Combine(_host.Root, "Export");
        Directory.CreateDirectory(export);
        File.WriteAllText(Path.Combine(export, "a.jpg"), "already here");
        var shell = new FakeShell(export);
        _host.Shell = shell;
        await _host.RestartAsync();
        var (phone, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(400);
        var photo = await UploadAsync(phone, "a.jpg", content);
        var program = await UploadAsync(phone, "tool.exe", RandomBytes(400));

        var result = await ExportTests.ExportAsync(_host, [photo.BackupId]);
        Assert.Equal((1, 0, 0), (result.Copied, result.Already, result.FailedCount));
        Assert.Equal("already here", File.ReadAllText(Path.Combine(export, "a.jpg")));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(export, "a (2).jpg")));

        await EnsureSuccess(await _host.Admin.PostAsync($"/api/v1/files/{photo.FileId}/open", null));
        var opened = Assert.Single(shell.Opened);
        Assert.DoesNotContain(opened, LibraryFiles());
        Assert.Equal(content, File.ReadAllBytes(opened));

        await ReadProblemAsync(await _host.Admin.PostAsync($"/api/v1/files/{program.FileId}/open", null), HttpStatusCode.BadRequest);
        Assert.True((await ReadAsync<RevealedDto>(await _host.Admin.PostAsync($"/api/v1/files/{program.FileId}/reveal", null))).Marked);
        var original = LibraryFiles().Single(f => f.EndsWith("tool.exe"));
        Assert.Equal("reveal:" + original, shell.Opened[^1]);
        Assert.Contains("ZoneId=3", File.ReadAllText(original + ":Zone.Identifier"));
        Assert.Equal(0, (await CheckHealthAsync()).Damaged); // the mark doesn't change the backup
        shell.Opened.RemoveAt(shell.Opened.Count - 1);
        Assert.Single(shell.Opened);
        // Documents open as marked copies; formats that can hold macros aren't opened at all.
        var macros = await UploadAsync(phone, "old.doc", RandomBytes(400));
        await ReadProblemAsync(await _host.Admin.PostAsync($"/api/v1/files/{macros.FileId}/open", null), HttpStatusCode.BadRequest);
        var document = await UploadAsync(phone, "new.docx", RandomBytes(400));
        await EnsureSuccess(await _host.Admin.PostAsync($"/api/v1/files/{document.FileId}/open", null));
        Assert.Equal(2, shell.Opened.Count);
        Assert.Contains("ZoneId=3", File.ReadAllText(shell.Opened[1] + ":Zone.Identifier"));
        Assert.Contains("ZoneId=3", File.ReadAllText(Path.Combine(export, "a (2).jpg:Zone.Identifier")));
        Assert.Equal(HttpStatusCode.NotFound, (await phone.PostAsync($"/api/v1/files/{photo.FileId}/open", null)).StatusCode);
    }

    [Fact]
    public async Task Details_show_the_camera_and_where_the_file_is()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        using var stream = new MemoryStream();
        using (var bitmap = new System.Drawing.Bitmap(40, 30))
        {
            foreach (var (id, text) in new[] { (271, "Canon\0"), (272, "Canon EOS 5D\0") })
            {
                var property = (System.Drawing.Imaging.PropertyItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(System.Drawing.Imaging.PropertyItem));
                (property.Id, property.Type, property.Len, property.Value) = (id, 2, text.Length, System.Text.Encoding.ASCII.GetBytes(text));
                bitmap.SetPropertyItem(property);
            }

            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
        }

        var photo = await UploadAsync(phone, "a.jpg", stream.ToArray());
        var text2 = await UploadAsync(phone, "b.txt", RandomBytes(50));
        var details = await ReadAsync<FileDetailsDto>(await _host.Admin.GetAsync($"/api/v1/files/{photo.BackupId}/details"));
        Assert.Equal(new Mira.Application.Abstractions.MediaDetails("Canon EOS 5D", 40, 30, null), details.Media);
        Assert.EndsWith("a.jpg", details.Path);
        Assert.Null((await ReadAsync<FileDetailsDto>(await _host.Admin.GetAsync($"/api/v1/files/{text2.BackupId}/details"))).Media);
        Assert.Equal(HttpStatusCode.NotFound, (await _host.Admin.GetAsync($"/api/v1/files/{Guid.NewGuid()}/details")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync($"/api/v1/files/{photo.BackupId}/details")).StatusCode);
    }

    [Fact]
    public async Task Usage_tells_how_fast_the_library_grows_after_the_first_week()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "first.jpg", RandomBytes(5000));
        var later = await UploadAsync(phone, "later.jpg", RandomBytes(900));
        async Task<long?> Monthly() => (await ReadAsync<UsageDto>(await _host.Admin.GetAsync("/api/v1/usage"))).MonthlyBytes;
        Assert.Null(await Monthly()); // too early to say

        await using var db = _host.OpenDatabase();
        await db.StoredFiles.Where(f => f.Id != later.FileId).ExecuteUpdateAsync(s => s.SetProperty(f => f.CreatedAt, DateTime.UtcNow.AddDays(-37)));
        Assert.InRange((await Monthly())!.Value, 890, 900); // the first backup doesn't count
    }

    [Fact]
    public async Task Usage_counts_shared_files_once_on_the_drive_and_for_each_phone()
    {
        var (first, _) = await _host.PairDeviceAsync("First");
        var (second, _) = await _host.PairDeviceAsync("Second");
        var shared = RandomBytes(1000);
        await UploadAsync(first, "big.jpg", shared);
        await UploadAsync(second, "big.jpg", shared);
        var trashed = await UploadAsync(second, "old.pdf", RandomBytes(300));
        await ActAsync(second, FileAction.Trash, trashed.BackupId);

        var usage = await ReadAsync<UsageDto>(await _host.Admin.GetAsync("/api/v1/usage"));
        Assert.Equal(1000, usage.Categories.Single(c => c.Category == FileCategory.Photo).Bytes);
        Assert.Equal([1000L, 1000L], usage.Devices.Select(d => d.Bytes));
        Assert.Equal(300, usage.TrashBytes);
        Assert.Equal("big.jpg", usage.Largest[0].Name);
        Assert.Equal(HttpStatusCode.NotFound, (await first.GetAsync("/api/v1/usage")).StatusCode);
    }

    [Fact]
    public async Task Memories_are_photos_from_this_local_day_in_earlier_years()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var (other, _) = await _host.PairDeviceAsync("Other");
        const int offset = 8 * 60;
        var localNoon = DateTime.UtcNow.AddMinutes(offset).Date.AddHours(12);
        // 23:30 on this day at UTC+8, and half an hour past midnight on the next one.
        var dates = new Dictionary<string, DateTime>
        {
            ["yes.jpg"] = localNoon.AddYears(-2).AddHours(11.5),
            ["early.jpg"] = localNoon.AddYears(-1).AddHours(-11.5),
            ["nextday.jpg"] = localNoon.AddYears(-2).AddHours(12.5),
            ["today.jpg"] = localNoon,
            ["document.pdf"] = localNoon.AddYears(-1),
        };
        foreach (var name in dates.Keys)
        {
            await UploadAsync(phone, name, RandomBytes(100));
        }

        await using (var db = new MiraDbContext(new DbContextOptionsBuilder<MiraDbContext>()
                         .UseSqlite($"Data Source={Directory.GetFiles(_host.Root, "mira.db", SearchOption.AllDirectories).Single()}").Options))
        {
            foreach (var backup in await db.DeviceBackups.ToListAsync())
            {
                backup.OriginalCreatedAt = DateTime.SpecifyKind(dates[backup.OriginalName].AddMinutes(-offset), DateTimeKind.Utc);
            }

            await db.SaveChangesAsync();
        }

        var url = $"/api/v1/files/memories?offsetMinutes={offset}";
        Assert.Equal(["early.jpg", "yes.jpg"], (await ReadAsync<List<BackupItemDto>>(await phone.GetAsync(url))).Select(m => m.Name));
        Assert.Empty(await ReadAsync<List<BackupItemDto>>(await other.GetAsync(url)));
    }

    [Fact]
    public async Task Attention_reports_a_missing_drive_damaged_files_and_silent_phones()
    {
        async Task<string[]> Keys() =>
            (await ReadAsync<List<AttentionItem>>(await _host.Admin.GetAsync("/api/v1/attention"))).Select(a => a.Key.Split(':')[0]).ToArray();
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(400));
        Assert.Empty(await Keys());

        File.Delete(LibraryFiles().Single());
        await CheckHealthAsync();
        Assert.Equal(["health"], await Keys());

        // A phone is only called silent once the PC itself has been on long enough for it to connect.
        await using var db = new MiraDbContext(new DbContextOptionsBuilder<MiraDbContext>()
            .UseSqlite($"Data Source={Directory.GetFiles(_host.Root, "mira.db", SearchOption.AllDirectories).Single()}").Options);
        await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddDays(-9)));
        var insights = new InsightsService(db, new Mira.Application.Storage.StorageState(), TimeProvider.System);
        Assert.DoesNotContain(await insights.GetAttentionAsync(DateTime.UtcNow.AddMinutes(-5), default), a => a.Key.StartsWith("silent"));
        Assert.Contains(await insights.GetAttentionAsync(DateTime.UtcNow.AddHours(-3), default), a => a.Key.StartsWith("silent") && a.Text.Contains("9 days"));
    }

    [Fact]
    public async Task Attention_reports_uploads_that_stay_failed()
    {
        var (phone, _) = await _host.PairDeviceAsync("Pixel");
        var content = RandomBytes(300);
        foreach (var name in new[] { "a.jpg", "a.jpg", "b.jpg" })
        {
            var session = await CreateUploadAsync(phone, name, content, sha256: new string('a', 64));
            await SendChunksAsync(phone, session, content, [0]);
            Assert.False((await phone.PostAsync($"/api/v1/uploads/{session.UploadId}/complete", null)).IsSuccessStatusCode);
        }

        async Task<AttentionItem[]> Failed() =>
            (await ReadAsync<List<AttentionItem>>(await _host.Admin.GetAsync("/api/v1/attention"))).Where(a => a.Key.StartsWith("uploads:")).ToArray();
        Assert.Empty(await Failed()); // the phone may still try again

        await using (var db = _host.OpenDatabase())
        {
            await db.UploadHistory.ExecuteUpdateAsync(s => s.SetProperty(h => h.FinishedAt, DateTime.UtcNow.AddHours(-2)));
        }

        Assert.Equal("2 files from Pixel could not be backed up", Assert.Single(await Failed()).Title);
        await UploadAsync(phone, "a.jpg", content);
        Assert.Equal("1 file from Pixel could not be backed up", Assert.Single(await Failed()).Title);
        await UploadAsync(phone, "b.jpg", content);
        Assert.Empty(await Failed());
    }

    [Fact]
    public async Task The_timeline_counts_local_months_and_only_the_callers_files()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        var (other, _) = await _host.PairDeviceAsync("Other");
        var late = new DateTimeOffset(2011, 7, 31, 20, 0, 0, TimeSpan.Zero); // already August 1 in Manila (UTC+8)
        await UploadAsync(phone, "a.jpg", RandomBytes(100), late);
        await UploadAsync(phone, "b.jpg", RandomBytes(100), new DateTimeOffset(2011, 7, 2, 0, 0, 0, TimeSpan.Zero));
        await UploadAsync(phone, "c.txt", RandomBytes(100), new DateTimeOffset(2010, 1, 2, 0, 0, 0, TimeSpan.Zero));
        await UploadAsync(other, "d.jpg", RandomBytes(100), late);

        async Task<string> Timeline(HttpClient client, string query) => string.Join(" ",
            (await ReadAsync<List<TimelineMonth>>(await client.GetAsync("/api/v1/files/timeline?" + query))).Select(m => $"{m.Year}-{m.Month}:{m.Count}"));
        Assert.Equal("2011-7:2 2010-1:1", await Timeline(phone, ""));
        Assert.Equal("2011-8:1 2011-7:1", await Timeline(phone, "offsetMinutes=480&media=true"));
        Assert.Equal("2011-8:2 2011-7:1 2010-1:1", await Timeline(_host.Admin, "offsetMinutes=480"));
        Assert.Equal("2011-8:1 2011-7:1 2010-1:1", await Timeline(_host.Admin, $"offsetMinutes=480&deviceId={device.DeviceId}"));

        var august = await ListAsync(phone, "?from=2011-07-31T16:00:00.000Z&to=2011-08-31T16:00:00.000Z");
        Assert.Equal("a.jpg", Assert.Single(august).Name);
    }

    [Fact]
    public async Task The_pc_can_create_an_album_for_a_phone()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        var file = await UploadAsync(phone, "a.jpg", RandomBytes(100));
        var album = await ReadAsync<AlbumDto>(await _host.Admin.PostAsJsonAsync($"/api/v1/devices/{device.DeviceId}/albums", new AlbumNameRequest("From PC"), Json));
        await EnsureSuccess(await _host.Admin.PostAsJsonAsync($"/api/v1/albums/{album.Id}/items", new AlbumItemsRequest([file.BackupId]), Json));
        Assert.Equal(1, Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums"))).Count);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _host.Admin.PostAsJsonAsync($"/api/v1/devices/{Guid.NewGuid()}/albums", new AlbumNameRequest("x"), Json)).StatusCode);
    }

    [Fact]
    public async Task A_database_from_the_first_release_is_copied_and_upgraded()
    {
        var folder = Path.Combine(_host.Root, "Old");
        Directory.CreateDirectory(folder);
        var options = new DbContextOptionsBuilder<MiraDbContext>().UseSqlite($"Data Source={Path.Combine(folder, "mira.db")}").Options;
        await using (var old = new MiraDbContext(options))
        {
            var first = old.Database.GetMigrations().First();
            await old.GetService<IMigrator>().MigrateAsync(first);
            // Same columns as an 0.2.0 database.
            await old.Database.ExecuteSqlRawAsync("""
                INSERT INTO StorageVolumes (Id, VolumeIdentifier, IsAvailable, LastSeenAt) VALUES ('11111111-0000-0000-0000-000000000000', 'v', 1, '2026-01-01 00:00:00');
                INSERT INTO StorageDestinations (Id, StorageVolumeId, RelativeRoot, IsPrimary, CreatedAt)
                  VALUES ('22222222-0000-0000-0000-000000000000', '11111111-0000-0000-0000-000000000000', 'MIRA', 1, '2026-01-01 00:00:00');
                INSERT INTO StoredFiles (Id, StorageDestinationId, Sha256, SizeBytes, MimeType, Category, OriginalName, StoredName, RelativePath, CreatedAt)
                  VALUES ('33333333-0000-0000-0000-000000000000', '22222222-0000-0000-0000-000000000000', 'x', 1, 'image/jpeg', 'Photo', 'a', 'a', 'a', '2026-01-01 00:00:00');
                """);
        }

        await using (var upgraded = new MiraDbContext(options))
        {
            await DatabaseInitializer.InitializeAsync(upgraded, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
            Assert.Equal(FileHealth.Unknown, (await upgraded.StoredFiles.SingleAsync()).Health);
            Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync());
        }

        var copy = Assert.Single(Directory.GetFiles(folder, "mira-before-*.db"));
        await using var saved = new MiraDbContext(new DbContextOptionsBuilder<MiraDbContext>().UseSqlite($"Data Source={copy}").Options);
        Assert.Equal(1, await saved.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM StoredFiles").SingleAsync());
    }
}
