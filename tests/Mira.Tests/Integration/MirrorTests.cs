using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mira.Application.Common;
using Mira.Application.Library;
using Mira.Application.Storage;
using Mira.Server.Endpoints;
using Mira.Tests.Support;
using static Mira.Tests.Support.MiraTestHost;

namespace Mira.Tests.Integration;

/// <summary>The second copy on another drive: copying, repairing, deleting and taking over.</summary>
public sealed class MirrorTests : IAsyncLifetime
{
    private const string SecondId = @"\\?\Volume{99999999-2222-3333-4444-555555555555}\";

    private MiraTestHost _host = null!;
    private Mira.Application.Abstractions.VolumeInfo _second = null!;

    public async Task InitializeAsync()
    {
        _host = await MiraTestHost.StartAsync();
        await _host.ConfigureDestinationAsync();
        _second = _host.Volumes.Add(SecondId, Path.Combine(_host.Root, "SecondDrive"), "Second Drive");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private string SecondRoot => Path.Combine(_second.RootPath, "MIRA");
    private string[] Copies() => Files(SecondRoot);
    private string[] Originals() => Files(_host.DestinationRoot);

    private static string[] Files(string root)
    {
        var library = Path.Combine(root, "Library");
        return Directory.Exists(library) ? Directory.GetFiles(library, "*", SearchOption.AllDirectories).Order().ToArray() : [];
    }

    private Task<HttpResponseMessage> PutAsync(string volume = SecondId, string folder = "MIRA") =>
        _host.Admin.PutAsJsonAsync("/api/v1/mirror", new SetDestinationRequest(volume, folder), Json);

    private async Task<MirrorDto> SetUpAsync()
    {
        await EnsureSuccess(await PutAsync());
        await IdleAsync();
        return await RunAsync();
    }

    private async Task<MirrorDto> IdleAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            var state = await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"));
            if (state.Run is { Running: false, StartedAt: not null })
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The second copy didn't finish.");
    }

    private async Task<MirrorDto> RunAsync(string action = "run")
    {
        var before = (await IdleAsync()).Run.FinishedAt;
        await EnsureSuccess(await _host.Admin.PostAsync("/api/v1/mirror/" + action, null));
        for (var i = 0; i < 100; i++)
        {
            var state = await IdleAsync();
            if (state.Run.FinishedAt != before)
            {
                return state;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The job didn't start.");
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

        throw new TimeoutException("The health check didn't finish.");
    }

    [Fact]
    public async Task New_files_are_copied_and_files_deleted_for_good_are_removed_even_if_the_drive_was_away()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var a = await UploadAsync(phone, "a.jpg", RandomBytes(300_000));
        var state = await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"));
        Assert.Equal((false, 1, 300_000), (state.IsConfigured, state.Pending, state.PendingBytes)); // to choose a large enough drive
        state = await SetUpAsync();
        Assert.Equal((1, 0), (state.Copied, state.Pending));
        Assert.NotNull(state.CompletedAt);
        Assert.Equal(File.ReadAllBytes(Assert.Single(Originals())), File.ReadAllBytes(Assert.Single(Copies())));

        await UploadAsync(phone, "b.jpg", RandomBytes(500));
        _host.Volumes.Unplug(SecondId);
        state = await RunAsync();
        Assert.False(state.IsAvailable);
        Assert.Equal(1, state.Pending);
        Assert.Contains("not connected", state.Run.Message);

        // Trash alone changes nothing on the second drive.
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([a.BackupId], FileAction.Trash), Json));
        await EnsureSuccess(await _host.Admin.PostAsJsonAsync("/api/v1/files/trash/empty", new BackupIdsRequest(null), Json));
        Assert.Single(Copies());

        _host.Volumes.Replug(_second);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Copies()[0])!, "mine.txt"), "not from MIRA");
        state = await RunAsync();
        Assert.Equal((1, 0), (state.Copied, state.Pending));
        Assert.Equal(["b.jpg", "mine.txt"], Copies().Select(f => Path.GetFileName(f)!));
    }

    [Fact]
    public async Task A_damaged_original_never_replaces_its_copy_and_is_repaired_from_it()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var good = RandomBytes(200_000);
        await UploadAsync(phone, "a.jpg", good);
        await UploadAsync(phone, "gone.jpg", RandomBytes(900));
        await SetUpAsync();
        var never = await UploadAsync(phone, "never-copied.jpg", RandomBytes(700));

        var original = Originals().Single(f => f.EndsWith("a.jpg"));
        var bad = (byte[])good.Clone();
        bad[1000] ^= 1;
        File.WriteAllBytes(original, bad);
        File.Delete(Originals().Single(f => f.EndsWith("gone.jpg")));
        File.WriteAllBytes(Originals().Single(f => f.EndsWith("never-copied.jpg")), RandomBytes(700));

        var state = await RunAsync(); // finds the damage in the new file while copying, and doesn't copy it
        Assert.Equal((2, 0), (state.Copied, state.Pending));
        Assert.Equal(good, File.ReadAllBytes(Copies().Single(f => f.EndsWith("a.jpg"))));
        Assert.DoesNotContain(Copies(), f => f.EndsWith("never-copied.jpg"));

        var health = await CheckHealthAsync();
        Assert.Equal((2, 1), (health.Damaged, health.Missing));
        Assert.Equal(2, health.Problems.Count(p => p.HasCopy));

        state = await RunAsync("repair");
        Assert.Contains("Repaired: 2. Could not be repaired, because there is no good copy: 1.", state.Run.Message);
        Assert.Equal(good, File.ReadAllBytes(original));
        Assert.Equal(bad, File.ReadAllBytes(Directory.GetFiles(Path.Combine(_host.DestinationRoot, ".mira", "damaged")).Single()));
        health = await CheckHealthAsync();
        Assert.Equal(never.FileId, Assert.Single(health.Problems).FileId);
    }

    [Fact]
    public async Task The_second_drive_takes_over_when_the_main_drive_is_lost()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var content = RandomBytes(150_000);
        var a = await UploadAsync(phone, "a.jpg", content);
        await SetUpAsync();
        var late = await UploadAsync(phone, "late.jpg", RandomBytes(400)); // not copied before the drive failed
        await ReadProblemAsync(await _host.Admin.PostAsync("/api/v1/mirror/take-over", null), HttpStatusCode.BadRequest);

        _host.Volumes.Unplug(VolumeId);
        await _host.WaitForStorageAsync(StorageAvailability.VolumeMissing);
        Assert.True((await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"))).CanTakeOver);
        Assert.Equal(new TakeOverDto(1, 1), await ReadAsync<TakeOverDto>(await _host.Admin.PostAsync("/api/v1/mirror/take-over", null)));
        await _host.WaitForStorageAsync(StorageAvailability.Available);

        Assert.Equal(content, await phone.GetByteArrayAsync($"/api/v1/files/{a.FileId}/download"));
        await UploadAsync(phone, "new.jpg", RandomBytes(300));
        Assert.Equal(["a.jpg", "new.jpg"], Copies().Select(f => Path.GetFileName(f)!));
        Assert.False((await ReadAsync<MirrorDto>(await _host.Admin.GetAsync("/api/v1/mirror"))).IsConfigured);

        // The old drive works again: nothing on it was lost, and it can't be overwritten as a second copy.
        _host.Volumes.Replug(_host.Volume);
        await EnsureSuccess(await phone.GetAsync($"/api/v1/files/{late.FileId}/download"));
        await ReadProblemAsync(await PutAsync(VolumeId), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_main_folder_can_be_chosen_again()
    {
        var before = await ReadAsync<DestinationDto>(await _host.Admin.GetAsync("/api/v1/storage/destination"));
        await _host.ConfigureDestinationAsync();
        Assert.Equal(before.Id, (await ReadAsync<DestinationDto>(await _host.Admin.GetAsync("/api/v1/storage/destination"))).Id);

        // A marker that can't be read is replaced.
        var marker = Path.Combine(_host.DestinationRoot, ".mira-destination.json");
        File.SetAttributes(marker, FileAttributes.Normal);
        File.WriteAllText(marker, "broken");
        File.SetAttributes(marker, FileAttributes.Hidden);
        await _host.ConfigureDestinationAsync();
        await _host.WaitForStorageAsync(StorageAvailability.Available);
    }

    [Fact]
    public async Task The_marker_can_be_replaced_while_the_monitor_reads_it()
    {
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                StorageLocator.ReadMarker(_second.RootPath);
            }
        })).ToArray();
        for (var i = 0; i < 50; i++)
        {
            var id = Guid.NewGuid();
            StorageLocator.WriteMarker(_second.RootPath, id, DateTime.UtcNow);
            Assert.Equal(id, StorageLocator.ReadMarker(_second.RootPath));
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers);
    }

    [Fact]
    public async Task Unsuitable_drives_are_refused()
    {
        await ReadProblemAsync(await PutAsync(VolumeId, "Copy"), HttpStatusCode.BadRequest); // same drive
        Directory.CreateDirectory(Path.Combine(_second.RootPath, "Other", "Library"));
        await ReadProblemAsync(await PutAsync(SecondId, "Other"), HttpStatusCode.BadRequest); // someone else's library
        await SetUpAsync();
        await ReadProblemAsync(await _host.Admin.PutAsJsonAsync("/api/v1/storage/destination", new SetDestinationRequest(SecondId, "New"), Json), HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.NotFound, (await _host.CreateAnonymousDeviceClient().GetAsync("/api/v1/mirror")).StatusCode);

        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        _host.Volumes.SetFreeBytes(SecondId, 1000);
        var state = await RunAsync();
        Assert.Contains("full", state.Run.Message);
        Assert.Equal(1, state.Pending);
        Assert.Empty(Copies());
    }

    [Fact]
    public async Task Stopping_and_choosing_the_same_folder_again_reuses_the_copies_and_repairs_bad_ones()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        await SetUpAsync();
        var copy = Assert.Single(Copies());
        await EnsureSuccess(await _host.Admin.DeleteAsync("/api/v1/mirror"));
        Assert.Equal(copy, Assert.Single(Copies())); // stopping deletes nothing

        var state = await SetUpAsync();
        Assert.Equal(1, state.Copied);
        Assert.Equal(copy, Assert.Single(Copies()));

        // A month later the copies are read again.
        File.WriteAllBytes(copy, RandomBytes(5000));
        await using (var db = _host.OpenDatabase())
        {
            var old = DateTime.UtcNow.AddDays(-31);
            await db.StoredFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.MirroredAt, old));
        }

        await RunAsync();
        Assert.Equal(File.ReadAllBytes(Assert.Single(Originals())), File.ReadAllBytes(Assert.Single(Copies())));
    }

    private static string[] DatabaseCopies(string root) => Directory.GetFiles(Path.Combine(root, ".mira", "database"));

    private async Task SaveDatabaseAsync()
    {
        await using var scope = _host.Host.AdminServices.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MirrorService>().SaveDatabaseToMainDriveAsync(default);
    }

    private async Task<List<RecoveryPoint>> FindCopiesAsync() => await ReadAsync<List<RecoveryPoint>>(await _host.Admin.GetAsync("/api/v1/recovery"));

    private Task<HttpResponseMessage> RestoreAsync(RecoveryPoint p) =>
        _host.Admin.PostAsJsonAsync("/api/v1/recovery/restore", new RestoreRequest(p.VolumeIdentifier, p.Folder, p.Name), Json);

    [Fact]
    public async Task A_new_pc_restores_the_library_from_the_drive_and_the_new_pairing_gets_the_files()
    {
        var shell = new CollectionTests.FakeShell(_host.Root);
        _host.Shell = shell;
        await _host.RestartAsync();
        var (phone, device) = await _host.PairDeviceAsync();
        var content = RandomBytes(5000);
        var a = await UploadAsync(phone, "a.jpg", content);
        var album = await ReadAsync<AlbumDto>(await phone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest("Trip"), Json));
        await EnsureSuccess(await phone.PostAsJsonAsync($"/api/v1/albums/{album.Id}/items", new AlbumItemsRequest([a.BackupId]), Json));
        await SaveDatabaseAsync();
        var original = Assert.Single(DatabaseCopies(_host.DestinationRoot));
        Assert.Empty(await FindCopiesAsync()); // this library is in use
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync("/api/v1/recovery")).StatusCode);

        // The PC is lost: a new, empty MIRA. Using the old folder and saving must not cost the old copies.
        await _host.StopAsync();
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira.db*"))
        {
            File.Delete(file);
        }

        await _host.StartAgainAsync();
        await _host.ConfigureDestinationAsync();
        await SaveDatabaseAsync();
        Assert.Equal(original, Assert.Single(DatabaseCopies(_host.DestinationRoot)));

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(original)!, "mira-20200101.db"), "not a database");
        var point = Assert.Single(await FindCopiesAsync());
        Assert.Equal((1, 1, "MIRA"), (point.Files, point.Devices, point.Folder));
        await ReadProblemAsync(await RestoreAsync(point with { Folder = @"..\MIRA" }), HttpStatusCode.NotFound);
        await ReadProblemAsync(await RestoreAsync(point with { Name = "mira-20200101.db" }), HttpStatusCode.BadRequest);
        Assert.DoesNotContain("restart", shell.Opened);
        await EnsureSuccess(await RestoreAsync(point));
        Assert.Contains("restart", shell.Opened);
        await _host.RestartAsync();
        Assert.Single(Directory.GetFiles(_host.DataDirectory, "mira-replaced-*.db"));
        Assert.Equal("a.jpg", Assert.Single((await ReadAsync<PagedResult<BackupItemDto>>(await _host.Admin.GetAsync("/api/v1/files"))).Items).Name);

        // The old sign-in is not valid any more; the phone is paired again and gets its files.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.CreateDeviceClient(device.Token).GetAsync("/api/v1/files")).StatusCode);
        var (again, paired) = await _host.PairDeviceAsync();
        Assert.Equal(1, (await MoveAsync(device.DeviceId, paired.DeviceId)).Moved);
        Assert.Equal(content, await again.GetByteArrayAsync($"/api/v1/files/{a.FileId}/download"));
        Assert.Equal(1, Assert.Single(await ReadAsync<List<AlbumDto>>(await again.GetAsync("/api/v1/albums"))).Count);
    }

    [Fact]
    public async Task A_restore_waits_until_the_previous_process_has_closed_the_database()
    {
        await _host.StopAsync();
        var paths = new Mira.Application.Abstractions.MiraPaths(_host.DataDirectory);
        var staged = paths.DatabasePath + ".restore";
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        File.WriteAllText(staged, "restored");
        var held = new FileStream(paths.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var before = held.Length;
        await Mira.Infrastructure.Persistence.DatabaseArchive.ApplyStagedAsync(paths, log, TimeSpan.Zero, default);
        Assert.True(File.Exists(staged)); // still in use: nothing changed
        Assert.Equal(before, new FileInfo(paths.DatabasePath).Length);

        var apply = Mira.Infrastructure.Persistence.DatabaseArchive.ApplyStagedAsync(paths, log, TimeSpan.FromSeconds(30), default);
        await Task.Delay(500);
        Assert.False(apply.IsCompleted);
        held.Dispose();
        await apply;
        Assert.Equal("restored", File.ReadAllText(paths.DatabasePath));
        Assert.False(File.Exists(staged));
        Assert.Equal(before, new FileInfo(Assert.Single(Directory.GetFiles(_host.DataDirectory, "mira-replaced-*.db"))).Length);
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira*.db"))
        {
            File.Delete(file);
        }

        await _host.StartAgainAsync();
    }

    private sealed record PairingCode(string Code);

    [Fact]
    public async Task A_pairing_code_in_a_restored_copy_does_not_work()
    {
        _host.Shell = new CollectionTests.FakeShell(_host.Root);
        await _host.RestartAsync();
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(500));
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/uploads",
            new Mira.Application.Uploads.CreateUploadRequest("unfinished.jpg", 5, new string('a', 64), null, null, null, null), Json));
        var code = (await ReadAsync<PairingCode>(await _host.Admin.PostAsync("/api/v1/devices/pairing", null))).Code;
        await SaveDatabaseAsync();
        await _host.StopAsync();
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira.db*"))
        {
            File.Delete(file);
        }

        await _host.StartAgainAsync();
        await EnsureSuccess(await RestoreAsync(Assert.Single(await FindCopiesAsync())));
        await _host.RestartAsync();
        await using var db = _host.OpenDatabase();
        Assert.True(await db.StoredFiles.AnyAsync());
        Assert.Equal(1, await db.PairingSessions.CountAsync(p => p.UsedAt == null));
        Assert.False(await db.PairingSessions.AnyAsync(p => p.UsedAt == null && p.CancelledAt == null));
        Assert.Equal(Mira.Domain.Enums.UploadStatus.Cancelled, (await db.UploadSessions.SingleAsync(u => u.FileName == "unfinished.jpg")).Status);
        using var stranger = _host.CreateDeviceClient("none");
        await ReadProblemAsync(await stranger.PostAsJsonAsync("/api/v1/devices/pairing/complete",
            new Mira.Application.Devices.CompletePairingRequest(code, "Stranger", Mira.Domain.Enums.DevicePlatform.Android, null), Json), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_storage_folder_outside_its_drive_is_never_used()
    {
        await using var db = _host.OpenDatabase();
        var destination = await db.StorageDestinations.AsNoTracking().Include(d => d.Volume).FirstAsync();
        var locator = new Mira.Application.Storage.StorageLocator(_host.Volumes);
        Assert.True(locator.Resolve(destination, probeWrite: false).IsAvailable);

        // The same marker, but not on the drive: what a tampered database copy could point to.
        var outside = Directory.CreateDirectory(Path.Combine(_host.Root, "outside")).FullName;
        File.Copy(Path.Combine(_host.DestinationRoot, ".mira-destination.json"), Path.Combine(outside, ".mira-destination.json"));
        foreach (var root in new[] { outside, Path.GetRelativePath(_host.Volume.RootPath, outside), @"\\server\share", "a\0b" })
        {
            destination.RelativeRoot = root;
            Assert.Equal(Mira.Application.Storage.StorageAvailability.FolderMissing, locator.Resolve(destination, probeWrite: true).Availability);
        }

        Assert.False(Directory.Exists(Path.Combine(outside, ".mira")));
    }

    [Fact]
    public async Task Copies_behind_links_or_with_side_files_are_not_offered()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(500));
        await SaveDatabaseAsync();
        await _host.StopAsync();
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira.db*"))
        {
            File.Delete(file);
        }

        await _host.StartAgainAsync();
        var copy = Assert.Single(DatabaseCopies(_host.DestinationRoot));
        Assert.Single(await FindCopiesAsync());

        File.WriteAllText(copy + "-journal", "x");
        Assert.Empty(await FindCopiesAsync());
        File.Delete(copy + "-journal");

        // The database folder, and then the whole MIRA folder, only linked to from the drive.
        foreach (var folder in new[] { Path.GetDirectoryName(copy)!, _host.DestinationRoot })
        {
            var elsewhere = Path.Combine(_host.Root, "elsewhere");
            Directory.Move(folder, elsewhere);
            await LinkAsync(folder, elsewhere);
            Assert.True(Directory.Exists(folder));
            Assert.Empty(await FindCopiesAsync());
            Directory.Delete(folder); // the link only
            Directory.Move(elsewhere, folder);
        }

        Assert.Single(await FindCopiesAsync());
    }

    [Fact]
    public async Task Links_in_the_storage_folder_are_never_followed()
    {
        await using var db = _host.OpenDatabase();
        var destination = await db.StorageDestinations.AsNoTracking().Include(d => d.Volume).FirstAsync();
        var locator = new Mira.Application.Storage.StorageLocator(_host.Volumes);
        var found = locator.Resolve(destination, probeWrite: false).Destination!;
        var inside = Directory.CreateDirectory(Path.Combine(found.LibraryPath, "linked")).FullName;
        Assert.Equal(Path.Combine(inside, "a.jpg"), found.GetLibraryFile("linked/a.jpg"));

        var elsewhere = Path.Combine(_host.Root, "elsewhere");
        Directory.Move(found.RootPath, elsewhere);
        await LinkAsync(found.RootPath, elsewhere);
        await ReadProblemAsync(await _host.Admin.PutAsJsonAsync("/api/v1/storage/destination",
            new Mira.Application.Storage.SetDestinationRequest(VolumeId, "MIRA"), Json), HttpStatusCode.BadRequest);
        Directory.Delete(found.RootPath); // the link only
        Directory.Move(elsewhere, found.RootPath);

        var other = Directory.CreateDirectory(Path.Combine(_host.Volume.RootPath, "Other")).FullName;
        await LinkAsync(Path.Combine(other, ".mira"), Directory.CreateDirectory(elsewhere).FullName);
        await ReadProblemAsync(await _host.Admin.PutAsJsonAsync("/api/v1/storage/destination",
            new Mira.Application.Storage.SetDestinationRequest(VolumeId, "Other"), Json), HttpStatusCode.BadRequest);
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        Directory.Delete(Path.Combine(other, ".mira"));
        await _host.StopAsync(); // it would create the folders again while they are moved away

        var id = Guid.NewGuid();
        var thumbnail = found.GetThumbnailFile(id, "Grid");
        Assert.NotNull(thumbnail);
        Directory.CreateDirectory(found.ThumbnailsPath);
        await LinkAsync(Path.GetDirectoryName(thumbnail)!, elsewhere);
        Assert.Null(found.GetThumbnailFile(id, "Grid"));
        Directory.Delete(Path.GetDirectoryName(thumbnail)!);
        Directory.Delete(elsewhere);

        foreach (var folder in new[] { found.RootPath, Path.Combine(found.RootPath, ".mira"), found.LibraryPath, inside })
        {
            Directory.Move(folder, elsewhere);
            await LinkAsync(folder, elsewhere);
            if (folder == inside)
            {
                Assert.Throws<IOException>(() => found.GetLibraryFile("linked/a.jpg"));
            }
            else
            {
                Assert.Equal(Mira.Application.Storage.StorageAvailability.FolderMissing, locator.Resolve(destination, probeWrite: true).Availability);
            }

            Directory.Delete(folder); // the link only
            Directory.Move(elsewhere, folder);
        }

        Assert.True(locator.Resolve(destination, probeWrite: true).IsAvailable);
        await _host.StartAgainAsync();
    }

    [Fact]
    public async Task A_planted_temporary_file_is_not_written_through()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        var file = await UploadAsync(phone, "a.jpg", RandomBytes(500));
        await SetUpAsync();
        File.Delete(Assert.Single(Copies())); // so that it is copied again, under the same temporary name
        await using (var db = _host.OpenDatabase())
        {
            await db.StoredFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.MirrorPath, (string?)null));
        }

        var victim = Path.Combine(_host.Root, "victim.txt");
        File.WriteAllText(victim, "mine");
        var staging = Path.Combine(Path.GetDirectoryName(DatabaseFolder(_second.RootPath))!, "staging");
        Directory.CreateDirectory(staging);
        await LinkAsync(Path.Combine(staging, $"{file.FileId:N}.repair"), victim, "/H");
        await LinkAsync(Path.Combine(staging, $"{file.FileId:N}.copy"), victim, "/H");
        await RunAsync();
        Assert.Single(Copies());
        Assert.Equal("mine", File.ReadAllText(victim));

        // The same when repairing towards the main drive.
        File.Delete(Assert.Single(Originals()));
        await CheckHealthAsync();
        await LinkAsync(Path.Combine(_host.DestinationRoot, ".mira", "staging", $"{file.FileId:N}.repair"), victim, "/H");
        await RunAsync("repair");
        Assert.Single(Originals());
        Assert.Equal("mine", File.ReadAllText(victim));
    }

    private static string DatabaseFolder(string volumeRoot) =>
        Directory.GetDirectories(volumeRoot, "database", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Single();

    private static async Task LinkAsync(string link, string target, string kind = "/J")
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink {kind} \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task A_delayed_restore_never_replaces_a_library_that_has_files_by_now()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "new.jpg", RandomBytes(500)); // backed up after the restore could not be put in place
        await _host.StopAsync();
        var staged = new Mira.Application.Abstractions.MiraPaths(_host.DataDirectory).DatabasePath + ".restore";
        File.WriteAllText(staged, "an older library");

        await _host.StartAgainAsync();
        Assert.Equal("new.jpg", Assert.Single((await ReadAsync<PagedResult<BackupItemDto>>(await _host.Admin.GetAsync("/api/v1/files"))).Items).Name);
        Assert.False(File.Exists(staged));
        Assert.Empty(Directory.GetFiles(_host.DataDirectory, "mira-replaced-*.db"));
    }

    private async Task<Mira.Application.Devices.MovedDto> MoveAsync(Guid from, Guid to) => await ReadAsync<Mira.Application.Devices.MovedDto>(
        await _host.Admin.PostAsJsonAsync($"/api/v1/devices/{from}/move", new Mira.Application.Devices.MoveBackupsRequest(to), Json));

    [Fact]
    public async Task Moving_backups_merges_shared_files_and_restarts_the_time_of_old_trash()
    {
        var (oldPhone, oldDevice) = await _host.PairDeviceAsync("Old");
        var (newPhone, newDevice) = await _host.PairDeviceAsync("New");
        var shared = RandomBytes(900);
        var both = await UploadAsync(oldPhone, "both.jpg", shared);
        var trashed = await UploadAsync(oldPhone, "trashed.jpg", RandomBytes(800));
        await UploadAsync(oldPhone, "only-old.jpg", RandomBytes(700));
        var newer = await UploadAsync(newPhone, "both.jpg", shared);
        var album = await ReadAsync<AlbumDto>(await oldPhone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest("Trip"), Json));
        await EnsureSuccess(await oldPhone.PostAsJsonAsync($"/api/v1/albums/{album.Id}/items", new AlbumItemsRequest([both.BackupId]), Json));
        await EnsureSuccess(await oldPhone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([both.BackupId], FileAction.Favorite), Json));
        await EnsureSuccess(await oldPhone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([trashed.BackupId], FileAction.Trash), Json));
        await EnsureSuccess(await newPhone.PostAsJsonAsync("/api/v1/files/actions", new FileActionRequest([newer.BackupId], FileAction.Trash), Json));
        await using (var db = _host.OpenDatabase())
        {
            var longAgo = DateTime.UtcNow.AddDays(-90);
            await db.DeviceBackups.Where(b => b.DeletedAt != null).ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, longAgo));
        }

        var move = new Mira.Application.Devices.MoveBackupsRequest(newDevice.DeviceId);
        await ReadProblemAsync(await _host.Admin.PostAsJsonAsync($"/api/v1/devices/{oldDevice.DeviceId}/move", move, Json), HttpStatusCode.BadRequest); // still paired
        Assert.Equal(HttpStatusCode.NotFound, (await newPhone.PostAsJsonAsync($"/api/v1/devices/{oldDevice.DeviceId}/move", move, Json)).StatusCode);
        await EnsureSuccess(await _host.Admin.DeleteAsync($"/api/v1/devices/{oldDevice.DeviceId}"));
        Assert.Equal(3, (await MoveAsync(oldDevice.DeviceId, newDevice.DeviceId)).Moved);

        var files = (await ReadAsync<PagedResult<BackupItemDto>>(await newPhone.GetAsync("/api/v1/files"))).Items;
        Assert.Equal(["both.jpg", "only-old.jpg"], files.Select(f => f.Name).Order());
        Assert.Equal((newer.BackupId, true), files.Where(f => f.Name == "both.jpg").Select(f => (f.BackupId, f.IsFavorite)).Single());
        Assert.Equal(1, Assert.Single(await ReadAsync<List<AlbumDto>>(await newPhone.GetAsync("/api/v1/albums"))).Count);
        await using (var scope = _host.Host.AdminServices.CreateAsyncScope())
        {
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<CollectionService>().PurgeExpiredAsync(default));
        }

        Assert.Equal(3, Originals().Length);
    }

    [Fact]
    public async Task A_copy_changed_by_something_else_or_from_a_newer_version_is_not_offered()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(500));
        await SaveDatabaseAsync();
        var copy = Assert.Single(DatabaseCopies(_host.DestinationRoot));
        await using var scope = _host.Host.AdminServices.CreateAsyncScope();
        var archive = scope.ServiceProvider.GetRequiredService<Mira.Application.Abstractions.IDatabaseArchive>();
        Assert.Equal(1, (await archive.InspectAsync(copy, true, default))!.Files);
        foreach (var change in new[] { "CREATE TRIGGER t AFTER UPDATE ON Devices BEGIN DELETE FROM Devices; END", "INSERT INTO __EFMigrationsHistory VALUES ('99991231000000_Future', '99')" })
        {
            var changed = Path.Combine(_host.Root, Guid.NewGuid() + ".db");
            File.Copy(copy, changed);
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={changed};Pooling=false"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = change;
                await command.ExecuteNonQueryAsync();
            }

            Assert.Null(await archive.InspectAsync(changed, true, default));
        }
    }

    [Fact]
    public async Task Only_the_last_seven_database_copies_are_kept()
    {
        var (phone, _) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(500));
        await SaveDatabaseAsync();
        var today = Assert.Single(DatabaseCopies(_host.DestinationRoot));
        var owner = Path.GetFileNameWithoutExtension(today)[^8..];
        for (var day = 1; day <= 9; day++)
        {
            File.Copy(today, Path.Combine(Path.GetDirectoryName(today)!, $"mira-2020010{day}-{owner}.db"));
        }

        var other = Path.Combine(Path.GetDirectoryName(today)!, "mira-20190101-00000000.db");
        File.Copy(today, other);
        File.Delete(today);
        await SaveDatabaseAsync();
        Assert.Equal(8, DatabaseCopies(_host.DestinationRoot).Length);
        Assert.True(File.Exists(today) && File.Exists(other));
    }

    [Fact]
    public async Task The_saved_database_can_replace_a_lost_one()
    {
        var (phone, device) = await _host.PairDeviceAsync();
        await UploadAsync(phone, "a.jpg", RandomBytes(5000));
        await EnsureSuccess(await phone.PostAsJsonAsync("/api/v1/albums", new AlbumNameRequest("Trip"), Json));
        await SetUpAsync();
        await RunAsync();
        await SaveDatabaseAsync();
        Assert.Single(Directory.GetFiles(Path.Combine(_host.DestinationRoot, ".mira", "database")));
        var saved = Assert.Single(Directory.GetFiles(Path.Combine(SecondRoot, ".mira", "database")));

        await _host.StopAsync();
        foreach (var file in Directory.GetFiles(_host.DataDirectory, "mira.db*"))
        {
            File.Delete(file);
        }

        File.Copy(saved, Path.Combine(_host.DataDirectory, "mira.db"));
        await _host.StartAgainAsync();
        phone = _host.CreateDeviceClient(device.Token);
        Assert.Equal("a.jpg", Assert.Single((await ReadAsync<PagedResult<BackupItemDto>>(await phone.GetAsync("/api/v1/files"))).Items).Name);
        Assert.Equal("Trip", Assert.Single(await ReadAsync<List<AlbumDto>>(await phone.GetAsync("/api/v1/albums"))).Name);
    }
}
